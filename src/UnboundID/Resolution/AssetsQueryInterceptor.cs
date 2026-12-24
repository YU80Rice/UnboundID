using System;
using System.Collections.Generic;
using System.Threading;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Identity;
using UnboundID.Index;

namespace UnboundID.Resolution
{
    internal sealed class FindContextFrame
    {
        internal ResolveContext Context = null;
        internal ItemIdentity ExactIdentity = null;
        internal string SiteLabel = null;

        // A generation frame is opened by an ITEM-GENERATING entry (item ctor from an asset, spawn table,
        // crafting, vendor, /give, map refresh ...). Only generation frames may stamp the read-back ctor
        // Item(ushort,byte,byte,byte[]) and only they count "no referencer" fallbacks. Plain query frames
        // (Item.GetAsset, Attachments.updateAttachments) stay exactly as they were.
        internal bool IsGenerationFrame = false;

        // D7: the entry frame is refined once a spawn table involved in the generation names its own
        // bundle, so the numbers that table yields are attributed to the table author rather than to the
        // outer referencer (a map, or nothing at all). The refinement still covers the item constructed
        // from that draw, but C-2 makes it scoped to ONE table draw: the entry's own context is saved
        // here before the first refinement and restored before the next ItemTable.getItem() draw.
        internal bool ReferencerRefined = false;

        // C-2: the frame's original referencer (and exact identity) saved before its FIRST refinement.
        // RestoreGenerationReferencerBase() puts these back at the next table draw. Null is a valid
        // saved value (an entry that opened with no referencer / no exact hint).
        internal ResolveContext BaseContext = null;
        internal ItemIdentity BaseExactIdentity = null;

        // What kind of asset this entry is producing. Every generation entry in this build constructs an
        // ITEM, and the annotation is written where the frame is opened (never guessed at a query site),
        // because a spawn table can also be resolved for ANIMAL / VEHICLE targets and only the ITEM ones
        // may have their referencer refined.
        internal EAssetType TargetAssetType = EAssetType.NONE;

        // C phase: a world-construction frame answers only with this exact identity and this exact asset.
        // When true, a failed exact match never falls back to ContextResolver.Resolve - an item that simply
        // does not belong to a conflict group is normal, not a "the entry forgot its source" defect - and any
        // OTHER same-id query that runs inside the frame is refused rather than resolved by source guessing.
        internal bool ExactOnly = false;

        // C phase: the one asset instance confirmed from the same live snapshot. Consulted by ExactOnly
        // frames and, since RC8 Finding 4, also by non-ExactOnly asset frames (BeginAssetFrame) as the
        // reference-authoritative hint when Guid/SourceKey/RelativePath are identical within one source.
        internal Asset ExpectedAsset = null;
    }

    internal struct AssetsQueryStatsSnapshot
    {
        internal long TotalBypassed { get; set; }
        internal long TotalDeferredBeforeIndex { get; set; }
        internal long TotalByTypeIdLookups { get; set; }
        internal long TotalByTypeIdOverridden { get; set; }
        internal long TotalByTypeIdFallbackAmbiguous { get; set; }
        internal long TotalByGuidLookups { get; set; }
        internal long TotalByGuidOverridden { get; set; }
        internal long TotalByGuidFallbackAmbiguous { get; set; }
        internal long TotalRedirectorFollows { get; set; }
        internal long TotalRedirectorLoopFallbacks { get; set; }
        internal long TotalCtorBindingsCaptured { get; set; }

        // Generation-entry counters. Public on purpose: the acceptance harness reads them by name.
        public long TotalGenerationFramesOpened { get; set; }
        public long TotalGenerationResolutionsConfirmed { get; set; }
        public long TotalGenerationFallbacksNoContext { get; set; }

        // C-1 (Important-2): how many in-progress generation identity reads were decided by a declared
        // workshop dependency (ResolutionKind.Dependency) instead of SameSource / Ambiguous.
        public long TotalGenerationDependencyResolved { get; set; }

        // D7: how many times an in-progress generation frame was narrowed to a spawn table's own bundle.
        public long TotalGenerationReferencerRefined { get; set; }

        // C-2: how many times a refined generation frame was restored to its entry's own context
        // before the next item-table draw.
        public long TotalGenerationReferencerRestored { get; set; }

        // D7 skip reasons. Every spawn table draw that reaches the hook is counted in exactly one of these
        // four buckets (or in TotalGenerationReferencerRefined), so a live run can be reconciled against
        // the dress rehearsal without guessing which frames were left alone and why.
        public long TotalGenerationRefineSkippedNoFrame { get; set; }
        public long TotalGenerationRefineSkippedNotItemTarget { get; set; }
        public long TotalGenerationRefineSkippedTableUnknown { get; set; }
    }

    /// <summary>
    /// Thread-local reentrancy guard, caller context stack, and ctor identity capture
    /// for B3 Assets.find query takeover.
    /// </summary>
    internal static class AssetsFindContextScope
    {
        private sealed class CtorCaptureSlot
        {
            internal bool Captured;
            internal IdentityRecord Record;
            internal bool InConflictGroup;
            internal ushort ExpectedId;
        }

        [ThreadStatic]
        private static int bypassDepth;

        [ThreadStatic]
        private static Stack<FindContextFrame> contextStack;

        [ThreadStatic]
        private static Stack<CtorCaptureSlot> ctorCaptureStack;

        internal static bool IsBypassed
        {
            get { return bypassDepth > 0; }
        }

        internal static int BypassDepth
        {
            get { return bypassDepth; }
        }

        internal static FindContextFrame CurrentFrame
        {
            get
            {
                return contextStack != null && contextStack.Count > 0
                    ? contextStack.Peek()
                    : null;
            }
        }

        internal static void EnterBypass()
        {
            bypassDepth++;
        }

        internal static void ExitBypass()
        {
            if (bypassDepth > 0)
            {
                bypassDepth--;
            }
        }

        internal static bool PushContext(ResolveContext context, ItemIdentity exactIdentity = null, string siteLabel = null)
        {
            if (context == null && (exactIdentity == null || !exactIdentity.Stamped))
            {
                return false;
            }

            if (contextStack == null)
            {
                contextStack = new Stack<FindContextFrame>();
            }

            ResolveContext effectiveContext = context;
            if (effectiveContext == null && exactIdentity != null)
            {
                effectiveContext = new ResolveContext
                {
                    CallerSourceKey = exactIdentity.SourceKey,
                    Dependencies = AssetsQueryInterceptor.DefaultDependencyProvider
                };
            }

            contextStack.Push(new FindContextFrame
            {
                Context = effectiveContext,
                ExactIdentity = exactIdentity,
                SiteLabel = siteLabel
            });
            return true;
        }

        internal static void PopContext(bool pushed)
        {
            if (!pushed || contextStack == null || contextStack.Count == 0)
            {
                return;
            }

            contextStack.Pop();
        }

// ---------- generation entry frames (task-17) ----------

        /// <summary>
        /// Opens a generation frame for one item-generating entry. Either a referencer source key
        /// (spawn table / map / crafting owner / vendor) or an exact identity (an asset already in hand)
        /// must be supplied; when neither is, the frame is still opened so the fallback is counted, but
        /// the contents are left to the reader to judge (see TryCaptureGenerationIdentity).
        /// </summary>
        internal static bool BeginGenerationFrame(ResolveContext context, IdentityRecord hint, string siteLabel)
        {
            // Unlike PushContext a generation frame is opened even when the entry has neither a
            // referencer source nor an exact hint (bare "/give <number>"): the frame still has to exist
            // so that the resolution is counted as a context-free fallback instead of silently guessing.
            ItemIdentity exactIdentity = BuildHintIdentity(hint);
            ResolveContext effectiveContext = context;
            if (effectiveContext == null && exactIdentity != null)
            {
                effectiveContext = new ResolveContext
                {
                    CallerSourceKey = exactIdentity.SourceKey,
                    Dependencies = AssetsQueryInterceptor.DefaultDependencyProvider
                };
            }

            if (effectiveContext != null && effectiveContext.Dependencies == null)
            {
                effectiveContext = new ResolveContext
                {
                    CallerSourceKey = effectiveContext.CallerSourceKey,
                    CallerIsMap = effectiveContext.CallerIsMap,
                    Dependencies = AssetsQueryInterceptor.DefaultDependencyProvider
                };
            }

            if (contextStack == null)
            {
                contextStack = new Stack<FindContextFrame>();
            }

            contextStack.Push(new FindContextFrame
            {
                Context = effectiveContext,
                ExactIdentity = exactIdentity,
                SiteLabel = siteLabel,
                IsGenerationFrame = true,
                TargetAssetType = EAssetType.ITEM
            });

            AssetsQueryInterceptor.RecordGenerationFrameOpened();
            return true;
        }

        /// <summary>
        /// Opens a generation frame from an asset instance the entry already holds (E line: the
        /// Item(ItemAsset, EItemOrigin) constructor). The record is looked up by REFERENCE identity in
        /// the published snapshot, never from a query result, so the frame can only ever describe the
        /// very asset the caller passed in. An asset the snapshot does not own opens no frame.
        /// </summary>
        internal static bool BeginAssetFrame(Asset asset, string siteLabel)
        {
            if (asset == null)
            {
                return false;
            }

            IdentityIndex index;
            LiveAssetSnapshot liveAssets;
            if (!RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets) || index == null || liveAssets == null)
            {
                return false;
            }

            IdentityRecord record;
            if (!liveAssets.TryGetRecord(asset, out record) || record == null)
            {
                return false;
            }

            bool pushed = BeginGenerationFrame(null, record, siteLabel);
            if (pushed)
            {
                FindContextFrame frame = CurrentFrame;
                if (frame != null) frame.ExpectedAsset = asset;
            }
            return pushed;
        }

        internal static void EndGenerationFrame(bool pushed)
        {
            PopContext(pushed);
        }

        /// <summary>
        /// Opens a frame that may only answer with this exact identity AND this exact asset instance.
        ///
        /// Unlike <see cref="BeginGenerationFrame"/> it never derives a caller source from the hint, never falls
        /// back to <c>ContextResolver.Resolve</c>, and never consults the redirector chain. The caller (the C-phase
        /// spawn pre-check) must already have confirmed BOTH values from one runtime snapshot, and must pass the
        /// ALREADY stamped identity: re-deriving it here would drop the conflict-group flag back to false.
        /// </summary>
        internal static bool BeginExactGenerationFrame(ItemIdentity exact, Asset expectedAsset, string siteLabel)
        {
            if (exact == null || !exact.Stamped || expectedAsset == null)
            {
                return false;
            }

            if (contextStack == null)
            {
                contextStack = new Stack<FindContextFrame>();
            }

            contextStack.Push(new FindContextFrame
            {
                Context = null,
                ExactIdentity = exact,
                SiteLabel = siteLabel,
                IsGenerationFrame = true,
                ExactOnly = true,
                ExpectedAsset = expectedAsset,
                TargetAssetType = EAssetType.ITEM
            });

            AssetsQueryInterceptor.RecordGenerationFrameOpened();
            return true;
        }

        /// <summary>
        /// D7: narrows the innermost generation frame to the bundle of a spawn table that is taking part
        /// in the generation. Loot tables, animal rewards, farm growth, airdrops and the three mod-hook
        /// spawners all resolve a legacy id through SpawnTableTool and then construct the item from that
        /// bare number, so the item lookup runs after the table has already decided which bundle the
        /// number came from; keeping the outer referencer (a map, or nothing) would throw that away.
        /// Fail-closed by design: outside a generation frame, with an empty source key, or for a table the
        /// published snapshot does not own, the frame is left untouched and vanilla keeps winning.
        /// </summary>
        internal static bool RefineGenerationReferencer(string sourceKey)
        {
            if (string.IsNullOrEmpty(sourceKey))
            {
                return false;
            }

            FindContextFrame frame = CurrentFrame;
            if (frame == null || !frame.IsGenerationFrame)
            {
                return false;
            }

            // Already refined to this exact bundle: no state change, but still report success so the
            // caller does not treat a repeated entry in the same table as a failure.
            ResolveContext previous = frame.Context;
            string previousSource = previous != null ? previous.CallerSourceKey : null;
            if (previous != null
                && frame.ReferencerRefined
                && string.Equals(previousSource, sourceKey, StringComparison.Ordinal))
            {
                return true;
            }

            // C-2: remember the entry's own context before the FIRST refinement of this frame. Later
            // refinements in the same draw still overwrite Context, but the table-draw boundary restores
            // these saved values without guessing.
            if (!frame.ReferencerRefined)
            {
                frame.BaseContext = previous;
                frame.BaseExactIdentity = frame.ExactIdentity;
            }

            IDependencyProvider deps = (previous != null && previous.Dependencies != null)
                ? previous.Dependencies
                : AssetsQueryInterceptor.DefaultDependencyProvider;

            // The table now describes the referencer, so the map hint no longer applies: the number was
            // read out of the table, not out of the level.
            frame.Context = new ResolveContext
            {
                CallerSourceKey = sourceKey,
                CallerIsMap = false,
                Dependencies = deps
            };

            // The entry's own exact identity (an asset held in hand, a vendor target) described the
            // referencer, not the item about to be constructed from the table, so it must not keep
            // shadowing the refined context in BuildEffectiveContext.
            frame.ExactIdentity = null;
            frame.ReferencerRefined = true;

            AssetsQueryInterceptor.RecordGenerationReferencerRefined();
            return true;
        }

        /// <summary>
        /// C-2: restores the innermost generation frame to the referencer it was opened with, undoing a
        /// D7 spawn-table refinement. Called before each ItemTable.getItem() draw so the table author of
        /// the previous item cannot leak into the next item of the same map batch. Only a refined
        /// generation frame changes; plain query frames and unrefined frames are untouched and return false.
        /// </summary>
        internal static bool RestoreGenerationReferencerBase()
        {
            FindContextFrame frame = CurrentFrame;
            if (frame == null || !frame.IsGenerationFrame || !frame.ReferencerRefined)
            {
                return false;
            }

            frame.Context = frame.BaseContext;
            frame.ExactIdentity = frame.BaseExactIdentity;
            frame.ReferencerRefined = false;
            AssetsQueryInterceptor.RecordGenerationReferencerRestored();
            return true;
        }

        internal static bool IsGenerationFrameActive
        {
            get
            {
                FindContextFrame frame = CurrentFrame;
                return frame != null && frame.IsGenerationFrame;
            }
        }

        /// <summary>
        /// The stamped identity of an exact-only generation frame, or null when the innermost frame is not one.
        ///
        /// Only the C-phase world construction opens such frames, and it always pairs the identity with one
        /// confirmed asset before opening it. The read-back constructor stamp uses this verbatim instead of
        /// re-resolving by id, so "the model got our asset" and "the stamp names our source" cannot disagree.
        /// </summary>
        internal static ItemIdentity CurrentExactIdentity
        {
            get
            {
                FindContextFrame frame = CurrentFrame;
                if (frame == null || !frame.ExactOnly)
                {
                    return null;
                }

                return frame.ExactIdentity;
            }
        }

        /// <summary>
        /// True when the innermost frame is a generation frame producing <paramref name="type"/>. Used by
        /// the spawn-table refinement, which must not touch a table that is being resolved for a vehicle
        /// or animal target even when an item entry happens to be on the stack.
        /// </summary>
        internal static bool IsGenerationFrameTargeting(EAssetType type)
        {
            FindContextFrame frame = CurrentFrame;
            return frame != null && frame.IsGenerationFrame && frame.TargetAssetType == type;
        }

        /// <summary>
        /// Resolves the identity for a read-back style construction (Item(ushort, byte, byte, byte[]))
        /// inside a generation frame. Only the innermost generation frame may answer, and only when the
        /// referencer is unambiguous: a bare number with no referencer refuses, so the caller keeps the
        /// vanilla behaviour instead of inventing a source.
        /// </summary>
        internal static bool TryCaptureGenerationIdentity(ushort id, out IdentityRecord record, out bool inConflictGroup)
        {
            record = null;
            inConflictGroup = false;

            if (id == 0)
            {
                AssetsQueryInterceptor.RecordGenerationFallbackNoContext();
                return false;
            }

            FindContextFrame frame = CurrentFrame;
            if (frame == null || !frame.IsGenerationFrame)
            {
                return false;
            }

            IdentityIndex index;
            LiveAssetSnapshot liveAssets;
            if (!RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets) || index == null || liveAssets == null)
            {
                return false;
            }

            IReadOnlyList<IdentityRecord> candidates;
            if (!TryGetCandidates(index, id, out candidates))
            {
                return false;
            }

            inConflictGroup = candidates.Count > 1;

            IdentityRecord chosen = null;
            if (!frame.ExactOnly && frame.ExpectedAsset != null)
            {
                // RC8 Finding 4: a non-ExactOnly asset frame carries the exact live asset instance. Prefer
                // the record whose live asset is ReferenceEquals(ExpectedAsset); if this frame's id cannot
                // be tied to that instance, fail closed instead of stamping another same-key record.
                chosen = AssetsQueryInterceptor.TryFindCandidateByExpectedAsset(candidates, liveAssets, frame.ExpectedAsset);
                if (chosen == null)
                {
                    return false;
                }
            }
            else
            {
                chosen = AssetsQueryInterceptor.TryFindExactCandidate(candidates, frame.ExactIdentity);
                if (chosen == null && frame.ExactOnly)
                {
                    // C phase guard 1: an exact-only frame that did not match exactly answers "no identity" and
                    // stops. Deriving one from the caller source would hand out an identity the spawn side never
                    // confirmed, and the no-context counter must stay untouched because an item outside every
                    // conflict group is a normal outcome, not an entry that forgot its source.
                    return false;
                }

                if (chosen == null)
                {
                    ResolveContext effectiveCtx = AssetsQueryInterceptor.BuildEffectiveContext(
                        frame, AssetsQueryInterceptor.DefaultDependencyProvider);
                    ResolutionResult resolution = ContextResolver.Resolve(index, EAssetType.ITEM, id, effectiveCtx);
                    if (!resolution.IsConfirmed || resolution.Resolved == null)
                    {
                        AssetsQueryInterceptor.RecordGenerationFallbackNoContext();
                        return false;
                    }

                    chosen = resolution.Resolved;
                    if (resolution.Kind == ResolutionKind.Dependency)
                    {
                        AssetsQueryInterceptor.RecordGenerationDependencyResolved();
                    }
                }
            }

            record = chosen;
            AssetsFindContextScope.RecordCtorResolution(chosen, inConflictGroup);
            AssetsQueryInterceptor.RecordGenerationResolutionConfirmed();
            return true;
        }

        private static ItemIdentity BuildHintIdentity(IdentityRecord hint)
        {
            return hint == null ? null : ItemIdentity.FromRecord(hint, false, "generation-hint", "entry supplied an exact record");
        }

        private static bool TryGetCandidates(IdentityIndex index, ushort id, out IReadOnlyList<IdentityRecord> candidates)
        {
            candidates = null;
            List<IdentityRecord> raw;
            if (!index.TryGet(new AssetIdKey(EAssetType.ITEM, id), out raw) || raw == null || raw.Count == 0)
            {
                return false;
            }

            candidates = raw;
            return true;
        }

        /// <summary>
        /// Test-only compatibility wildcard: ExpectedId == 0 accepts the first resolution recorded
        /// while this slot is active. Production constructor prefixes must call the overload with
        /// the constructor's newID. newID == 0 is safe because id 0 never resolves an asset and
        /// Item constructors return before getState. The stack is paired by Harmony Prefix/Finalizer;
        /// abnormal stack imbalance is not repaired here (no behavior change).
        /// </summary>
        internal static void BeginCtorCapture()
        {
            BeginCtorCapture(0);
        }

        internal static void BeginCtorCapture(ushort expectedId)
        {
            if (ctorCaptureStack == null)
            {
                ctorCaptureStack = new Stack<CtorCaptureSlot>();
            }

            ctorCaptureStack.Push(new CtorCaptureSlot { ExpectedId = expectedId });
        }

        /// <summary>
        /// Records a resolution for the innermost constructor capture slot. Only the first matching
        /// ITEM record is kept: an already captured slot rejects later records; non-ITEM records are
        /// rejected (by-guid/redirector paths can surface them); ExpectedId == 0 is the test-only
        /// wildcard; otherwise the record id must equal the constructor's newID, or the queried id
        /// must equal it (by-id redirector whose target record has a different id).
        /// </summary>
        internal static void RecordCtorResolution(IdentityRecord record, bool inConflictGroup, ushort queriedId = 0)
        {
            if (record == null || ctorCaptureStack == null || ctorCaptureStack.Count == 0)
            {
                return;
            }

            CtorCaptureSlot top = ctorCaptureStack.Peek();
            if (top.Captured)
            {
                return;
            }

            if (record.Type != EAssetType.ITEM)
            {
                return;
            }

            if (top.ExpectedId != 0 && record.Id != top.ExpectedId && queriedId != top.ExpectedId)
            {
                return;
            }

            top.Captured = true;
            top.Record = record;
            top.InConflictGroup = inConflictGroup;
        }

        internal static bool EndCtorCapture(out IdentityRecord record, out bool inConflictGroup)
        {
            if (ctorCaptureStack == null || ctorCaptureStack.Count == 0)
            {
                record = null;
                inConflictGroup = false;
                return false;
            }

            CtorCaptureSlot top = ctorCaptureStack.Pop();
            if (!top.Captured || top.Record == null)
            {
                record = null;
                inConflictGroup = false;
                return false;
            }

            record = top.Record;
            inConflictGroup = top.InConflictGroup;
            AssetsQueryInterceptor.RecordCtorBindingCaptured();
            return true;
        }

        internal static void ResetThreadStateForTesting()
        {
            bypassDepth = 0;
            if (contextStack != null)
            {
                contextStack.Clear();
            }

            if (ctorCaptureStack != null)
            {
                ctorCaptureStack.Clear();
            }
        }
    }

    /// <summary>
    /// Pure managed B3 native query takeover logic (Assets.find(EAssetType, ushort) & Assets.find(Guid)).
    /// Always runs read-only against immutable published snapshots and never guesses when ambiguous.
    /// </summary>
    internal static class AssetsQueryInterceptor
    {
        private const int MaxRedirectorHops = 32;

        internal static IDependencyProvider DefaultDependencyProvider = NullDependencyProvider.Instance;
        internal static Func<Guid, Asset> VanillaFindByGuid = null;

        private static long totalBypassed;
        private static long totalDeferredBeforeIndex;
        private static long totalByTypeIdLookups;
        private static long totalByTypeIdOverridden;
        private static long totalByTypeIdFallbackAmbiguous;
        private static long totalByGuidLookups;
        private static long totalByGuidOverridden;
        private static long totalByGuidFallbackAmbiguous;
        private static long totalRedirectorFollows;
        private static long totalRedirectorLoopFallbacks;
        private static long totalCtorBindingsCaptured;
        private static long totalGenerationFramesOpened;
        private static long totalGenerationResolutionsConfirmed;
        private static long totalGenerationDependencyResolved;
        private static long totalGenerationFallbacksNoContext;
        private static long totalGenerationReferencerRefined;
        private static long totalGenerationReferencerRestored;
        private static long totalGenerationRefineSkippedNoFrame;
        private static long totalGenerationRefineSkippedNotItemTarget;
        private static long totalGenerationRefineSkippedTableUnknown;

        internal static void RecordCtorBindingCaptured()
        {
            Interlocked.Increment(ref totalCtorBindingsCaptured);
        }

        internal static void RecordGenerationFrameOpened()
        {
            Interlocked.Increment(ref totalGenerationFramesOpened);
        }

        internal static void RecordGenerationResolutionConfirmed()
        {
            Interlocked.Increment(ref totalGenerationResolutionsConfirmed);
        }

        internal static void RecordGenerationFallbackNoContext()
        {
            Interlocked.Increment(ref totalGenerationFallbacksNoContext);
        }

        internal static void RecordGenerationDependencyResolved()
        {
            Interlocked.Increment(ref totalGenerationDependencyResolved);
        }

        internal static void RecordGenerationReferencerRefined()
        {
            Interlocked.Increment(ref totalGenerationReferencerRefined);
        }

        internal static void RecordGenerationReferencerRestored()
        {
            Interlocked.Increment(ref totalGenerationReferencerRestored);
        }

        internal static void RecordGenerationRefineSkippedNoFrame()
        {
            Interlocked.Increment(ref totalGenerationRefineSkippedNoFrame);
        }

        internal static void RecordGenerationRefineSkippedNotItemTarget()
        {
            Interlocked.Increment(ref totalGenerationRefineSkippedNotItemTarget);
        }

        internal static void RecordGenerationRefineSkippedTableUnknown()
        {
            Interlocked.Increment(ref totalGenerationRefineSkippedTableUnknown);
        }

        internal static bool IsMappingObservationCurrent(LiveAssetSnapshot snapshot, AssetMappingObservation observation)
        {
            if (snapshot == null || observation == null)
            {
                return false;
            }

            if (!observation.IsUsable || observation.IsLoading)
            {
                return false;
            }

            if (observation.Mapping == null || observation.AssetDictionary == null || observation.AssetList == null)
            {
                return false;
            }

            if (observation.AssetDictionary.Count == 0 || observation.AssetList.Count == 0)
            {
                return false;
            }

            if (snapshot.MappingInstance == null || !ReferenceEquals(observation.Mapping, snapshot.MappingInstance))
            {
                return false;
            }

            return true;
        }

        internal static bool IsUnregisteredInMapping(
            Asset candidate,
            Guid guid,
            LiveAssetSnapshot snapshot,
            AssetMappingObservation observation)
        {
            if (candidate == null)
            {
                return false;
            }

            if (!IsMappingObservationCurrent(snapshot, observation))
            {
                return false;
            }

            if (guid != Guid.Empty && observation.AssetDictionary.ContainsKey(guid))
            {
                return false;
            }

            if (candidate.GUID != Guid.Empty && observation.AssetDictionary.ContainsKey(candidate.GUID))
            {
                return false;
            }

            List<Asset> list = observation.AssetList;
            for (int i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], candidate))
                {
                    return false;
                }
            }

            return true;
        }

        internal static bool IsReachableByGiveAsset(
            ItemAsset candidate,
            IdentityIndex index,
            LiveAssetSnapshot liveAssets,
            AssetMappingObservation observation)
        {
            if (candidate == null || index == null || liveAssets == null || observation == null || candidate.isPro)
            {
                return false;
            }

            if (!IsMappingObservationCurrent(liveAssets, observation))
            {
                return false;
            }

            ushort id;
            try
            {
                id = candidate.id;
            }
            catch
            {
                return false;
            }

            if (id == 0)
            {
                return false;
            }

            IdentityRecord anchor;
            if (!liveAssets.TryGetRecord(candidate, out anchor) || anchor == null || anchor.Id == 0 || anchor.Id != id)
            {
                return false;
            }

            List<IdentityRecord> bucket;
            if (index.TryGet(new AssetIdKey(EAssetType.ITEM, anchor.Id), out bucket) && bucket != null && bucket.Count > 1)
            {
                // GiveAsset opens BeginAssetFrame(candidate) -> anchor; TryResolveByTypeAndId requires
                // Count > 1 and resolves TryFindExactCandidate(bucket, hint). It must pick a record whose
                // live asset IS this exact candidate instance.
                ItemIdentity hint = ItemIdentity.FromRecord(anchor, false, "generation-hint", "GiveAsset frame reachability check");
                IdentityRecord chosen = TryFindExactCandidate(bucket, hint);
                Asset resolved;
                if (chosen != null && liveAssets.TryGetAsset(chosen, out resolved) && ReferenceEquals(resolved, candidate))
                {
                    return true;
                }

                return false;
            }

            // Count <= 1: the existing exact frame does NOT take over (AssetsQueryInterceptor.cs:646-649),
            // so the numeric path only works when the original legacy table directly maps this id to this
            // exact candidate (e.g. a duplicate-GUID loser that was still added to legacyAssetsTable before
            // the GUID conflict return at Assets.cs:771-775).
            Dictionary<ushort, Asset> legacyItems;
            if (observation.LegacyAssetsTable == null
                || !observation.LegacyAssetsTable.TryGetValue(EAssetType.ITEM, out legacyItems)
                || legacyItems == null)
            {
                return false;
            }

            Asset direct;
            return legacyItems.TryGetValue(anchor.Id, out direct) && ReferenceEquals(direct, candidate);
        }

        internal static bool TryResolveByTypeAndId(
            EAssetType type,
            ushort id,
            IdentityIndex index,
            LiveAssetSnapshot liveAssets,
            IDependencyProvider dependencyProvider,
            out bool shouldOverride,
            out Asset resolvedAsset,
            out IdentityRecord resolvedRecord,
            out bool inConflictGroup)
        {
            shouldOverride = false;
            resolvedAsset = null;
            resolvedRecord = null;
            inConflictGroup = false;

            if (AssetsFindContextScope.IsBypassed)
            {
                Interlocked.Increment(ref totalBypassed);
                return false;
            }

            if (index == null || liveAssets == null)
            {
                Interlocked.Increment(ref totalDeferredBeforeIndex);
                return false;
            }

            if (type != EAssetType.ITEM || id == 0)
            {
                return false;
            }

            Interlocked.Increment(ref totalByTypeIdLookups);

            IReadOnlyList<IdentityRecord> candidates = null;
            List<IdentityRecord> rawCandidates;
            if (!index.TryGet(new AssetIdKey(type, id), out rawCandidates) || rawCandidates == null || rawCandidates.Count <= 1)
            {
                return false;
            }
            candidates = rawCandidates;

            inConflictGroup = true;

            FindContextFrame frame = AssetsFindContextScope.CurrentFrame;
            if (frame == null)
            {
                Interlocked.Increment(ref totalByTypeIdFallbackAmbiguous);
                return false;
            }

            bool exactOnly = frame.ExactOnly;
            ResolveContext effectiveCtx = BuildEffectiveContext(frame, dependencyProvider);
            IdentityRecord chosenRecord = null;
            if (!exactOnly && frame.ExpectedAsset != null)
            {
                // RC8 Finding 4: the asset instance opened by BeginAssetFrame is authoritative even when
                // Guid/SourceKey/RelativePath are identical (same-source/empty-GUID records). ExactOnly
                // keeps its existing ExactIdentity path unchanged.
                chosenRecord = AssetsQueryInterceptor.TryFindCandidateByExpectedAsset(candidates, liveAssets, frame.ExpectedAsset);
            }
            if (chosenRecord == null)
            {
                chosenRecord = TryFindExactCandidate(candidates, frame.ExactIdentity);
            }

            if (chosenRecord == null && exactOnly)
            {
                // C phase guard 2: no exact match inside an exact-only frame means "not ours", counted in the
                // existing ambiguous bucket, never resolved by guessing the caller's source.
                Interlocked.Increment(ref totalByTypeIdFallbackAmbiguous);
                return false;
            }

            if (chosenRecord == null)
            {
                ResolutionResult resolution = ContextResolver.Resolve(index, type, id, effectiveCtx);
                if (!resolution.IsConfirmed || resolution.Resolved == null)
                {
                    Interlocked.Increment(ref totalByTypeIdFallbackAmbiguous);
                    // A generation entry already named its referencer and that referencer cannot decide
                    // this id: the entry keeps the vanilla winner instead of guessing, which is exactly
                    // the no-context fallback the generation telemetry counts (design change 5 item ii).
                    if (frame.IsGenerationFrame)
                    {
                        RecordGenerationFallbackNoContext();
                    }

                    return false;
                }

                chosenRecord = resolution.Resolved;

                // C-1 (Important-2): ground items built by ItemManager.generateItems/respawnItems are
                // constructed with Item(ushort, EItemOrigin); the Assets.find(type,id) call inside that
                // ctor lands here (the b3-ctor stamp captures this resolution), not in
                // TryCaptureGenerationIdentity. Count the same Dependency decision at both generation
                // consumption points so the S1 ground evidence has a counter.
                if (frame.IsGenerationFrame && resolution.Kind == ResolutionKind.Dependency)
                {
                    RecordGenerationDependencyResolved();
                }
            }

            Asset liveAsset;
            if (!liveAssets.TryGetAsset(chosenRecord, out liveAsset) || liveAsset == null)
            {
                Interlocked.Increment(ref totalByTypeIdFallbackAmbiguous);
                return false;
            }

            bool redirectCompleted = FollowRedirectors(
                ref liveAsset,
                ref chosenRecord,
                liveAssets,
                effectiveCtx,
                type + ":" + id);

            if (!redirectCompleted)
            {
                Interlocked.Increment(ref totalByTypeIdFallbackAmbiguous);
                return false;
            }

            Interlocked.Increment(ref totalByTypeIdOverridden);
            shouldOverride = true;
            resolvedAsset = liveAsset;
            resolvedRecord = chosenRecord;
            if (chosenRecord != null)
            {
                AssetsFindContextScope.RecordCtorResolution(chosenRecord, true, id);
            }

            return true;
        }

        internal static bool TryResolveByGuid(
            Guid guid,
            IdentityIndex index,
            LiveAssetSnapshot liveAssets,
            IDependencyProvider dependencyProvider,
            out bool shouldOverride,
            out Asset resolvedAsset,
            out IdentityRecord resolvedRecord,
            AssetMappingObservation mappingObservation = null)
        {
            shouldOverride = false;
            resolvedAsset = null;
            resolvedRecord = null;

            if (AssetsFindContextScope.IsBypassed)
            {
                Interlocked.Increment(ref totalBypassed);
                return false;
            }

            if (index == null || liveAssets == null)
            {
                Interlocked.Increment(ref totalDeferredBeforeIndex);
                return false;
            }

            if (guid == Guid.Empty)
            {
                return false;
            }

            Interlocked.Increment(ref totalByGuidLookups);

            IReadOnlyList<IdentityRecord> candidates;
            if (!liveAssets.TryGetRecordsByGuid(guid, out candidates) || candidates == null || candidates.Count == 0)
            {
                return false;
            }

            FindContextFrame frame = AssetsFindContextScope.CurrentFrame;

            ResolveContext effectiveCtx;
            IdentityRecord chosenRecord;

            if (candidates.Count == 1)
            {
                // Preserve the C-phase exact-only guard (a null frame is allowed for GUID fallback).
                if (frame != null && frame.ExactOnly)
                {
                    Interlocked.Increment(ref totalByGuidFallbackAmbiguous);
                    return false;
                }

                IdentityRecord single = candidates[0];
                if (!liveAssets.IsHiddenFromVanillaMapping(single))
                {
                    return false;
                }

                Asset singleAsset;
                if (!liveAssets.TryGetAsset(single, out singleAsset) || !(singleAsset is ItemAsset))
                {
                    return false;
                }

                // Explicit branch: either the test supplied a full mapping observation, or we capture the
                // current original mapping ourselves. Any read failure lets vanilla continue.
                AssetMappingObservation observation = mappingObservation;
                if (observation == null && !UnturnedReflection.TryCaptureCurrentAssetMapping(out observation))
                {
                    return false;
                }

                if (!IsUnregisteredInMapping(singleAsset, guid, liveAssets, observation))
                {
                    // Mapping swapped, loading, empty, unreadable, candidate now registered, or another
                    // owner holds this GUID: do not skip vanilla, keep the original result.
                    Interlocked.Increment(ref totalByGuidFallbackAmbiguous);
                    return false;
                }

                // CommandGive.GiveAsset awards by asset.id, not by the asset instance. Only take over a
                // hidden GUID when the existing numeric give path provably returns this exact instance;
                // otherwise /give <GUID> can award the current legacy-id owner (or nothing). Same
                // fail-closed rule as the name fallback.
                if (!IsReachableByGiveAsset((ItemAsset)singleAsset, index, liveAssets, observation))
                {
                    Interlocked.Increment(ref totalByGuidFallbackAmbiguous);
                    return false;
                }

                chosenRecord = single;
                effectiveCtx = BuildEffectiveContext(frame, dependencyProvider);
            }
            else
            {
                if (frame == null)
                {
                    Interlocked.Increment(ref totalByGuidFallbackAmbiguous);
                    return false;
                }

                effectiveCtx = BuildEffectiveContext(frame, dependencyProvider);
                chosenRecord = TryFindExactCandidate(candidates, frame.ExactIdentity);

                if (chosenRecord == null && frame.ExactOnly)
                {
                    // C phase guard 3: same rule as the type/id path - an exact-only frame that did not match
                    // exactly answers "not ours" and never walks the GUID disambiguation.
                    Interlocked.Increment(ref totalByGuidFallbackAmbiguous);
                    return false;
                }

                if (chosenRecord == null)
                {
                    chosenRecord = DisambiguateGuidCandidates(candidates, effectiveCtx);
                }

                if (chosenRecord == null)
                {
                    Interlocked.Increment(ref totalByGuidFallbackAmbiguous);
                    return false;
                }
            }

            Asset liveAsset;
            if (!liveAssets.TryGetAsset(chosenRecord, out liveAsset) || liveAsset == null)
            {
                Interlocked.Increment(ref totalByGuidFallbackAmbiguous);
                return false;
            }

            bool redirectCompleted = FollowRedirectors(
                ref liveAsset,
                ref chosenRecord,
                liveAssets,
                effectiveCtx,
                "guid:" + guid);

            if (!redirectCompleted)
            {
                Interlocked.Increment(ref totalByGuidFallbackAmbiguous);
                return false;
            }

            Interlocked.Increment(ref totalByGuidOverridden);
            shouldOverride = true;
            resolvedAsset = liveAsset;
            resolvedRecord = chosenRecord;
            if (chosenRecord != null)
            {
                AssetsFindContextScope.RecordCtorResolution(chosenRecord, true);
            }

            return true;
        }

        private static bool FollowRedirectors(
            ref Asset asset,
            ref IdentityRecord record,
            LiveAssetSnapshot liveAssets,
            ResolveContext effectiveCtx,
            string originDesc)
        {
            if (!(asset is RedirectorAsset))
            {
                return true;
            }

            Interlocked.Increment(ref totalRedirectorFollows);

            int hops = 0;
            Asset current = asset;
            IdentityRecord currentRecord = record;

            while (current is RedirectorAsset redirector)
            {
                Guid targetGuid = redirector.TargetGuid;
                if (targetGuid == Guid.Empty)
                {
                    current = null;
                    break;
                }

                string redirSource = currentRecord != null && !string.IsNullOrEmpty(currentRecord.SourceKey)
                    ? currentRecord.SourceKey
                    : (effectiveCtx != null ? effectiveCtx.CallerSourceKey : null);

                ResolveContext hopContext = new ResolveContext
                {
                    CallerSourceKey = redirSource,
                    CallerIsMap = effectiveCtx != null && effectiveCtx.CallerIsMap,
                    Dependencies = effectiveCtx != null ? effectiveCtx.Dependencies : DefaultDependencyProvider
                };

                Asset nextAsset = null;
                IdentityRecord nextRecord = null;
                IReadOnlyList<IdentityRecord> guidCandidates;
                if (liveAssets.TryGetRecordsByGuid(targetGuid, out guidCandidates) && guidCandidates != null && guidCandidates.Count > 0)
                {
                    if (guidCandidates.Count == 1)
                    {
                        nextRecord = guidCandidates[0];
                    }
                    else
                    {
                        nextRecord = DisambiguateGuidCandidates(guidCandidates, hopContext);
                        if (nextRecord == null)
                        {
                            return false;
                        }
                    }

                    if (!liveAssets.TryGetAsset(nextRecord, out nextAsset))
                    {
                        nextAsset = null;
                    }
                }
                else if (VanillaFindByGuid != null)
                {
                    AssetsFindContextScope.EnterBypass();
                    try
                    {
                        nextAsset = VanillaFindByGuid(targetGuid);
                    }
                    finally
                    {
                        AssetsFindContextScope.ExitBypass();
                    }

                    if (nextAsset != null)
                    {
                        liveAssets.TryGetRecord(nextAsset, out nextRecord);
                    }
                }

                current = nextAsset;
                currentRecord = nextRecord;
                hops++;

                if (hops > MaxRedirectorHops)
                {
                    Interlocked.Increment(ref totalRedirectorLoopFallbacks);
                    UnboundIDPlugin.SafeLogWarning("B3: Aborted redirector chain >32 hops for " + originDesc + ".");
                    asset = null;
                    record = currentRecord;
                    return true;
                }
            }

            asset = current;
            record = currentRecord;
            return true;
        }

        internal static ResolveContext BuildEffectiveContext(FindContextFrame frame, IDependencyProvider dependencyProvider)
        {
            ResolveContext baseCtx = frame != null ? frame.Context : null;
            IDependencyProvider deps = (baseCtx != null && baseCtx.Dependencies != null)
                ? baseCtx.Dependencies
                : (dependencyProvider ?? DefaultDependencyProvider ?? NullDependencyProvider.Instance);

            string callerSource = baseCtx != null ? baseCtx.CallerSourceKey : null;
            if (string.IsNullOrEmpty(callerSource) && frame != null && frame.ExactIdentity != null)
            {
                callerSource = frame.ExactIdentity.SourceKey;
            }

            return new ResolveContext
            {
                CallerSourceKey = callerSource,
                CallerIsMap = baseCtx != null && baseCtx.CallerIsMap,
                Dependencies = deps
            };
        }

        /// <summary>
        /// RC8 Finding 4: picks the unique candidate whose live asset is the exact reference supplied
        /// by an asset frame. Returns null when no candidate (or more than one) maps to that instance,
        /// so callers can fall back (TryResolveByTypeAndId) or fail closed (identity stamping).
        /// </summary>
        internal static IdentityRecord TryFindCandidateByExpectedAsset(IReadOnlyList<IdentityRecord> candidates, LiveAssetSnapshot liveAssets, Asset expectedAsset)
        {
            if (candidates == null || liveAssets == null || expectedAsset == null)
            {
                return null;
            }
            IdentityRecord found = null;
            for (int index = 0; index < candidates.Count; index++)
            {
                IdentityRecord candidate = candidates[index];
                if (candidate == null) continue;
                Asset liveAsset;
                if (!liveAssets.TryGetAsset(candidate, out liveAsset) || !ReferenceEquals(liveAsset, expectedAsset)) continue;
                if (found != null && !ReferenceEquals(found, candidate))
                {
                    return null;
                }
                found = candidate;
            }
            return found;
        }

        internal static IdentityRecord TryFindExactCandidate(IReadOnlyList<IdentityRecord> candidates, ItemIdentity exact)
        {
            if (candidates == null || exact == null || !exact.Stamped)
            {
                return null;
            }

            if (exact.Guid != Guid.Empty)
            {
                IdentityRecord guidMatch = null;
                int guidMatchCount = 0;
                for (int i = 0; i < candidates.Count; i++)
                {
                    IdentityRecord c = candidates[i];
                    if (c == null || c.Guid != exact.Guid)
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(exact.SourceKey)
                        && !string.Equals(c.SourceKey, exact.SourceKey, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(exact.RelativePath)
                        && string.Equals(c.RelativePath, exact.RelativePath, StringComparison.OrdinalIgnoreCase))
                    {
                        return c;
                    }

                    guidMatch = c;
                    guidMatchCount++;
                }

                if (guidMatchCount == 1)
                {
                    return guidMatch;
                }
            }

            if (!string.IsNullOrEmpty(exact.SourceKey) && !string.IsNullOrEmpty(exact.RelativePath))
            {
                IdentityRecord pathMatch = null;
                int pathMatchCount = 0;
                for (int i = 0; i < candidates.Count; i++)
                {
                    IdentityRecord c = candidates[i];
                    if (c != null
                        && string.Equals(c.SourceKey, exact.SourceKey, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(c.RelativePath, exact.RelativePath, StringComparison.OrdinalIgnoreCase))
                    {
                        pathMatch = c;
                        pathMatchCount++;
                    }
                }

                if (pathMatchCount == 1)
                {
                    return pathMatch;
                }
            }

            return null;
        }

        private static IdentityRecord DisambiguateGuidCandidates(IReadOnlyList<IdentityRecord> candidates, ResolveContext ctx)
        {
            if (candidates == null || candidates.Count == 0 || ctx == null)
            {
                return null;
            }

            if (!string.IsNullOrEmpty(ctx.CallerSourceKey))
            {
                IdentityRecord sameSource = null;
                int sameSourceCount = 0;
                for (int i = 0; i < candidates.Count; i++)
                {
                    IdentityRecord c = candidates[i];
                    if (c != null && string.Equals(c.SourceKey, ctx.CallerSourceKey, StringComparison.OrdinalIgnoreCase))
                    {
                        sameSource = c;
                        sameSourceCount++;
                    }
                }

                if (sameSourceCount == 1)
                {
                    return sameSource;
                }

                if (sameSourceCount > 1)
                {
                    return null;
                }
            }

            if (!string.IsNullOrEmpty(ctx.CallerSourceKey) && ctx.Dependencies != null)
            {
                IReadOnlyCollection<string> deps = ctx.Dependencies.GetDependencySourceKeys(ctx.CallerSourceKey);
                if (deps != null && deps.Count > 0)
                {
                    HashSet<string> depSet = new HashSet<string>(deps, StringComparer.OrdinalIgnoreCase);
                    IdentityRecord depMatch = null;
                    int depMatchCount = 0;
                    for (int i = 0; i < candidates.Count; i++)
                    {
                        IdentityRecord c = candidates[i];
                        if (c != null && !string.IsNullOrEmpty(c.SourceKey) && depSet.Contains(c.SourceKey))
                        {
                            depMatch = c;
                            depMatchCount++;
                        }
                    }

                    if (depMatchCount == 1)
                    {
                        return depMatch;
                    }
                }
            }

            return null;
        }

        internal static AssetsQueryStatsSnapshot SnapshotStats()
        {
            return new AssetsQueryStatsSnapshot
            {
                TotalBypassed = Interlocked.Read(ref totalBypassed),
                TotalDeferredBeforeIndex = Interlocked.Read(ref totalDeferredBeforeIndex),
                TotalByTypeIdLookups = Interlocked.Read(ref totalByTypeIdLookups),
                TotalByTypeIdOverridden = Interlocked.Read(ref totalByTypeIdOverridden),
                TotalByTypeIdFallbackAmbiguous = Interlocked.Read(ref totalByTypeIdFallbackAmbiguous),
                TotalByGuidLookups = Interlocked.Read(ref totalByGuidLookups),
                TotalByGuidOverridden = Interlocked.Read(ref totalByGuidOverridden),
                TotalByGuidFallbackAmbiguous = Interlocked.Read(ref totalByGuidFallbackAmbiguous),
                TotalRedirectorFollows = Interlocked.Read(ref totalRedirectorFollows),
                TotalRedirectorLoopFallbacks = Interlocked.Read(ref totalRedirectorLoopFallbacks),
                TotalCtorBindingsCaptured = Interlocked.Read(ref totalCtorBindingsCaptured),
                TotalGenerationFramesOpened = Interlocked.Read(ref totalGenerationFramesOpened),
                TotalGenerationResolutionsConfirmed = Interlocked.Read(ref totalGenerationResolutionsConfirmed),
                TotalGenerationDependencyResolved = Interlocked.Read(ref totalGenerationDependencyResolved),
                TotalGenerationFallbacksNoContext = Interlocked.Read(ref totalGenerationFallbacksNoContext),
                TotalGenerationReferencerRefined = Interlocked.Read(ref totalGenerationReferencerRefined),
                TotalGenerationReferencerRestored = Interlocked.Read(ref totalGenerationReferencerRestored),
                TotalGenerationRefineSkippedNoFrame = Interlocked.Read(ref totalGenerationRefineSkippedNoFrame),
                TotalGenerationRefineSkippedNotItemTarget = Interlocked.Read(ref totalGenerationRefineSkippedNotItemTarget),
                TotalGenerationRefineSkippedTableUnknown = Interlocked.Read(ref totalGenerationRefineSkippedTableUnknown)
            };
        }

        internal static void ResetStatsForTesting()
        {
            Interlocked.Exchange(ref totalBypassed, 0);
            Interlocked.Exchange(ref totalDeferredBeforeIndex, 0);
            Interlocked.Exchange(ref totalByTypeIdLookups, 0);
            Interlocked.Exchange(ref totalByTypeIdOverridden, 0);
            Interlocked.Exchange(ref totalByTypeIdFallbackAmbiguous, 0);
            Interlocked.Exchange(ref totalByGuidLookups, 0);
            Interlocked.Exchange(ref totalByGuidOverridden, 0);
            Interlocked.Exchange(ref totalByGuidFallbackAmbiguous, 0);
            Interlocked.Exchange(ref totalRedirectorFollows, 0);
            Interlocked.Exchange(ref totalRedirectorLoopFallbacks, 0);
            Interlocked.Exchange(ref totalCtorBindingsCaptured, 0);
            Interlocked.Exchange(ref totalGenerationFramesOpened, 0);
            Interlocked.Exchange(ref totalGenerationResolutionsConfirmed, 0);
            Interlocked.Exchange(ref totalGenerationDependencyResolved, 0);
            Interlocked.Exchange(ref totalGenerationFallbacksNoContext, 0);
            Interlocked.Exchange(ref totalGenerationReferencerRefined, 0);
            Interlocked.Exchange(ref totalGenerationReferencerRestored, 0);
            Interlocked.Exchange(ref totalGenerationRefineSkippedNoFrame, 0);
            Interlocked.Exchange(ref totalGenerationRefineSkippedNotItemTarget, 0);
            Interlocked.Exchange(ref totalGenerationRefineSkippedTableUnknown, 0);
        }
    }
}
