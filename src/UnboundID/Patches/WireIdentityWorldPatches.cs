using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using SDG.NetPak;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Handshake;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Net;
using UnboundID.Resolution;

namespace UnboundID.Patches
{
    /// <summary>
    /// Body-start carrier for one <c>ItemManager.ReceiveItems</c> call.
    ///
    /// Lives in a Harmony <c>__state</c> parameter rather than a thread static so that a message arriving
    /// while another one is still being parsed cannot inherit somebody else's offset. <c>HasBodyStart == false</c>
    /// is the sentinel for "the prefix could not find where the body begins", and the postfix treats it as a
    /// pure no-op - no registration, no counter, no tail interpretation (section 4 of the design, rows 0-4).
    /// </summary>
    internal struct WorldTailScope
    {
        internal bool HasBodyStart;
        internal long BodyStartBit;

        internal WorldTailScope(bool hasBodyStart, long bodyStartBit)
        {
            HasBodyStart = hasBodyStart;
            BodyStartBit = bodyStartBit;
        }
    }

    /// <summary>
    /// Everything the spawn side pre-computed for ONE <c>ItemManager.spawnItem</c> call, including the record,
    /// the live asset and the already-stamped identity that the two call-site wrappers are allowed to use.
    ///
    /// The scope is deliberately value-typed: it is built by the prefix, read by two wrappers, and dropped when
    /// the finalizer pops its holder, so it never outlives the call it describes. <c>HasFrame == false</c> means
    /// "this construction gets no C identity at all" and is pushed as an explicitly EMPTY holder so that a nested
    /// call cannot borrow the outer call's identity (section 7.1, holder lifetime).
    /// </summary>
    internal struct WorldSpawnScope
    {
        internal bool HasFrame;
        internal IdentityRecord Record;
        internal Asset TargetAsset;
        internal ushort TargetAssetId;
        internal int SessionGeneration;
        internal ItemIdentity Identity;
        internal bool InConflictGroup;
        internal bool AssetAccepted;

        /// <summary>
        /// The explicitly EMPTY scope: "this construction gets no C identity".
        ///
        /// Spelled out field by field rather than left as <c>default</c> because the prefix pushes this scope for
        /// every construction it refuses, and the wrappers must be able to distinguish "no frame" from "frame with
        /// nothing in it" without relying on a coincidence of default values.
        /// </summary>
        internal static WorldSpawnScope Empty()
        {
            WorldSpawnScope scope = default(WorldSpawnScope);
            scope.HasFrame = false;
            scope.Record = null;
            scope.TargetAsset = null;
            scope.TargetAssetId = 0;
            scope.SessionGeneration = -1;
            scope.Identity = null;
            scope.InConflictGroup = false;
            scope.AssetAccepted = false;
            return scope;
        }
    }

    /// <summary>
    /// The header fields of one <c>ReceiveItems</c> body, read while walking it (section 3.5).
    /// Kept as a carrier so the walker needs a single pass and the caller can cross-check the header
    /// against the replayed page instead of re-reading the first bytes.
    /// </summary>
    internal struct WorldBodyHeader
    {
        internal byte RegionX;
        internal byte RegionY;
        internal byte Packet;
        internal int ItemCount;

        internal WorldBodyHeader(byte regionX, byte regionY, byte packet, int itemCount)
        {
            RegionX = regionX;
            RegionY = regionY;
            Packet = packet;
            ItemCount = itemCount;
        }
    }

    /// <summary>
    /// One entry of a replayed <c>ReceiveItems</c> body, in page order:
    /// <c>slots[k]</c> is the item the tail addresses as <c>entryIndex == k + 1</c> (section 3.2).
    /// </summary>
    internal struct WorldItemSlot
    {
        internal ushort ItemId;
        internal uint InstanceId;

        internal WorldItemSlot(ushort itemId, uint instanceId)
        {
            ItemId = itemId;
            InstanceId = instanceId;
        }
    }

    /// <summary>
    /// Per-construction holder for the spawn side, pushed on a <c>[ThreadStatic]</c> stack.
    ///
    /// The reference type is what makes the holder both the identity carrier AND the "did I push it" credential
    /// handed to the finalizer: a value-typed <c>__state</c> could not be compared by reference against the stack,
    /// and the finalizer must pop exactly the holder of ITS call - never somebody else's (section 7.1).
    /// </summary>
    internal sealed class WorldSpawnCallSiteHolder
    {
        internal WorldSpawnScope Scope;

        internal WorldSpawnCallSiteHolder(WorldSpawnScope scope)
        {
            Scope = scope;
        }
    }

    /// <summary>
    /// One pending world-item binding: the identity a page announced for one <c>instanceID</c>, waiting for the
    /// matching <c>spawnItem</c> call to claim it.
    ///
    /// <c>WorldKey</c> is the <c>ItemManager.regions</c> array reference that was current when the binding was
    /// published, used as the world generation stamp: after a level change vanilla reallocates that array
    /// (<c>ItemManager.cs:924</c>) and resets <c>instanceCount = 0</c> (<c>:933</c>), so instance ids restart and a
    /// stale binding with the same id must never be consumed for the new world. <c>SessionGeneration</c> is the
    /// handshake generation the page was numbered against, so a binding cannot outlive the table that explains it.
    /// </summary>
    internal sealed class WorldPendingBinding
    {
        internal uint InstanceId;
        internal ushort ItemId;
        internal byte RegionX;
        internal byte RegionY;
        internal ItemIdentity Identity;
        internal object WorldKey;
        internal int SessionGeneration;

        internal WorldPendingBinding(uint instanceId, ushort itemId, byte regionX, byte regionY,
            ItemIdentity identity, object worldKey, int sessionGeneration)
        {
            InstanceId = instanceId;
            ItemId = itemId;
            RegionX = regionX;
            RegionY = regionY;
            Identity = identity;
            WorldKey = worldKey;
            SessionGeneration = sessionGeneration;
        }
    }

    /// <summary>
    /// The pending world-item table (section 7.2).
    ///
    /// Physically separated from the task-2 side table on purpose (section 6.5): that one is a FIFO of bare id
    /// hints with no session or world generation, so it may evict a record that is still waiting to be consumed.
    /// Here the key is <c>instanceID</c>, consumption is one-shot on an exact match, and a full table refuses the
    /// whole page instead of silently dropping somebody's binding.
    /// </summary>
    internal static class WorldPendingTable
    {
        /// <summary>
        /// Same value as the tail's <c>WireIdentityTail.MaxBindings</c>: one page can never announce more entries
        /// than the wire format can address, so a table larger than this could not be reached by a valid page.
        /// </summary>
        internal const int MaxPendingBindings = 4096;

        private static readonly object Sync = new object();
        private static readonly Dictionary<uint, WorldPendingBinding> entries =
            new Dictionary<uint, WorldPendingBinding>();

        /// <summary>
        /// Publishes one page's bindings. See section 3.1.2 for the three ordered steps
        /// (lazy purge, dedupe, then capacity/conflict) and section 7.2 for the per-case table.
        /// </summary>
        internal static bool Publish(IList<WorldPendingBinding> bindings)
        {
            if (bindings == null || bindings.Count == 0)
            {
                // Nothing announced: not a decision, so nothing is accounted either.
                return true;
            }

            object worldKey = WireIdentityWorldOutbound.CurrentWorldRegions;

            lock (Sync)
            {
                // Step 1: lazy purge. Two facts retire a record without anybody consuming it - the world it was
                // announced in is gone (the grid array was reallocated), or the handshake the page was numbered
                // against is no longer the live one. A different runtime-index generation is NOT one of them
                // (section 3.1.3): it is a consumer-side fact, handled after consumption, never a delete reason.
                PruneStaleLocked(worldKey, bindings[0].SessionGeneration);

                // Step 2: dedupe. A key whose five fields all match an existing record is the same announcement
                // again (the peer resent the page); it must be idempotent, not a conflict and not a second slot.
                // A key that exists with ANY field different is not a duplicate - it is a disagreement about what
                // that instance id is, and taking either side would put somebody's identity on the wrong item.
                Dictionary<uint, WorldPendingBinding> accepted =
                    new Dictionary<uint, WorldPendingBinding>(bindings.Count);
                for (int i = 0; i < bindings.Count; i++)
                {
                    WorldPendingBinding candidate = bindings[i];
                    if (candidate == null || candidate.Identity == null || !candidate.Identity.Stamped)
                    {
                        // Not representable; the read side already skipped it, this is belt and braces.
                        continue;
                    }

                    if (candidate.WorldKey == null)
                    {
                        candidate.WorldKey = worldKey;
                    }

                    WorldPendingBinding existing;
                    if (entries.TryGetValue(candidate.InstanceId, out existing))
                    {
                        if (SameBinding(existing, candidate))
                        {
                            continue;
                        }

                        // One page, all or nothing (section 3.1.2): a single disagreement refuses the page and
                        // leaves every existing record exactly as it was.
                        return false;
                    }

                    WorldPendingBinding duplicate;
                    if (accepted.TryGetValue(candidate.InstanceId, out duplicate))
                    {
                        if (SameBinding(duplicate, candidate))
                        {
                            continue;
                        }

                        return false;
                    }

                    accepted.Add(candidate.InstanceId, candidate);
                }

                if (accepted.Count == 0)
                {
                    // Everything was an idempotent repeat: the page succeeded without growing the table.
                    return true;
                }

                if (entries.Count + accepted.Count > MaxPendingBindings)
                {
                    // Full means refuse, never evict: a dropped binding is a wrong identity later, while a
                    // refused page just arrives again on the next region update.
                    return false;
                }

                // Step 3: the only mutation. Decided and applied inside one lock, from the set just validated.
                foreach (KeyValuePair<uint, WorldPendingBinding> pair in accepted)
                {
                    entries[pair.Key] = pair.Value;
                }

                return true;
            }
        }

        /// <summary>
        /// True when two records describe the same announcement: same instance id (the key), same item, same
        /// region, same identity source, same world and same handshake generation. Anything else is a conflict.
        /// </summary>
        private static bool SameBinding(WorldPendingBinding a, WorldPendingBinding b)
        {
            if (a == null || b == null)
            {
                return false;
            }

            if (a.InstanceId != b.InstanceId || a.ItemId != b.ItemId
                || a.RegionX != b.RegionX || a.RegionY != b.RegionY
                || a.SessionGeneration != b.SessionGeneration)
            {
                return false;
            }

            if (!ReferenceEquals(a.WorldKey, b.WorldKey))
            {
                return false;
            }

            return SameIdentity(a.Identity, b.Identity);
        }

        /// <summary>
        /// Compares the four fields that identify a source. Deliberately not reference equality: the same record
        /// survives serialization as a fresh object, and the comparison has to mean "same asset from the same
        /// place", not "same instance of the class".
        /// </summary>
        private static bool SameIdentity(ItemIdentity a, ItemIdentity b)
        {
            if (a == null || b == null)
            {
                return a == b;
            }

            if (a.Stamped != b.Stamped || a.Key.Type != b.Key.Type || a.Key.Id != b.Key.Id)
            {
                return false;
            }

            return string.Equals(a.SourceKey, b.SourceKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.RelativePath, b.RelativePath, StringComparison.Ordinal);
        }

        /// <summary>
        /// Drops records that can no longer mean anything: the world grid they were announced in is not the live
        /// one, or the handshake generation moved on. Called from <see cref="Publish"/> only - the spawn path does
        /// its own check when it consumes, because there the record has to be judged and used in one lock.
        /// </summary>
        private static void PruneStaleLocked(object worldKey, int sessionGeneration)
        {
            if (entries.Count == 0)
            {
                return;
            }

            List<uint> stale = null;
            foreach (KeyValuePair<uint, WorldPendingBinding> pair in entries)
            {
                WorldPendingBinding record = pair.Value;
                bool worldChanged = record == null || !ReferenceEquals(record.WorldKey, worldKey);
                bool generationMoved = record != null && record.SessionGeneration != sessionGeneration;
                if (!worldChanged && !generationMoved)
                {
                    continue;
                }

                if (stale == null)
                {
                    stale = new List<uint>();
                }

                stale.Add(pair.Key);
            }

            if (stale == null)
            {
                return;
            }

            for (int i = 0; i < stale.Count; i++)
            {
                entries.Remove(stale[i]);
            }
        }

        /// <summary>
        /// Matches one construction against the table and consumes a complete match exactly once.
        /// Four outcomes in one lock: no record / stale record removed / region-or-id mismatch kept /
        /// full match removed and the identity returned (section 7.2).
        /// </summary>
        internal static bool TryConsume(byte x, byte y, ushort id, uint instanceId,
            bool gateAllowed, int sessionGeneration, object worldKey, out ItemIdentity identity)
        {
            identity = null;

            lock (Sync)
            {
                WorldPendingBinding record;
                if (!entries.TryGetValue(instanceId, out record) || record == null)
                {
                    // Nothing was announced for this instance id: vanilla behaviour, untouched.
                    return false;
                }

                // Two facts retire a record on sight: the world it was announced in is gone, or the handshake
                // that numbered it is no longer the live one. Both are facts about the RECORD, not about the
                // caller's snapshot generation, which is why they are checked before the match.
                bool worldChanged = !ReferenceEquals(record.WorldKey, worldKey);
                bool gateClosed = !gateAllowed || record.SessionGeneration != sessionGeneration;
                if (worldChanged || gateClosed)
                {
                    entries.Remove(instanceId);
                    return false;
                }

                // A mismatch in region or item id is NOT evidence the record is dead - vanilla reuses instance
                // ids across worlds and regions, and a construction that arrives with a different region may
                // simply not be the one this record describes. Keep it; the real one may still arrive.
                if (record.ItemId != id || record.RegionX != x || record.RegionY != y)
                {
                    return false;
                }

                // Complete match: the only path that returns an identity, and it consumes the record exactly once.
                entries.Remove(instanceId);
                identity = record.Identity;
                return true;
            }
        }

        /// <summary>Vanilla cancelled every pending instantiation of one region (<c>ItemManager.cs:1094-1103</c>).</summary>
        internal static void ClearForRegion(byte x, byte y)
        {
            lock (Sync)
            {
                if (entries.Count == 0)
                {
                    return;
                }

                List<uint> doomed = null;
                foreach (KeyValuePair<uint, WorldPendingBinding> pair in entries)
                {
                    WorldPendingBinding record = pair.Value;
                    if (record == null || record.RegionX != x || record.RegionY != y)
                    {
                        continue;
                    }

                    if (doomed == null)
                    {
                        doomed = new List<uint>();
                    }

                    doomed.Add(pair.Key);
                }

                if (doomed == null)
                {
                    return;
                }

                for (int i = 0; i < doomed.Count; i++)
                {
                    entries.Remove(doomed[i]);
                }
            }
        }

        /// <summary>Vanilla cancelled one pending instantiation by instance id (<c>ItemManager.cs:1105-1115</c>).</summary>
        internal static void ClearByInstanceId(uint instanceId)
        {
            lock (Sync)
            {
                // One record, not all of them: instance ids are unique inside the live table (the key enforces
                // it), so there is nothing to iterate over.
                entries.Remove(instanceId);
            }
        }

        /// <summary>
        /// Whole-table invalidation, called from both lifecycle hooks (disconnect and <c>ClearNetworkStuff</c>).
        /// Table only: the three observable counters are process-level and are not touched here (section 7.5).
        /// </summary>
        internal static void ClearAll()
        {
            lock (Sync)
            {
                entries.Clear();
            }
        }

        /// <summary>Live occupancy of the table. Not comparable with <c>TotalCarried</c> (section 5.0).</summary>
        internal static int Count
        {
            get
            {
                lock (Sync)
                {
                    return entries.Count;
                }
            }
        }

        /// <summary>Test-only: clears the table and nothing else, so counters survive across cases (section 7.5).</summary>
        internal static void ResetForTesting()
        {
            ClearAll();
        }
    }

    /// <summary>
    /// C-phase wire and spawn logic for world items (sections 3.5-3.7 and 7.1-7.3).
    ///
    /// Two halves that must not be confused:
    ///   * <see cref="WriteTail"/> / <see cref="ReadTail"/> run on the wire, where the page is the unit of truth;
    ///   * <see cref="TryEnterSpawn"/> plus the two call-site wrappers run on the constructing side, where the unit
    ///     of truth is one <c>spawnItem</c> call and its two asset/constructor instructions.
    ///
    /// The counters below are process-level observations (three world counters and three local ItemData counters).
    /// They are only cleared by <see cref="ResetForTesting"/>
    /// because a test that wants to prove "clearing the table does not clear the counters" needs a non-zero baseline
    /// that survives <see cref="WorldPendingTable.ClearAll"/>.
    /// </summary>
    internal static class WireIdentityWorldOutbound
    {
        private static long totalWorldTailAbsentFrames;
        private static long totalWorldTailRejectedFrames;
        private static long totalWorldSpawnFramesMissingIdentity;
        private static long totalLocalItemDataSendCarried;
        private static long totalLocalItemDataSpawns;
        private static long totalLocalItemDataLookupFailures;

        /// <summary>Confirmed bodies that carried no tail at all - the ordinary "peer is not running C" case.</summary>
        internal static long TotalWorldTailAbsentFrames
        {
            get { return Interlocked.Read(ref totalWorldTailAbsentFrames); }
        }

        /// <summary>Pages whose tail could not be trusted, rejected as a whole (never partially applied).</summary>
        internal static long TotalWorldTailRejectedFrames
        {
            get { return Interlocked.Read(ref totalWorldTailRejectedFrames); }
        }

        /// <summary>Constructions that ran to the wrappers but produced no C identity, at most once per call.</summary>
        internal static long TotalWorldSpawnFramesMissingIdentity
        {
            get { return Interlocked.Read(ref totalWorldSpawnFramesMissingIdentity); }
        }

        /// <summary>A: single SendItem tails committed from a live server ItemData identity; counts carried Write calls (connections x messages), not distinct items.</summary>
        internal static long TotalLocalItemDataSendCarried
        {
            get { return Interlocked.Read(ref totalLocalItemDataSendCarried); }
        }

        /// <summary>B: spawnItem holders built from a live server ItemData identity; one per successful local spawn.</summary>
        internal static long TotalLocalItemDataSpawns
        {
            get { return Interlocked.Read(ref totalLocalItemDataSpawns); }
        }

        /// <summary>Diagnostic: every local ItemData lookup that returned false (no unique match, unstamped, key mismatch, exception, or simply no ItemData in this process). Not an error gate.</summary>
        internal static long TotalLocalItemDataLookupFailures
        {
            get { return Interlocked.Read(ref totalLocalItemDataLookupFailures); }
        }

        internal static void RecordLocalItemDataSendCarried()
        {
            Interlocked.Increment(ref totalLocalItemDataSendCarried);
        }

        internal static void RecordLocalItemDataSpawn()
        {
            Interlocked.Increment(ref totalLocalItemDataSpawns);
        }

        internal static void RecordLocalItemDataLookupFailure()
        {
            Interlocked.Increment(ref totalLocalItemDataLookupFailures);
        }

        /// <summary>Test-only: clears the six counters (three world counters + three local ItemData counters). The pending table is reset separately (section 7.5).</summary>
        internal static void ResetForTesting()
        {
            Interlocked.Exchange(ref totalWorldTailAbsentFrames, 0);
            Interlocked.Exchange(ref totalWorldTailRejectedFrames, 0);
            Interlocked.Exchange(ref totalWorldSpawnFramesMissingIdentity, 0);
            Interlocked.Exchange(ref totalLocalItemDataSendCarried, 0);
            Interlocked.Exchange(ref totalLocalItemDataSpawns, 0);
            Interlocked.Exchange(ref totalLocalItemDataLookupFailures, 0);
        }

        /// <summary>
        /// The one shared accessor through which C-phase production code (and the local ItemData helper) reads the current world grid (C-ADDENDUM-01).
        ///
        /// <c>ItemManager.regions</c> is a static property of a game type, and touching it runs that type's static
        /// constructor. It already ran in the real game, where the grid was filled by <c>onLevelLoaded</c>
        /// (<c>ItemManager.cs:924</c>); in the offline harness the constructor cannot complete at all, so the
        /// read is routed through this delegate. The default implementation is the plain property read and is the
        /// ONLY implementation production ever runs: nothing outside test code calls the setter, so the observable
        /// behaviour is the same reference the design specifies.
        ///
        /// Two properties are load-bearing:
        ///   1. The delegate is created, never invoked, by the field initialiser, so merely loading this class
        ///      does not read the property.
        ///   2. The getter never caches: every call re-reads through the delegate, so a level change that
        ///      reallocates the grid is always seen as a different reference (that reference IS the world stamp).
        /// </summary>
        private static Func<ItemRegion[,]> worldRegionsAccessor = DefaultWorldRegions;

        /// <summary>
        /// The unmodified world grid. Deliberately a single statement: no caching, no snapshot, no generation
        /// bookkeeping - world generation is carried by the identity of the array itself (C-ADDENDUM-01 §3.2).
        /// </summary>
        private static ItemRegion[,] DefaultWorldRegions()
        {
            return ItemManager.regions;
        }

        /// <summary>The single production read point for the world grid; see <see cref="worldRegionsAccessor"/>.</summary>
        internal static ItemRegion[,] CurrentWorldRegions
        {
            get
            {
                Func<ItemRegion[,]> accessor = worldRegionsAccessor;
                if (accessor == null)
                {
                    return null;
                }

                return accessor();
            }
        }

        /// <summary>
        /// Test-only injection: swap where the world grid comes from. Passing null restores the default.
        /// Only replaces the delegate - it does not clear the pending table or touch any counter, so a test can
        /// change worlds without disturbing what it is measuring (C-ADDENDUM-01 §5.1).
        /// </summary>
        internal static void SetWorldRegionsForTesting(Func<ItemRegion[,]> accessor)
        {
            worldRegionsAccessor = accessor == null ? (Func<ItemRegion[,]>)DefaultWorldRegions : accessor;
        }

        /// <summary>
        /// The ONE place the call-site A wrapper reaches the vanilla type/id lookup (C-ADDENDUM-02).
        ///
        /// <c>Assets</c> carries the same offline blocker as <c>ItemManager</c>: its static constructor runs
        /// <c>NetReflection</c>, which cannot complete outside the game, so the offline harness can never
        /// execute <c>Assets.find</c> directly. The delegate is bound to the same method group as the replaced
        /// instruction and is the ONLY implementation production ever runs - nothing outside test code calls the
        /// setter - so the observable behaviour is the vanilla lookup, called exactly once per fallback branch.
        ///
        /// The initialiser creates the delegate (an <c>ldftn</c>) and never invokes it, so loading this class does
        /// not run <c>Assets</c>'s static constructor. Same shape as
        /// <c>Carriers.LiveItemIdentitySource.FindByTypeAndId</c> and <c>Diagnostics.LiveProbe.FindByTypeAndId</c>.
        /// </summary>
        private static Func<EAssetType, ushort, Asset> vanillaAssetLookup = Assets.find;

        /// <summary>
        /// Test-only injection: swap where the vanilla type/id lookup comes from. Passing null restores the
        /// default. Only replaces the delegate - it does not clear the pending table or touch any counter
        /// (C-ADDENDUM-02 §3).
        /// </summary>
        internal static void SetVanillaAssetLookupForTesting(Func<EAssetType, ushort, Asset> lookup)
        {
            vanillaAssetLookup = lookup == null ? (Func<EAssetType, ushort, Asset>)Assets.find : lookup;
        }

        /// <summary>Instance fields of the nested private <c>SendItemsWriteParameters</c> struct.</summary>
        private const BindingFlags PageParameterFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>
        /// Write side: appends one tail describing this page's conflicted items, or nothing at all.
        /// Failure accounting goes through the shared <c>WireIdentitySession.RecordWrite</c> buckets, and the
        /// message stays byte-identical to vanilla whenever nothing can be carried (sections 3.6-3.7, 5.1).
        ///
        /// Accounting is recorded in exactly ONE place, after the core has returned: a page with no conflict id on
        /// it is a normal page, not a refusal, so that path reports "do not account" instead of a bucket
        /// (section 5.1 row 7). Any exception the core did not anticipate is still reported once, never twice.
        /// </summary>
        internal static void WriteTail(NetPakWriter writer, object[] args)
        {
            WireWriteOutcome outcome;
            bool account;
            try
            {
                account = WriteTailCore(writer, args, out outcome);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("world tail write threw - " + exception.Message);
                outcome = WireWriteOutcome.SkippedInternalFailure;
                account = true;
            }

            if (account)
            {
                WireIdentitySession.RecordWrite(outcome);
            }
        }

        /// <summary>
        /// The write-side decision, in the order of section 5.1. Returns false only for the "normal page, nothing to
        /// carry" case, which must not touch any counter.
        /// </summary>
        private static bool WriteTailCore(NetPakWriter writer, object[] args, out WireWriteOutcome outcome)
        {
            outcome = WireWriteOutcome.SkippedNoSnapshot;

            // Row 1: no parameters object at all.
            if (args == null || args.Length < 2 || args[1] == null)
            {
                return true;
            }

            // Row 2: the nested private struct's four fields.
            byte x;
            byte y;
            int index;
            int count;
            if (!TryReadPageBounds(args[1], out x, out y, out index, out count))
            {
                return true;
            }

            // Rows 3-4: the world grid, read ONCE at this point (C-ADDENDUM-01 §5.3). Everything below works from
            // this one local, so a level change mid-message cannot make the bounds check and the indexing disagree.
            ItemRegion[,] regions = CurrentWorldRegions;
            if (regions == null || x >= regions.GetLength(0) || y >= regions.GetLength(1))
            {
                return true;
            }

            ItemRegion region = regions[x, y];
            if (region == null)
            {
                return true;
            }

            List<ItemData> items = region.items;
            if (items == null)
            {
                return true;
            }

            // Row 5: the page bounds vanilla itself used.
            if (index < 0 || count > items.Count || index > count)
            {
                return true;
            }

            // Row 6: the three-way gate. Vanilla already wrote the page, so a closed gate only means "no tail".
            HandshakeSessionTable table = WireIdentitySession.TableForCarrying(out outcome);
            if (table == null)
            {
                return true;
            }

            List<WireIdentityBinding> bindings = CollectPageBindings(table, items, index, count);

            // Row 7: nothing on this page needs a tail. Normal page - no bucket is moved.
            if (bindings == null || bindings.Count == 0)
            {
                return false;
            }

            // Row 8: a writer we cannot reason about. Checked before any byte is built, not after.
            if (!IsWriterUsable(writer))
            {
                outcome = WireWriteOutcome.SkippedNoSnapshot;
                return true;
            }

            // Row 9: encode. TailLengthFor returns 0 for counts the wire format cannot address, which lands here
            // rather than being silently dropped.
            int encodedLength = WireIdentityTail.TailLengthFor(bindings.Count);
            if (encodedLength <= 0)
            {
                UnboundIDPlugin.SafeLogWarning("world tail encode refused - unaddressable binding count="
                    + bindings.Count);
                outcome = WireWriteOutcome.SkippedInternalFailure;
                return true;
            }

            byte[] tail = new byte[encodedLength];
            int written = WireIdentityTail.TryWrite(tail, 0, bindings);
            if (written != encodedLength)
            {
                UnboundIDPlugin.SafeLogWarning("world tail encode mismatch - expected=" + encodedLength
                    + " written=" + written);
                outcome = WireWriteOutcome.SkippedInternalFailure;
                return true;
            }

            // Row 10: exact capacity pre-check. scratchBytes rounds UP on purpose: a bit-aligned page still needs
            // its pending scratch byte. Subtraction, never addition, so it cannot overflow into "plenty of room".
            int scratchBytes = (writer.scratchBitCount + 7) / 8;
            int remaining = writer.buffer.Length - writer.writeByteIndex;
            if (scratchBytes + encodedLength > remaining)
            {
                UnboundIDPlugin.SafeLogWarning("world tail append refused - remaining=" + remaining
                    + " scratchBytes=" + scratchBytes + " encodedLength=" + encodedLength
                    + " writeByteIndex=" + writer.writeByteIndex);
                outcome = WireWriteOutcome.SkippedNoCapacity;
                return true;
            }

            // Rows 11-12: from here the buffer may already be part-written, so a failure can never promise
            // "bytes unchanged" - it is reported as an internal failure and nothing else.
            if (!writer.WriteBytes(tail, encodedLength))
            {
                UnboundIDPlugin.SafeLogWarning("world tail write failed - length=" + encodedLength);
                outcome = WireWriteOutcome.SkippedInternalFailure;
                return true;
            }

            // Row 13: one page, one Carried - regardless of how many bindings it carried.
            outcome = WireWriteOutcome.Carried;
            return true;
        }

        /// <summary>
        /// Collects this page's bindings in vanilla write order. <c>entryIndex</c> is the 1-based position WITHIN
        /// THIS PAGE - not a global index - because the reader addresses the page it is replaying (section 3.2).
        /// </summary>
        private static List<WireIdentityBinding> CollectPageBindings(HandshakeSessionTable table,
            List<ItemData> items, int index, int count)
        {
            Dictionary<ushort, HandshakeKeyEntry> keyMap = WireIdentitySession.BuildKeyMap(table);
            if (keyMap == null)
            {
                return null;
            }

            List<WireIdentityBinding> bindings = null;

            // Same loop bounds as the vanilla writer: [index, count) of the region's item list.
            for (int i = index; i < count; i++)
            {
                ItemData data = items[i];
                if (data == null)
                {
                    continue;
                }

                Item item = data.item;
                if (item == null)
                {
                    continue;
                }

                ItemIdentity identity;
                if (!ItemIdentityTable.TryGet(item, out identity) || identity == null || !identity.Stamped)
                {
                    continue;
                }

                HandshakeKeyEntry keyEntry;
                if (!keyMap.TryGetValue(item.id, out keyEntry) || keyEntry == null)
                {
                    continue;
                }

                int ordinal = WireIdentitySession.FindCandidateOrdinal(keyEntry, identity);
                if (ordinal < 0)
                {
                    continue;
                }

                int entryIndex = (i - index) + 1;
                if (entryIndex <= 0 || entryIndex > ushort.MaxValue)
                {
                    continue;
                }

                if (bindings == null)
                {
                    bindings = new List<WireIdentityBinding>();
                }

                bindings.Add(new WireIdentityBinding((ushort)entryIndex, (ushort)ordinal));
            }

            return bindings;
        }

        /// <summary>
        /// Reads the four page fields off the nested private parameters struct. Any missing field or a field whose
        /// type moved means the message layout is not the one this phase was built against: refuse, never guess.
        /// </summary>
        private static bool TryReadPageBounds(object parameters, out byte x, out byte y, out int index, out int count)
        {
            x = 0;
            y = 0;
            index = 0;
            count = 0;

            Type type = parameters.GetType();
            FieldInfo xField = type.GetField("x", PageParameterFields);
            FieldInfo yField = type.GetField("y", PageParameterFields);
            FieldInfo indexField = type.GetField("index", PageParameterFields);
            FieldInfo countField = type.GetField("count", PageParameterFields);
            if (xField == null || yField == null || indexField == null || countField == null)
            {
                return false;
            }

            if (xField.FieldType != typeof(byte) || yField.FieldType != typeof(byte)
                || indexField.FieldType != typeof(int) || countField.FieldType != typeof(int))
            {
                return false;
            }

            try
            {
                x = (byte)xField.GetValue(parameters);
                y = (byte)yField.GetValue(parameters);
                index = (int)indexField.GetValue(parameters);
                count = (int)countField.GetValue(parameters);
            }
            catch (Exception)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Whether the writer can be reasoned about at all. Mirrors the bulk channels' check so both write paths
        /// refuse on exactly the same shapes; a writer with errors must not have anything appended to it.
        /// </summary>
        private static bool IsWriterUsable(NetPakWriter writer)
        {
            if (writer == null)
            {
                return false;
            }

            if (writer.buffer == null || writer.buffer.Length == 0)
            {
                return false;
            }

            if (writer.errors != NetPakWriter.EErrorFlags.None)
            {
                return false;
            }

            if (writer.writeByteIndex < 0 || writer.writeByteIndex > writer.buffer.Length)
            {
                return false;
            }

            if (writer.scratchBitCount < 0 || writer.scratchBitCount > 31)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Read side: proves the body first, then interprets the tail and publishes it as one all-or-nothing page
        /// (sections 3.3, 4).
        ///
        /// The order below is the twelve-row table of section 4 verbatim. Rows 0-4 are "we cannot read this
        /// message" and account NOTHING: a body we failed to replay is not a malformed tail, and counting it as
        /// one would let every ordinary item message pollute the tail-rejection counter. Row 4 in particular owns
        /// the three early returns of vanilla - an empty page that vanilla rejected at 16 or 24 bits lands here,
        /// while the normal empty page that vanilla accepted and left at 40 bits lands in row 5 and counts Absent.
        /// </summary>
        internal static void ReadTail(NetPakReader reader, WorldTailScope scope)
        {
            try
            {
                ReadTailCore(reader, scope);
            }
            catch (Exception exception)
            {
                // Parsing is read-only, so a failure here cannot have published anything half-way (the publish
                // is the last statement). Report it as a rejected page rather than letting the exception escape
                // into vanilla's ReceiveItems.
                UnboundIDPlugin.SafeLogWarning("world tail read threw - " + exception.Message);
                Interlocked.Increment(ref totalWorldTailRejectedFrames);
            }
        }

        private static void ReadTailCore(NetPakReader reader, WorldTailScope scope)
        {
            // Row 0: no reader, or the prefix never located the body start.
            if (reader == null || !scope.HasBodyStart)
            {
                return;
            }

            byte[] buffer;
            int length;
            bool probeUnavailable;
            if (!NetPakSegment.TryGetSegment(reader, out buffer, out length, out probeUnavailable))
            {
                // Rows 1 and 2: the segment probe failed. Both are "we cannot measure", so neither counter moves;
                // the flag only distinguishes a missing reflection hook from an impossible segment in the probe's
                // own diagnostics, not here.
                return;
            }

            // Row 3: the one look at the live reader. Two public fields read once - no reader method is called,
            // so the vanilla cursor is exactly as this method found it.
            int readByteIndex = reader.readByteIndex;
            int scratchBitCount = reader.scratchBitCount;
            if (length <= 0 || length > buffer.Length
                || readByteIndex < 0 || readByteIndex > length
                || scratchBitCount < 0 || scratchBitCount > 31)
            {
                return;
            }

            long bodyEndBit = ((long)readByteIndex * 8) - scratchBitCount;
            if (bodyEndBit < scope.BodyStartBit)
            {
                return;
            }

            // Row 4: replay the body and demand it ends exactly where vanilla stopped. Three conditions, all
            // required: the walk itself succeeded (no bit overrun, no non-zero padding, a self-consistent
            // header, a slot per announced item), the endpoints match, and the reader recorded no error.
            long walkedEndBit;
            WorldBodyHeader header;
            WorldItemSlot[] slots;
            if (!TryWalkWorldBody(buffer, length, scope.BodyStartBit, out walkedEndBit, out header, out slots)
                || slots == null
                || slots.Length != header.ItemCount
                || walkedEndBit != bodyEndBit
                || reader.errors != NetPakReader.EErrorFlags.None)
            {
                return;
            }

            // The tail is appended with WriteBytes, which aligns first, so the join is byte aligned.
            int padBeforeTail = (int)((8 - (bodyEndBit & 7)) & 7);
            long tailStartBit = bodyEndBit + padBeforeTail;
            if (tailStartBit > (long)length * 8)
            {
                return;
            }

            // Row 5: the confirmed body ends at the segment end, so the peer appended nothing at all. This is the
            // ordinary case (no conflicts, or no C plugin on the other end) and is a different fact from a tail
            // that was present but unusable.
            int tailStartByte = (int)(tailStartBit >> 3);
            int remaining = length - tailStartByte;
            if (remaining == 0)
            {
                Interlocked.Increment(ref totalWorldTailAbsentFrames);
                return;
            }

            // Row 6: the joint bits themselves must be zero, then the shape of the remainder must be one the
            // wire format can produce at all.
            if (padBeforeTail > 0 && !PaddingIsZero(buffer, bodyEndBit, padBeforeTail))
            {
                Interlocked.Increment(ref totalWorldTailRejectedFrames);
                return;
            }

            if (remaining < WireIdentityTail.OverheadBytes + WireIdentityTail.EntryBytes
                || (remaining - WireIdentityTail.OverheadBytes) % WireIdentityTail.EntryBytes != 0)
            {
                Interlocked.Increment(ref totalWorldTailRejectedFrames);
                return;
            }

            int tailCount = (remaining - WireIdentityTail.OverheadBytes) / WireIdentityTail.EntryBytes;
            if (tailCount < 1 || tailCount > WireIdentityTail.MaxBindings)
            {
                Interlocked.Increment(ref totalWorldTailRejectedFrames);
                return;
            }

            // Row 7: exactly one candidate start, one segment end and one implied count. TryReadExact refuses
            // anything not precisely self-consistent, so a self-written UBW1 block sitting inside an item's
            // state cannot become an identity (that is what the segment-end scan used to allow).
            List<WireIdentityBinding> bindings;
            if (!WireIdentityTail.TryReadExact(buffer, tailStartByte, length, tailCount, out bindings)
                || bindings == null || bindings.Count != tailCount)
            {
                Interlocked.Increment(ref totalWorldTailRejectedFrames);
                return;
            }

            // Row 8: a repeated or out-of-body entry index means the two ends disagree about the slot sequence.
            // Guessing which copy to trust is the wrong-identity outcome this mechanism exists to refuse.
            Dictionary<ushort, ushort> ordinals = new Dictionary<ushort, ushort>(bindings.Count);
            for (int i = 0; i < bindings.Count; i++)
            {
                WireIdentityBinding binding = bindings[i];
                if (binding.EntryIndex < 1 || binding.EntryIndex > header.ItemCount
                    || ordinals.ContainsKey(binding.EntryIndex))
                {
                    Interlocked.Increment(ref totalWorldTailRejectedFrames);
                    return;
                }

                ordinals.Add(binding.EntryIndex, binding.CandidateOrdinal);
            }

            // Row 9: ONE gate snapshot. The table that explains the candidate ordinals and the generation that
            // gets stamped into every binding come from this same call - never from two different moments.
            WireReadOutcome gate;
            HandshakeSession.HandshakeSessionSnapshot session;
            HandshakeSessionTable table = WireIdentitySession.TableForReading(out gate, out session);
            if (table == null)
            {
                WireIdentitySession.RecordRead(gate);
                return;
            }

            // Row 10: resolve every entry, skipping only the ones that do not resolve. The wire only ever carries
            // conflict ids, so a resolved record belongs to a conflict group by construction - the same reason the
            // B-phase bulk read passes true here instead of guessing.
            List<WorldPendingBinding> page = new List<WorldPendingBinding>(bindings.Count);
            for (int i = 0; i < bindings.Count; i++)
            {
                WireIdentityBinding binding = bindings[i];
                WorldItemSlot slot = slots[binding.EntryIndex - 1];

                WireReadOutcome resolveOutcome;
                IdentityRecord record = WireIdentitySession.ResolveBinding(table, slot.ItemId,
                    binding.CandidateOrdinal, out resolveOutcome);
                if (record == null)
                {
                    WireIdentitySession.RecordRead(resolveOutcome);
                    continue;
                }

                ItemIdentity identity = ItemIdentity.FromRecord(record, true, "world-tail",
                    "identity carried on the world items page");
                if (identity == null || !identity.Stamped)
                {
                    WireIdentitySession.RecordReadResolvedButUnstamped();
                    continue;
                }

                // The world reference is filled in by the publish, at the moment it decides: taking it here would
                // mean the page could be stamped against a grid that is no longer live by the time it is written.
                page.Add(new WorldPendingBinding(slot.InstanceId, slot.ItemId, header.RegionX, header.RegionY,
                    identity, null, session.Generation));
            }

            if (page.Count == 0)
            {
                return;
            }

            // Rows 11 and 12 are one call: the table decides and mutates inside a single lock, from the same
            // validated set, so there is no window between "this page can be written" and "this page is written".
            if (!WorldPendingTable.Publish(page))
            {
                Interlocked.Increment(ref totalWorldTailRejectedFrames);
            }
        }

        /// <summary>
        /// Spawn side pre-check: resolves and consumes one binding, then confirms the record, the live asset and
        /// the stamped identity from ONE runtime snapshot (section 7.3, steps 0-6). Never pushes a frame.
        /// </summary>
        internal static bool TryEnterSpawn(byte x, byte y, ushort id, uint instanceID, out WorldSpawnScope scope)
        {
            scope = WorldSpawnScope.Empty();

            // Step 0: the call sites are the whole authorisation. If the transpiler did not replace BOTH of
            // them, this construction is not ours to take - and the pending record must NOT be consumed,
            // because a record spent here would be gone for the frame that could still take it properly.
            if (!WorldSpawnItemPatch.CallSitesReplaced)
            {
                Interlocked.Increment(ref totalWorldSpawnFramesMissingIdentity);
                return false;
            }

            // Step 1: one read gate snapshot. "The table is readable" is the only gate question; when it is
            // not, the attempt still goes through the table so that stale records are retired rather than kept
            // forever, which is why a sentinel generation is passed instead of short-circuiting here.
            WireReadOutcome gateOutcome;
            HandshakeSession.HandshakeSessionSnapshot session;
            HandshakeSessionTable table = WireIdentitySession.TableForReading(out gateOutcome, out session);
            bool gateAllowed = table != null;
            int sessionGeneration = gateAllowed ? session.Generation : -1;

            // Step 2: the world reference is taken once, here, and handed to the table with the gate facts.
            ItemIdentity identity;
            if (!WorldPendingTable.TryConsume(x, y, id, instanceID, gateAllowed, sessionGeneration,
                    CurrentWorldRegions, out identity))
            {
                Interlocked.Increment(ref totalWorldSpawnFramesMissingIdentity);
                return false;
            }

            // Step 3 onwards: the record is already consumed. Every remaining failure is "consumed but could
            // not be used", which is why none of these paths puts it back - vanilla has already spawned this
            // item and the queue entry is dropped in this same frame.
            if (!RuntimeIndexRegistry.TryGetSnapshot(out IdentityIndex index, out LiveAssetSnapshot live,
                    out int runtimeGeneration))
            {
                Interlocked.Increment(ref totalWorldSpawnFramesMissingIdentity);
                return false;
            }

            if (sessionGeneration != runtimeGeneration)
            {
                Interlocked.Increment(ref totalWorldSpawnFramesMissingIdentity);
                return false;
            }

            IdentityRecord record;
            if (!TryFindUniqueRecord(identity, index, out record))
            {
                Interlocked.Increment(ref totalWorldSpawnFramesMissingIdentity);
                return false;
            }

            // The model path only ever builds from an ItemAsset (vanilla casts the lookup result), so anything
            // else means the model and the stamp would have to disagree - refuse both instead of one.
            Asset resolved;
            if (!live.TryGetAsset(record, out resolved) || !(resolved is ItemAsset))
            {
                Interlocked.Increment(ref totalWorldSpawnFramesMissingIdentity);
                return false;
            }

            scope = new WorldSpawnScope();
            scope.HasFrame = true;
            scope.Record = record;
            scope.TargetAsset = resolved;
            scope.TargetAssetId = id;
            scope.SessionGeneration = sessionGeneration;
            scope.Identity = identity;
            scope.InConflictGroup = identity.InConflictGroup;
            scope.AssetAccepted = false;
            return true;
        }

        /// <summary>Drops the scope of one construction; the frame itself is closed by whichever wrapper opened it.</summary>
        internal static void ExitSpawn(WorldSpawnScope scope)
        {
            // Nothing to release: the scope is a value and its frames are closed by the wrappers that opened
            // them. The finalizer still calls this so that "one scope per construction" has a single exit
            // point, and so that a future resource added here cannot be forgotten on one path only.
        }

        /// <summary>
        /// Call-site A: drop-in replacement for <c>Assets.find(EAssetType, ushort)</c> inside <c>spawnItem</c>
        /// (<c>ItemManager.cs:477</c>). Same stack signature as the replaced instruction - no extra parameters.
        ///
        /// The exact answer is produced HERE and nowhere else. A global type/id hook cannot carry it: the holder
        /// scope outlives this call, so a same-id query from <c>ItemTool</c>, from the drop-added callback or from
        /// a test would find the scope on the stack and be handed the C asset without being the authorisation
        /// point. Being a call-site replacement is exactly what makes that impossible.
        /// </summary>
        internal static Asset InvokeAssetLookup(EAssetType type, ushort id)
        {
            WorldSpawnCallSiteHolder holder = WorldSpawnItemPatch.PeekHolder();
            WorldSpawnScope scope = holder == null ? WorldSpawnScope.Empty() : holder.Scope;
            if (!scope.HasFrame)
            {
                // No valid scope: behave exactly like the replaced instruction. Nothing is accounted here -
                // the missing identity belongs to P1's own pre-check, not to this lookup (design :1164).
                return vanillaAssetLookup(type, id);
            }

            if (type != EAssetType.ITEM || id != scope.TargetAssetId)
            {
                // A valid scope, but this is not the lookup P1 confirmed. No frame was opened yet, so there is
                // nothing to close; take the vanilla path exactly once. AssetAccepted stays false even if
                // vanilla happens to return the same instance, so B will not stamp a C identity onto an item
                // whose model vanilla chose.
                // A confirmed scope on the exact branch that could not hand our asset to the model path counts
                // once, exactly like the frame-open failure below, so one spawnItem accounts at most one missing
                // identity (design :1164, :1229; C-ADDENDUM-02 §4).
                Interlocked.Increment(ref totalWorldSpawnFramesMissingIdentity);
                return vanillaAssetLookup(type, id);
            }

            bool openedFrame = false;
            try
            {
                openedFrame = AssetsFindContextScope.BeginExactGenerationFrame(
                    scope.Identity, scope.TargetAsset, "world-spawn-asset");

                if (!openedFrame)
                {
                    // Our own frame failed to open: a recoverable failure of OUR pre-check, so fall back to
                    // the vanilla lookup once. The count is per construction, capped at one by AssetAccepted
                    // staying false for the rest of this call.
                    Interlocked.Increment(ref totalWorldSpawnFramesMissingIdentity);
                    return vanillaAssetLookup(type, id);
                }

                // Only now, with the exact asset about to be handed to the model path, is the gate open.
                holder.Scope.AssetAccepted = true;
                return scope.TargetAsset;
            }
            finally
            {
                EndCallSiteFrameCore(openedFrame);
            }
        }

        /// <summary>
        /// Call-site B: drop-in replacement for <c>new Item(ushort, byte, byte, byte[])</c> inside <c>spawnItem</c>
        /// (<c>ItemManager.cs:489</c>). Same stack signature as the replaced instruction - no extra parameters.
        ///
        /// <c>AssetAccepted</c> is the only enable switch. When A did not hand our asset to the model path, the
        /// model was built from vanilla's choice, and stamping our source onto that item would be exactly the
        /// "our asset, somebody else's source" mismatch this phase exists to prevent.
        /// </summary>
        internal static Item InvokeItemCtor(ushort id, byte amount, byte quality, byte[] state)
        {
            WorldSpawnCallSiteHolder holder = WorldSpawnItemPatch.PeekHolder();
            WorldSpawnScope scope = holder == null ? WorldSpawnScope.Empty() : holder.Scope;
            if (!scope.HasFrame || !scope.AssetAccepted)
            {
                return new Item(id, amount, quality, state);
            }

            bool openedFrame = false;
            try
            {
                openedFrame = AssetsFindContextScope.BeginExactGenerationFrame(
                    scope.Identity, scope.TargetAsset, "world-spawn-ctor");

                if (!openedFrame)
                {
                    Interlocked.Increment(ref totalWorldSpawnFramesMissingIdentity);
                    return new Item(id, amount, quality, state);
                }

                return new Item(id, amount, quality, state);
            }
            finally
            {
                // The stamp itself happens in the vanilla constructor's own finalizer, which reads this frame's
                // exact identity instead of re-resolving the id. Popping here is safe: that finalizer runs when
                // the constructor returns, which is before this wrapper's finally.
                EndCallSiteFrameCore(openedFrame);
            }
        }

        /// <summary>
        /// Closes the frame a call-site wrapper actually opened. Not part of the transpiler's replacement surface,
        /// which is why it may keep a parameter: only the wrappers' own <c>finally</c> blocks call it.
        /// </summary>
        internal static void EndCallSiteFrame(WorldSpawnCallSiteHolder holder)
        {
            // Kept as the public spelling of the contract (section 7.1). The wrappers use the identical core
            // because only they know whether THEY opened a frame, and closing somebody else's would corrupt
            // the enclosing scope.
            EndCallSiteFrameCore(false);
        }

        private static void EndCallSiteFrameCore(bool openedFrame)
        {
            if (!openedFrame)
            {
                return;
            }

            AssetsFindContextScope.EndGenerationFrame(true);
        }

        /// <summary>
        /// Resolves the ONE index record an already-stamped identity names, or refuses when the answer is not
        /// unique (section 7.3, rules 1-4). Deliberately not "TryFindExactCandidate": that one starts from a
        /// candidate list produced by a single lookup while this one asks the whole index, so the two are not
        /// equivalent and neither may be used as evidence for the other.
        /// </summary>
        internal static bool TryFindUniqueRecord(ItemIdentity identity, IdentityIndex index, out IdentityRecord record)
        {
            record = null;
            if (identity == null || !identity.Stamped || index == null)
            {
                return false;
            }

            List<IdentityRecord> members;
            if (!index.TryGet(identity.Key, out members) || members == null || members.Count == 0)
            {
                return false;
            }

            IdentityRecord byGuid = null;
            int byGuidCount = 0;
            IdentityRecord byPath = null;
            int byPathCount = 0;
            for (int i = 0; i < members.Count; i++)
            {
                IdentityRecord candidate = members[i];
                if (candidate == null)
                {
                    continue;
                }

                if (candidate.Guid == identity.Guid && SameString(candidate.SourceKey, identity.SourceKey))
                {
                    byGuidCount++;
                    if (byGuid == null)
                    {
                        byGuid = candidate;
                    }

                    continue;
                }

                if (SameString(candidate.SourceKey, identity.SourceKey)
                    && SameString(candidate.RelativePath, identity.RelativePath))
                {
                    byPathCount++;
                    if (byPath == null)
                    {
                        byPath = candidate;
                    }
                }
            }

            if (byGuidCount == 1)
            {
                record = byGuid;
            }
            else if (byGuidCount == 0 && byPathCount == 1)
            {
                record = byPath;
            }
            else
            {
                return false;
            }

            // Rule 4: IdentityRecord has no notion of "stamped", so this can only be checked against the
            // identity's own four fields. Checking a record.Stamped would not even compile.
            if (record.Id != identity.Key.Id
                || record.Type != identity.Key.Type
                || record.Guid != identity.Guid
                || !SameString(record.SourceKey, identity.SourceKey)
                || !SameString(record.RelativePath, identity.RelativePath))
            {
                record = null;
                return false;
            }

            return true;
        }

        /// <summary>
        /// A/B: reads the identity the live server-side world grid already holds for one ground item.
        /// Every match is exact on region, instance id, item id and state bytes, and must be unique.
        /// This is same-process authoritative state, not wire data, and it is read live so a previous
        /// world's instance ids can never be attached to this world's item. Fail-closed: any missing,
        /// ambiguous or invalid input returns false and leaves identity null.
        /// </summary>
        internal static bool TryFindLocalItemDataIdentity(byte x, byte y, ushort id, byte[] state, uint instanceID,
            out ItemIdentity identity)
        {
            identity = null;
            bool resolved = false;
            try
            {
                resolved = TryFindLocalItemDataIdentityCore(x, y, id, state, instanceID, out identity);
            }
            catch (Exception)
            {
                identity = null;
                resolved = false;
            }

            if (!resolved)
            {
                RecordLocalItemDataLookupFailure();
            }

            return resolved;
        }

        private static bool TryFindLocalItemDataIdentityCore(byte x, byte y, ushort id, byte[] state, uint instanceID,
            out ItemIdentity identity)
        {
            identity = null;
            if (instanceID == 0)
            {
                return false;
            }

            ItemRegion[,] regions = CurrentWorldRegions;
            if (regions == null || x >= regions.GetLength(0) || y >= regions.GetLength(1))
            {
                return false;
            }

            ItemRegion region = regions[x, y];
            if (region == null || region.items == null)
            {
                return false;
            }

            List<ItemData> items = region.items;
            Item matchedItem = null;
            for (int i = 0; i < items.Count; i++)
            {
                ItemData data = items[i];
                if (data == null || data.instanceID != instanceID)
                {
                    continue;
                }

                Item candidate = data.item;
                if (candidate == null || candidate.id != id)
                {
                    continue;
                }

                if (!StatesEqual(candidate.state, state))
                {
                    continue;
                }

                if (matchedItem != null)
                {
                    // The live grid must contain exactly one owner for this instance id; two
                    // matches are ambiguous, so refuse instead of picking one.
                    return false;
                }

                matchedItem = candidate;
            }

            if (matchedItem == null)
            {
                return false;
            }

            ItemIdentity found;
            if (!ItemIdentityTable.TryGet(matchedItem, out found) || found == null || !found.Stamped)
            {
                return false;
            }

            if (found.Key.Type != EAssetType.ITEM || found.Key.Id != id)
            {
                return false;
            }

            identity = found.Clone();
            return true;
        }

        /// <summary>
        /// Content equality: local loopback may hand spawnItem a fresh array copy of the same state.
        /// </summary>
        private static bool StatesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null)
            {
                return left == right;
            }

            if (left.Length != right.Length)
            {
                return false;
            }

            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i])
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// B: resolves a local ItemData identity to the exact record and live ItemAsset the spawn
        /// wrappers need. No handshake/session generation is consulted because this is same-process
        /// server state, not wire data. Fail-closed on every missing or ambiguous step.
        /// </summary>
        internal static bool TryResolveLocalItemDataAsset(byte x, byte y, ushort id, byte[] state, uint instanceID,
            out ItemIdentity identity, out ItemAsset expectedAsset)
        {
            identity = null;
            expectedAsset = null;
            try
            {
                ItemIdentity found;
                if (!TryFindLocalItemDataIdentity(x, y, id, state, instanceID, out found))
                {
                    return false;
                }

                IdentityIndex index;
                LiveAssetSnapshot live;
                int runtimeGeneration;
                if (!RuntimeIndexRegistry.TryGetSnapshot(out index, out live, out runtimeGeneration)
                    || index == null || live == null)
                {
                    RecordLocalItemDataLookupFailure();
                    return false;
                }

                IdentityRecord record;
                if (!TryFindUniqueRecord(found, index, out record))
                {
                    RecordLocalItemDataLookupFailure();
                    return false;
                }

                Asset resolved;
                if (!live.TryGetAsset(record, out resolved) || !(resolved is ItemAsset))
                {
                    RecordLocalItemDataLookupFailure();
                    return false;
                }

                identity = found;
                expectedAsset = (ItemAsset)resolved;
                return true;
            }
            catch (Exception)
            {
                identity = null;
                expectedAsset = null;
                RecordLocalItemDataLookupFailure();
                return false;
            }
        }

        private static bool SameString(string a, string b)
        {
            return string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Replays one <c>ReceiveItems</c> body from <paramref name="bodyStartBit"/> and returns where it ends,
        /// its header, and the per-item mapping in page order (section 3.5). The private B-phase walker cannot be
        /// reused: it implements the inventory page layout, not this one.
        /// </summary>
        internal static bool TryWalkWorldBody(byte[] buffer, int length, long bodyStartBit,
            out long walkedEndBit, out WorldBodyHeader header, out WorldItemSlot[] slots)
        {
            walkedEndBit = bodyStartBit;
            header = default(WorldBodyHeader);
            slots = null;

            if (buffer == null)
            {
                return false;
            }

            long limit = (long)length * 8;
            if (bodyStartBit < 0 || bodyStartBit > limit)
            {
                return false;
            }

            long bitPos = bodyStartBit;

            // Header, always 40 bits: x(8) y(8) packet(8) count(16). The count is read unconditionally - vanilla
            // reads it whether or not packet is zero (SDK ItemManager.cs:605) - which is why an empty page still
            // ends at bit 40 and not at bit 24.
            uint regionX;
            uint regionY;
            uint packet;
            uint count;
            if (!TryReadAt(buffer, bitPos, 8, limit, out regionX)
                || !TryReadAt(buffer, bitPos + 8, 8, limit, out regionY)
                || !TryReadAt(buffer, bitPos + 16, 8, limit, out packet)
                || !TryReadAt(buffer, bitPos + 24, 16, limit, out count))
            {
                return false;
            }

            bitPos += 40;

            // sortOrder is the one conditional header field: it is read only when count > 0 (SDK :606-609).
            if (count > 0)
            {
                uint ignoredSortOrder;
                if (!TryReadAt(buffer, bitPos, 32, limit, out ignoredSortOrder))
                {
                    return false;
                }

                bitPos += 32;
            }

            WorldItemSlot[] walked = new WorldItemSlot[count];
            for (int index = 0; index < walked.Length; index++)
            {
                uint itemId;
                uint stateLength;
                uint instanceId;
                uint ignoredField;
                if (!TryReadAt(buffer, bitPos, 16, limit, out itemId)             // id
                    || !TryReadAt(buffer, bitPos + 16, 8, limit, out ignoredField) // amount, only the width matters
                    || !TryReadAt(buffer, bitPos + 24, 8, limit, out ignoredField) // quality, likewise
                    || !TryReadAt(buffer, bitPos + 32, 8, limit, out stateLength))
                {
                    return false;
                }

                bitPos += 40;

                if (stateLength > 0)
                {
                    // WriteBytes aligns to a byte BEFORE the state bytes and does nothing at all for a zero
                    // length state (real-IL: length < 1 returns true without aligning). So the padding belongs
                    // in front of a NON-EMPTY state only, and it is anchored on the absolute bit offset of the
                    // state start - not on "the previous item ended on a half byte".
                    int padBits = (int)((8 - (bitPos & 7)) & 7);
                    if (padBits > 0)
                    {
                        if (bitPos + padBits > limit || !PaddingIsZero(buffer, bitPos, padBits))
                        {
                            return false;
                        }

                        bitPos += padBits;
                    }

                    long stateBits = (long)stateLength * 8;
                    if (bitPos + stateBits > limit)
                    {
                        return false;
                    }

                    bitPos += stateBits;
                }

                // point is a ClampedVector3: three WriteClampedFloat calls at their default 13 integer + 7
                // fractional bits each, so 60 bits (UnityNetPakWriterEx.cs:201), then the 32-bit instance id.
                // The walk only needs the widths, never the coordinates, so the 60 bits are skipped as a block.
                if (bitPos + 92 > limit || !TryReadAt(buffer, bitPos + 60, 32, limit, out instanceId))
                {
                    return false;
                }

                bitPos += 92;

                walked[index] = new WorldItemSlot((ushort)itemId, instanceId);
            }

            walkedEndBit = bitPos;
            header = new WorldBodyHeader((byte)regionX, (byte)regionY, (byte)packet, walked.Length);
            slots = walked;
            return true;
        }

        /// <summary>
        /// Reads <paramref name="bitCount"/> bits at <paramref name="bitPos"/> in the reader's bit order (little
        /// endian, low bit of each byte first - the order <c>NetPakReader.ReadBits</c> consumes). Returns false
        /// rather than reading past <paramref name="limit"/>.
        ///
        /// Same helper the B-phase walker uses; it cannot be shared because that one is private to the intake
        /// parser, and copying six lines is cheaper than widening that class's surface for one caller.
        /// </summary>
        private static bool TryReadAt(byte[] buffer, long bitPos, int bitCount, long limit, out uint value)
        {
            value = 0;
            if (buffer == null || bitPos < 0 || bitCount < 0 || bitCount > 32)
            {
                return false;
            }

            if (bitPos + bitCount > limit)
            {
                return false;
            }

            int byteIndex = (int)(bitPos >> 3);
            int bitOffset = (int)(bitPos & 7);
            int bytesNeeded = (bitOffset + bitCount + 7) >> 3;
            int available = buffer.Length - byteIndex;
            if (available < bytesNeeded)
            {
                bytesNeeded = available;
            }

            ulong word = 0;
            for (int i = 0; i < bytesNeeded; i++)
            {
                word |= (ulong)buffer[byteIndex + i] << (8 * i);
            }

            word >>= bitOffset;
            ulong mask = (1UL << bitCount) - 1;
            value = (uint)(word & mask);
            return true;
        }

        /// <summary>
        /// True when the <paramref name="padBits"/> bits starting at <paramref name="bitPos"/> are all zero, which
        /// is what the vanilla writer emits and what the vanilla reader demands.
        /// </summary>
        private static bool PaddingIsZero(byte[] buffer, long bitPos, int padBits)
        {
            for (int i = 0; i < padBits; i++)
            {
                long bit = bitPos + i;
                int byteIndex = (int)(bit >> 3);
                if (byteIndex < 0 || byteIndex >= buffer.Length)
                {
                    return false;
                }

                if ((buffer[byteIndex] & (1 << (int)(bit & 7))) != 0)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// W1: <c>ItemManager.SendItems_Write</c> (<c>ItemManager.cs:697</c>). Postfix only - the page is complete at
    /// that point and the append has nothing to prepare, so no prefix and no finalizer.
    /// </summary>
    [HarmonyPatch(typeof(ItemManager), "SendItems_Write")]
    internal static class WorldSendItemsWritePatch
    {
        /// <summary>
        /// Runs after vanilla finished the page and before the message is sent, which is the last moment the
        /// region's item list still holds the objects vanilla just wrote (sections 1.3, 3.6).
        /// </summary>
        [HarmonyPostfix]
        internal static void Postfix(NetPakWriter __0, object[] __args)
        {
            WireIdentityWorldOutbound.WriteTail(__0, __args);
        }
    }

    /// <summary>
    /// R1: <c>ItemManager.ReceiveItems</c> (<c>ItemManager.cs:566</c>). The prefix locates the body start before
    /// vanilla consumes the reader; the postfix interprets it afterwards, when vanilla's cursor proves the body
    /// ended where the replay says it did (section 3.3).
    /// </summary>
    [HarmonyPatch(typeof(ItemManager), "ReceiveItems")]
    internal static class WorldReceiveItemsPatch
    {
        /// <summary>
        /// Records where the page body starts. The prefix runs before vanilla has read a single field, so the
        /// reader cursor is still at the very first bit of the page. The postfix cannot recover this: by then
        /// vanilla has advanced the cursor and the only remaining anchor would be a guessed header size.
        /// </summary>
        [HarmonyPrefix]
        internal static void Prefix(object[] __args, out WorldTailScope __state)
        {
            __state = default(WorldTailScope);

            NetPakReader reader = WireIdentityReadScope.ReaderFrom(__args);
            if (reader == null)
            {
                return;
            }

            __state = new WorldTailScope(true, ((long)reader.readByteIndex * 8) - reader.scratchBitCount);
        }

        [HarmonyPostfix]
        internal static void Postfix(object[] __args, WorldTailScope __state)
        {
            NetPakReader reader = WireIdentityReadScope.ReaderFrom(__args);
            if (reader == null)
            {
                return;
            }

            WireIdentityWorldOutbound.ReadTail(reader, __state);
        }
    }

    /// <summary>
    /// P1: <c>ItemManager.spawnItem</c> (<c>ItemManager.cs:475</c>). The only construction entry point, and the
    /// carrier of the two instruction-level call-site wrappers (A at <c>:477</c>, B at <c>:489</c>).
    ///
    /// The prefix takes four of the nine parameters on purpose: region, id and instance id are all needed to decide
    /// whether a pending binding belongs to THIS construction, so an instance id alone would be ambiguous.
    /// There is no postfix.
    /// </summary>
    [HarmonyPatch(typeof(ItemManager), "spawnItem")]
    internal static class WorldSpawnItemPatch
    {
        /// <summary>
        /// One holder per <c>spawnItem</c> invocation, current thread only.
        ///
        /// Every invocation pushes exactly one holder - a refusing prefix pushes an EMPTY one so that the wrappers
        /// can never borrow an outer construction's identity (section 7.1, holder rule 3). Seeded with an instance so
        /// that the field is never null and never needs a lazy initialiser inside a patch body.
        /// </summary>
        [ThreadStatic]
        internal static Stack<WorldSpawnCallSiteHolder> HolderStack = new Stack<WorldSpawnCallSiteHolder>();

        /// <summary>
        /// True only when the transpiler found each of the two targets exactly once and replaced both. Anything
        /// else is fail-closed: the prefix does not even look at the gate, because a half-installed replacement
        /// would let the model path run against a frame the constructor would never see (section 7.3).
        ///
        /// Written by the transpiler, which runs while Harmony applies the patch, and read afterwards by the prefix.
        /// </summary>
        internal static bool CallSitesReplaced = false;

        /// <summary>
        /// Current thread's holder stack, created on first use. A <c>[ThreadStatic]</c> field's initialiser runs
        /// only on the thread that triggers the type initialiser, so every other thread would see null; the lazy
        /// accessor is what makes the field safe on the network thread as well as the main one.
        /// </summary>
        internal static Stack<WorldSpawnCallSiteHolder> GetHolderStack()
        {
            Stack<WorldSpawnCallSiteHolder> stack = HolderStack;
            if (stack == null)
            {
                stack = new Stack<WorldSpawnCallSiteHolder>();
                HolderStack = stack;
            }

            return stack;
        }

        /// <summary>
        /// The holder of the construction currently running on this thread, or null when none is. The wrappers read
        /// only this: they must never walk the stack looking for a valid scope, because a scope that is not the
        /// innermost one belongs to somebody else.
        /// </summary>
        internal static WorldSpawnCallSiteHolder PeekHolder()
        {
            Stack<WorldSpawnCallSiteHolder> stack = HolderStack;
            if (stack == null || stack.Count == 0)
            {
                return null;
            }

            return stack.Peek();
        }

        /// <summary>
        /// Pushes exactly one holder per construction, then hands it out as the cleanup credential.
        ///
        /// A refusing pre-check still pushes an EMPTY holder: without it the wrappers would read the outer
        /// construction's scope and stamp this item with that one's identity. The credential is only delivered
        /// once the push succeeded - a null <c>__state</c> tells the finalizer it has nothing to pop.
        /// </summary>
        [HarmonyPrefix]
        internal static void Prefix(byte x, byte y, ushort id, uint instanceID,
            out WorldSpawnCallSiteHolder __state)
        {
            __state = null;

            WorldSpawnScope scope;
            if (!WireIdentityWorldOutbound.TryEnterSpawn(x, y, id, instanceID, out scope))
            {
                // TryEnterSpawn has already booked the single "missing identity" observation for this
                // construction; the prefix must not book it a second time.
                scope = WorldSpawnScope.Empty();
            }

            WorldSpawnCallSiteHolder holder = new WorldSpawnCallSiteHolder(scope);
            try
            {
                GetHolderStack().Push(holder);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("world spawn holder push failed - " + exception.Message);
                return;
            }

            __state = holder;
        }

        /// <summary>
        /// Replaces exactly two instructions inside <c>spawnItem</c>: the asset lookup at <c>ItemManager.cs:477</c>
        /// and the four-argument <c>Item</c> constructor at <c>:489</c>. Both replacements are stack-identical to
        /// what they replace, so no surrounding instruction has to move.
        ///
        /// Both targets must be found EXACTLY once. A missing or duplicated target means the vanilla layout is not
        /// the one this phase was written against, and a half-installed pair is worse than none: the prefix would
        /// consume a binding for a frame the constructor never sees. So the failure mode is "replace nothing and
        /// leave <c>CallSitesReplaced</c> false", which the prefix obeys by not even reading the gate.
        /// </summary>
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            CallSitesReplaced = false;

            MethodInfo assetLookup = typeof(Assets).GetMethod("find", BindingFlags.Public | BindingFlags.Static,
                null, new Type[] { typeof(EAssetType), typeof(ushort) }, null);
            ConstructorInfo ctorCall = typeof(Item).GetConstructor(new Type[]
                { typeof(ushort), typeof(byte), typeof(byte), typeof(byte[]) });
            MethodInfo assetWrapper = typeof(WireIdentityWorldOutbound).GetMethod("InvokeAssetLookup",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            MethodInfo ctorWrapper = typeof(WireIdentityWorldOutbound).GetMethod("InvokeItemCtor",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);

            if (assetLookup == null || ctorCall == null || assetWrapper == null || ctorWrapper == null)
            {
                UnboundIDPlugin.SafeLogWarning(
                    "world spawn transpiler: method lookup failed; leaving both call sites untouched");
                return original;
            }

            int assetHits = 0;
            int ctorHits = 0;
            for (int i = 0; i < original.Count; i++)
            {
                CodeInstruction code = original[i];
                if (code.opcode == OpCodes.Call && Equals(code.operand, assetLookup))
                {
                    assetHits++;
                }
                else if (code.opcode == OpCodes.Newobj && Equals(code.operand, ctorCall))
                {
                    ctorHits++;
                }
            }

            if (assetHits != 1 || ctorHits != 1)
            {
                UnboundIDPlugin.SafeLogWarning(
                    "world spawn transpiler: expected one asset lookup and one Item ctor, found " + assetHits
                    + " and " + ctorHits + "; leaving both call sites untouched");
                return original;
            }

            List<CodeInstruction> patched = new List<CodeInstruction>(original.Count);
            for (int i = 0; i < original.Count; i++)
            {
                CodeInstruction code = original[i];
                if (code.opcode == OpCodes.Call && Equals(code.operand, assetLookup))
                {
                    // Same opcode, same stack shape: the wrapper takes (EAssetType, ushort) and returns Asset.
                    CodeInstruction replacement = new CodeInstruction(OpCodes.Call, assetWrapper);
                    CopyControlFlow(code, replacement);
                    patched.Add(replacement);
                    continue;
                }

                if (code.opcode == OpCodes.Newobj && Equals(code.operand, ctorCall))
                {
                    // newobj consumes (ushort, byte, byte, byte[]) and pushes an Item reference; a static call
                    // with the same parameters returning Item has exactly the same effect on the stack.
                    CodeInstruction replacement = new CodeInstruction(OpCodes.Call, ctorWrapper);
                    CopyControlFlow(code, replacement);
                    patched.Add(replacement);
                    continue;
                }

                patched.Add(code);
            }

            CallSitesReplaced = true;
            return patched;
        }

        /// <summary>Keeps exception handlers and branch targets attached to the instruction being replaced.</summary>
        private static void CopyControlFlow(CodeInstruction from, CodeInstruction to)
        {
            if (from.labels != null && from.labels.Count > 0)
            {
                to.labels.AddRange(from.labels);
            }

            if (from.blocks != null && from.blocks.Count > 0)
            {
                to.blocks.AddRange(from.blocks);
            }
        }

        /// <summary>
        /// Pops the holder this construction pushed and drops its scope. The trim is by credential, not by
        /// <c>HasFrame</c>: a refused construction also pushed a holder, and popping only the "interesting" ones
        /// would leave the stack misaligned for every construction that follows.
        ///
        /// A credential that is not the current top is NOT searched for. Popping somebody else's holder would
        /// silently move an enclosing construction's cleanup onto this one, which is exactly the corruption the
        /// credential check exists to prevent; the mismatch is reported and the stack is left alone.
        /// </summary>
        [HarmonyFinalizer]
        internal static void Finalizer(WorldSpawnCallSiteHolder __state)
        {
            if (__state == null)
            {
                return;
            }

            Stack<WorldSpawnCallSiteHolder> stack = HolderStack;
            if (stack == null || stack.Count == 0)
            {
                UnboundIDPlugin.SafeLogWarning("world spawn finalizer: holder stack empty; nothing popped");
                return;
            }

            if (!ReferenceEquals(stack.Peek(), __state))
            {
                UnboundIDPlugin.SafeLogWarning(
                    "world spawn finalizer: credential is not the holder stack top; nothing popped");
                return;
            }

            stack.Pop();
            WireIdentityWorldOutbound.ExitSpawn(__state.Scope);
        }
    }

    /// <summary>
    /// C1: <c>ItemManager.CancelInstantiationsInRegion</c> (<c>ItemManager.cs:1094</c>). Postfix, because the
    /// vanilla body removes with a descending loop; by postfix time the removals really happened and our table
    /// follows the same region.
    /// </summary>
    [HarmonyPatch(typeof(ItemManager), "CancelInstantiationsInRegion")]
    internal static class WorldCancelRegionPatch
    {
        [HarmonyPostfix]
        internal static void Postfix(byte x, byte y)
        {
            WorldPendingTable.ClearForRegion(x, y);
        }
    }

    /// <summary>
    /// C2: <c>ItemManager.CancelInstantiationByInstanceId</c> (<c>ItemManager.cs:1105</c>). One instance id is
    /// cancelled by vanilla, so exactly that one binding leaves the table.
    /// </summary>
    [HarmonyPatch(typeof(ItemManager), "CancelInstantiationByInstanceId")]
    internal static class WorldCancelInstancePatch
    {
        [HarmonyPostfix]
        internal static void Postfix(uint instanceId)
        {
            // Vanilla removes the one matching pending instantiation it meets first while walking backwards
            // (SDK ItemManager.cs:1105-1115). The table is keyed by the same instance id, so exactly that one
            // binding has to leave with it - clearing the whole table here would drop every other area's page.
            WorldPendingTable.ClearByInstanceId(instanceId);
        }
    }

    /// <summary>
    /// C3: <c>ItemManager.ClearNetworkStuff</c> (<c>ItemManager.cs:913</c>). Its only caller is
    /// <c>Provider.resetChannels</c>, reached from connect / singleplayer / host / level edit - none of which go
    /// through <c>Provider.disconnect</c> - so the disconnect hook cannot cover these paths and both are needed.
    /// </summary>
    [HarmonyPatch(typeof(ItemManager), "ClearNetworkStuff")]
    internal static class WorldClearNetworkStuffPatch
    {
        [HarmonyPostfix]
        internal static void Postfix()
        {
            WorldPendingTable.ClearAll();
        }
    }
}
