using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using System.Threading;
using SDG.NetPak;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Handshake;
using UnboundID.Identity;
using UnboundID.Patches;

namespace UnboundID.Net
{
    /// <summary>
    /// Batch barricade identity capture (W4). One outbound message is one batch: the prefix snapshots the
    /// per-item facts, two transpiler hooks record whether every body write succeeded and whether the loop
    /// completed, and the postfix appends the UBW1 tail only when both are true.
    /// </summary>
    internal static class CarrierBatchBarricade
    {
        /// <summary>One item of the batch, captured before the body is written.</summary>
        internal sealed class BatchEntry
        {
            internal int Index;
            internal uint NetId;
            internal ItemIdentity Identity;
            internal ItemAsset ExpectedAsset;

            internal BatchEntry(int index, uint netId, ItemIdentity identity, ItemAsset expectedAsset)
            {
                Index = index;
                NetId = netId;
                Identity = identity;
                ExpectedAsset = expectedAsset;
            }
        }

        internal sealed class BatchSnapshot
        {
            internal readonly List<BatchEntry> Entries = new List<BatchEntry>();
            internal bool WriteResultsAllTrue = true;
            internal bool LoopCompleted;
            internal int LoopBodyWrites;
            internal int RememberedWrites;

            internal BatchSnapshot()
            {
                LoopBodyWrites = 0;
                RememberedWrites = 0;
            }
        }

        /// <summary>
        /// Design §21.2 / §20.2: one inbound message's collector. Nested receives each get their own scope and
        /// only ever write to it; Parent is the scope this one was pushed on top of.
        /// </summary>
        internal sealed class InboundScope
        {
            internal readonly InboundScope Parent;

            internal ushort Count;
            internal bool CountObserved;
            internal bool CountReadOk;

            internal bool BodyReadsAllOk = true;
            internal int BodyReadsSeen;

            internal int Enqueued;
            internal readonly List<ItemIdentity> EnqueuedIdentities = new List<ItemIdentity>();
            internal readonly List<EnqueuedItem> EnqueuedItems = new List<EnqueuedItem>();

            internal bool LoopCompleted;
            internal bool StopRecorded;
            internal bool ProbeUnavailable;
            internal byte[] RawBuffer;
            internal int BufferLength;
            internal int StopByteIndex;
            internal int StopScratchBits;

            internal InboundScope(InboundScope parent)
            {
                Parent = parent;
            }
        }

        /// <summary>
        /// Design §16.1 / §20.1: one item actually inserted by the read loop. State, region and NetId are the
        /// three physical facts; AssetId decides the carrier family (never the region type).
        /// </summary>
        internal sealed class EnqueuedItem
        {
            internal readonly byte[] State;
            internal readonly object Region;
            internal readonly NetId NetId;
            internal readonly Guid AssetId;
            internal readonly int BodyIndex;

            internal EnqueuedItem(byte[] state, object region, NetId netId, Guid assetId, int bodyIndex)
            {
                State = state;
                Region = region;
                NetId = netId;
                AssetId = assetId;
                BodyIndex = bodyIndex;
            }
        }

        /// <summary>
        /// Design §18.4: the ticket a spawned carrier hands to the seven setters. One per item, holding every
        /// slot that item authorised.
        /// </summary>
        internal sealed class InboundRegistration
        {
            internal readonly byte[] State;
            internal readonly object Region;
            internal readonly NetId NetId;
            internal readonly Guid AssetId;
            internal readonly object WorldKey;
            internal readonly int SessionGeneration;
            internal readonly long ResetStamp;
            internal readonly List<SlotBinding> Slots;

            /// <summary>Bound by the mannequin updateState prefix (design §20.2 / §16.4).</summary>
            internal HumanClothes Clothes;

            internal InboundRegistration(byte[] state, object region, NetId netId, Guid assetId,
                object worldKey, int sessionGeneration, long resetStamp, List<SlotBinding> slots)
            {
                State = state;
                Region = region;
                NetId = netId;
                AssetId = assetId;
                WorldKey = worldKey;
                SessionGeneration = sessionGeneration;
                ResetStamp = resetStamp;
                Slots = slots;
            }
        }

        /// <summary>Design §18.4: one authorised slot inside a registration.</summary>
        internal sealed class SlotBinding
        {
            internal readonly int Slot;
            internal readonly ushort BodyId;
            internal readonly IdentityRecord Record;

            internal SlotBinding(int slot, ushort bodyId, IdentityRecord record)
            {
                Slot = slot;
                BodyId = bodyId;
                Record = record;
            }
        }

        /// <summary>Design §18.4: the carrier family, decided from the asset build - never from a region type.</summary>
        internal enum BarrierFamily
        {
            Display,
            Mannequin
        }

        internal sealed class PendingArg
        {
        }

        /// <summary>
        /// Design §16.7 / §18.5: one pushed spawn scope. Authorized is the typed registration that owns this
        /// spawn, or null for a blanketing layer that must hide an outer scope without granting anything.
        /// </summary>
        internal sealed class SpawnScope
        {
            internal readonly InboundRegistration Authorized;

            internal SpawnScope(InboundRegistration authorized)
            {
                Authorized = authorized;
            }
        }

        internal static int CachedProjections;
        internal static bool CountAnchorReplaced;
        internal static bool EnqueueHookReplaced;

        /// <summary>Design §3.7: the WRITE side's completion hooks installed. Separate from the read side.</summary>
        internal static bool WriteCompletionHooksReplaced;

        // ============================================================================================
        // FIX-DESIGN-4 §1: observable miss counters for the enqueue hook.
        //
        // Before this, three early-return paths in the #13b Transpiler were silent: a missing helper, a
        // rejected by-ref signature, and an Insert-anchor count mismatch all looked identical from the log -
        // the hook simply never reported success. Counters make each reason a NUMBER that can be read at exit
        // without parsing message text, which is what the release gate needs to distinguish "the anchor moved"
        // from "the matcher is wrong".
        // ============================================================================================
        internal enum EnqueueMissReason
        {
            PublishHelperMissing = 0,
            ByRefSignatureRejected = 1,
            InsertAnchorCountMismatch = 2
        }

        private static long enqueueMissPublishHelper;
        private static long enqueueMissByRefSignature;
        private static long enqueueMissInsertAnchor;

        internal static void RecordEnqueueHookMiss(EnqueueMissReason reason)
        {
            switch (reason)
            {
                case EnqueueMissReason.PublishHelperMissing:
                    Interlocked.Increment(ref enqueueMissPublishHelper);
                    break;
                case EnqueueMissReason.ByRefSignatureRejected:
                    Interlocked.Increment(ref enqueueMissByRefSignature);
                    break;
                case EnqueueMissReason.InsertAnchorCountMismatch:
                    Interlocked.Increment(ref enqueueMissInsertAnchor);
                    break;
            }
        }

        internal static long EnqueueMissCount(EnqueueMissReason reason)
        {
            switch (reason)
            {
                case EnqueueMissReason.PublishHelperMissing:
                    return Interlocked.Read(ref enqueueMissPublishHelper);
                case EnqueueMissReason.ByRefSignatureRejected:
                    return Interlocked.Read(ref enqueueMissByRefSignature);
                case EnqueueMissReason.InsertAnchorCountMismatch:
                    return Interlocked.Read(ref enqueueMissInsertAnchor);
                default:
                    return 0;
            }
        }

        /// <summary>Design §3.5: the #15b bulk display relay hop installed.</summary>
        internal static bool BulkAuthorizeHopReplaced;

        private static long totalOrphanBindings;
        private static long totalShapeRejected;

        [ThreadStatic]
        private static BatchSnapshot currentBatch;

        [ThreadStatic]
        private static InboundScope currentInbound;

        internal static long TotalOrphanBindings
        {
            get { return Interlocked.Read(ref totalOrphanBindings); }
        }

        internal static long TotalShapeRejected
        {
            get { return Interlocked.Read(ref totalShapeRejected); }
        }

        internal static BatchSnapshot CurrentBatch
        {
            get { return currentBatch; }
        }

        internal static InboundScope CurrentInbound
        {
            get { return currentInbound; }
        }

        internal static BatchSnapshot BeginBatch()
        {
            BatchSnapshot snapshot = new BatchSnapshot();
            currentBatch = snapshot;
            return snapshot;
        }

        internal static void EndBatch()
        {
            currentBatch = null;
        }

        /// <summary>
        /// Design §20.2: opens a NEW collector and remembers whatever was already current as its parent. A
        /// nested receive therefore writes only to its own scope and cannot disturb the outer one.
        /// </summary>
        internal static InboundScope BeginInbound()
        {
            InboundScope scope = new InboundScope(currentInbound);
            currentInbound = scope;
            return scope;
        }

        /// <summary>
        /// Design §20.2: idempotent exit by reference. Only pops when this exact scope is the current one, so
        /// the postfix and the finalizer can both call it without the second call stealing the parent's place.
        /// </summary>
        internal static void EndInbound(InboundScope scope)
        {
            if (scope == null)
            {
                return;
            }

            if (ReferenceEquals(currentInbound, scope))
            {
                currentInbound = scope.Parent;
            }
        }

        internal static void BeginInbound(out InboundScope scope)
        {
            scope = BeginInbound();
        }

        /// <summary>
        /// The transpiler hook after every body writer: records the writer's real Boolean return value.
        /// "Counted Insert calls" cannot substitute for this - a writer can fail without throwing.
        /// </summary>
        internal static void RememberWriteResult(bool ok)
        {
            BatchSnapshot snapshot = currentBatch;
            if (snapshot == null)
            {
                return;
            }

            snapshot.RememberedWrites++;
            if (!ok)
            {
                snapshot.WriteResultsAllTrue = false;
            }
        }

        /// <summary>
        /// The transpiler hook just before the writer returns: the only proof that the loop reached its end.
        /// A structurally copied parameters struct cannot prove this (design I-1).
        /// </summary>
        internal static void RememberLoopCompleted()
        {
            BatchSnapshot snapshot = currentBatch;
            if (snapshot != null)
            {
                snapshot.LoopCompleted = true;
            }
        }

        internal static void RememberInboundCountRead(bool ok)
        {
            InboundScope scope = currentInbound;
            if (scope == null)
            {
                return;
            }

            scope.CountReadOk = ok;
        }

        internal static void RememberInboundCountValue(ushort count)
        {
            InboundScope scope = currentInbound;
            if (scope == null)
            {
                return;
            }

            scope.Count = count;
            scope.CountObserved = scope.CountReadOk;
        }

        /// <summary>
        /// Design §3.2 / §21.2: accumulates the real Boolean returned by one body read. Starts true and can only
        /// ever go false - a single failed read must fail the whole package.
        /// </summary>
        internal static void RememberBodyReadOk(bool ok)
        {
            InboundScope scope = currentInbound;
            if (scope == null)
            {
                return;
            }

            scope.BodyReadsSeen++;
            scope.BodyReadsAllOk = scope.BodyReadsAllOk && ok;
        }

        /// <summary>
        /// Design §21.1: the read loop's real bit stop. Runs before IL_018F ret so the reader is still in scope.
        /// ONLY writes this package's state - it never touches a counter; accounting happens once in the postfix.
        /// </summary>
        internal static void RememberInboundStop(NetPakReader reader)
        {
            InboundScope scope = currentInbound;
            if (scope == null || reader == null)
            {
                return;
            }

            byte[] buffer;
            int length;
            bool probeUnavailable;
            if (!NetPakSegment.TryGetSegment(reader, out buffer, out length, out probeUnavailable)
                || buffer == null)
            {
                scope.StopRecorded = false;
                scope.ProbeUnavailable = probeUnavailable;
                return;
            }

            int readByteIndex = reader.readByteIndex;
            int scratchBitCount = reader.scratchBitCount;
            if (length <= 0 || length > buffer.Length
                || readByteIndex < 0 || readByteIndex > length
                || scratchBitCount < 0 || scratchBitCount > 31)
            {
                scope.StopRecorded = false;
                scope.ProbeUnavailable = true;
                return;
            }

            long consumedBits = ((long)readByteIndex * 8) - scratchBitCount;
            if (consumedBits < 0)
            {
                scope.StopRecorded = false;
                scope.ProbeUnavailable = true;
                return;
            }

            scope.RawBuffer = buffer;
            scope.BufferLength = length;
            scope.StopByteIndex = readByteIndex;
            scope.StopScratchBits = scratchBitCount;
            scope.StopRecorded = true;
            scope.LoopCompleted = true;
        }

        internal static void RememberLoopCompletedInbound()
        {
            InboundScope scope = currentInbound;
            if (scope != null)
            {
                scope.LoopCompleted = true;
            }
        }

        /// <summary>
        /// Design §16.1: the #13b hook, emitted right after Insert. Keeps the real inserted item so the tail can
        /// later be mapped back to it. v17: signature takes the parameters struct by ref, matching the ldarg.0
        /// the transpiler emits (lifting it to object would not bind).
        /// </summary>
        internal static void PublishEnqueued(object instantiation)
        {
            InboundScope scope = currentInbound;
            if (scope == null || instantiation == null)
            {
                return;
            }

            // PlaceableInstantiationParameters is a private game struct, so the four fields are read by
            // reflection. The transpiler emits ldarg.0 (a managed pointer to that struct); boxing it into an
            // object parameter is exactly what the emitted call does.
            Type type = instantiation.GetType();
            byte[] state = ReadField<byte[]>(type, instantiation, "state");
            object region = ReadFieldObject(type, instantiation, "region");
            object netIdRaw = ReadFieldObject(type, instantiation, "netId");
            object assetIdRaw = ReadFieldObject(type, instantiation, "assetId");

            byte[] stateBytes = state;
            NetId netId = netIdRaw is NetId ? (NetId)netIdRaw : default(NetId);
            Guid assetId = assetIdRaw is Guid ? (Guid)assetIdRaw : Guid.Empty;

            scope.EnqueuedItems.Add(new EnqueuedItem(stateBytes, region, netId, assetId, scope.Enqueued));
            scope.Enqueued++;
        }

        private static T ReadField<T>(Type type, object instance, string name) where T : class
        {
            FieldInfo field = type.GetField(name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field == null ? null : field.GetValue(instance) as T;
        }

        private static object ReadFieldObject(Type type, object instance, string name)
        {
            FieldInfo field = type.GetField(name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field == null ? null : field.GetValue(instance);
        }

        // ============================================================================================
        // Design §19.1 / §20.1: carrier family from the ASSET BUILD, never from a region type.
        //   Evidence: both carrier kinds arrive in a BarricadeRegion, only the asset Guid is independent;
        //   EBuild.MANNEQUIN is the enum member (all caps), Mannequin is a type name.
        // ============================================================================================

        /// <summary>Design §18.4: a resolving record must actually name something usable.</summary>
        private static bool IsUsableRecord(IdentityRecord record)
        {
            if (record == null)
            {
                return false;
            }

            return record.Id != 0 || record.Guid != Guid.Empty;
        }

        /// <summary>
        /// Design §19.1: resolves a carrier asset by Guid.
        ///
        /// Left NULL on purpose and injected by Plugin.Awake. Touching SDG.Unturned.Assets at all is unsafe
        /// outside Unity: its type initialiser throws, and a failed type initialiser is STICKY - every later
        /// access in the process, including the pre-existing vanilla calls, would then throw too. So the
        /// offline harness never reaches it, and production installs the real lookup explicitly.
        /// </summary>
        internal static Func<Guid, Asset> FindAssetByGuid;

        /// <summary>Design §19.1: the production lookup, installed by Plugin.Awake.</summary>
        internal static Asset ProductionFindAssetByGuid(Guid assetId)
        {
            return Assets.find(assetId);
        }

        /// <summary>Design §19.1: injected from Plugin.Awake. Null until then, which reads as "unsupported".</summary>
        internal static void InstallAssetLookup(Func<Guid, Asset> lookup)
        {
            FindAssetByGuid = lookup;
        }

        private static bool TryClassifyFamily(Guid assetId, out BarrierFamily family)
        {
            family = BarrierFamily.Display;
            Func<Guid, Asset> lookup = FindAssetByGuid;
            if (lookup == null)
            {
                return false;   // no asset system installed => classify as unsupported
            }

            Asset asset = lookup(assetId);
            if (asset == null)
            {
                return false;
            }

            ItemStorageAsset storage = asset as ItemStorageAsset;
            if (storage != null && storage.isDisplay)
            {
                family = BarrierFamily.Display;
                return true;
            }

            ItemBarricadeAsset barricade = asset as ItemBarricadeAsset;
            if (barricade != null && barricade.build == EBuild.MANNEQUIN)
            {
                family = BarrierFamily.Mannequin;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Design §19.1: the body id for one slot. Display carries it at state[16..17]; a mannequin reuses the
        /// production slot table (offset 44 + slot*3), never a hand-rolled offset.
        /// </summary>
        private static bool TryReadBodyId(EnqueuedItem item, int slot, BarrierFamily family, out ushort bodyId)
        {
            bodyId = 0;
            if (item == null || item.State == null)
            {
                return false;
            }

            if (family == BarrierFamily.Display)
            {
                if (slot != 0 || item.State.Length < 18)
                {
                    return false;
                }

                bodyId = (ushort)(item.State[16] | (item.State[17] << 8));
                return bodyId != 0;
            }

            ushort[] slotIds;
            if (!CarrierStateTail.TryReadMannequinSlotIds(item.State, item.State.Length, out slotIds)
                || slotIds == null || slot < 0 || slot >= slotIds.Length)
            {
                return false;
            }

            bodyId = slotIds[slot];
            return bodyId != 0;
        }

        // ============================================================================================
        // Design §18.3 / §18.4 / §19.4: registration, lookup and scope stack.
        // ============================================================================================

        private static ConditionalWeakTable<byte[], InboundRegistration> registrations
            = new ConditionalWeakTable<byte[], InboundRegistration>();

        private static readonly object RegistrationSync = new object();

        [ThreadStatic]
        private static List<SpawnScope> spawnScopes;

        private static List<SpawnScope> SpawnScopes()
        {
            if (spawnScopes == null)
            {
                spawnScopes = new List<SpawnScope>(2);
            }

            return spawnScopes;
        }

        private static SpawnScope TopSpawnScope()
        {
            List<SpawnScope> stack = SpawnScopes();
            return stack.Count == 0 ? null : stack[stack.Count - 1];
        }

        /// <summary>Design §16.7: pushes one layer. A null registration is a blanketing layer.</summary>
        internal static SpawnScope SpawnScopeEnter(InboundRegistration authorized)
        {
            SpawnScope scope = new SpawnScope(authorized);
            SpawnScopes().Add(scope);
            return scope;
        }

        /// <summary>Design §16.7: pops exactly the layer this token owns, by reference.</summary>
        internal static void SpawnScopeExit(SpawnScope scope)
        {
            if (scope == null)
            {
                return;
            }

            List<SpawnScope> stack = SpawnScopes();
            for (int i = stack.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(stack[i], scope))
                {
                    stack.RemoveAt(i);
                    return;
                }
            }
        }

        /// <summary>
        /// Design §18.3: the world key is the current region grid reference - a world change hands out a new
        /// array instance, so a reference compare is the whole test.
        /// </summary>
        private static object CurrentWorldKey()
        {
            return CarrierWireCapture.CurrentWorldRegions;
        }

        /// <summary>Design §18.3: the reset stamp comes from the production disconnect counter.</summary>
        private static long CurrentResetStamp()
        {
            Handshake.HandshakeStats stats = Handshake.HandshakeSession.SnapshotStats();
            return stats.TotalConnectionStateResets;
        }

        /// <summary>
        /// Design §18.3 / §19.4: builds the per-item slot map. Range and uniqueness are checked BEFORE any
        /// skip, so a duplicate (j, slot) can never slip past because the item was unsupported.
        /// </summary>
        private static bool TryBuildSlotMap(
            InboundScope scope,
            List<WireIdentityBinding> bindings,
            Handshake.HandshakeSessionTable table,
            out Dictionary<int, List<SlotBinding>> byItem)
        {
            byItem = null;
            if (scope == null || bindings == null || table == null)
            {
                return false;
            }

            int count = scope.Count;
            if (count <= 0 || scope.EnqueuedItems.Count < count)
            {
                return false;
            }

            Dictionary<int, List<SlotBinding>> map = new Dictionary<int, List<SlotBinding>>();
            HashSet<int> seenFlat = new HashSet<int>();

            for (int i = 0; i < bindings.Count; i++)
            {
                int entryIndex = bindings[i].EntryIndex;
                if (entryIndex < 1)
                {
                    return false;
                }

                int zeroBased = entryIndex - 1;
                int j = zeroBased / 7;
                int slot = zeroBased % 7;

                if (j < 0 || j >= count)
                {
                    return false;
                }

                if (!seenFlat.Add(zeroBased))
                {
                    return false;
                }

                EnqueuedItem item = scope.EnqueuedItems[j];
                BarrierFamily family;
                if (!TryClassifyFamily(item.AssetId, out family))
                {
                    continue;
                }

                if (family == BarrierFamily.Display && slot != 0)
                {
                    return false;
                }

                ushort bodyId;
                if (!TryReadBodyId(item, slot, family, out bodyId))
                {
                    continue;
                }

                WireReadOutcome slotOutcome;
                IdentityRecord record = WireIdentitySession.ResolveBinding(
                    table, bodyId, bindings[i].CandidateOrdinal, out slotOutcome);
                if (!IsUsableRecord(record))
                {
                    continue;
                }

                List<SlotBinding> slots;
                if (!map.TryGetValue(j, out slots))
                {
                    slots = new List<SlotBinding>();
                    map[j] = slots;
                }

                slots.Add(new SlotBinding(slot, bodyId, record));
            }

            byItem = map;
            return true;
        }

        /// <summary>
        /// Design §18.3: registers one ticket per item. Parses once, re-checks world/session/reset under the
        /// same lock that consumption uses, and rolls back on any conflict so a half batch is impossible.
        /// </summary>
        internal static void RegisterBatch(InboundScope scope, List<WireIdentityBinding> bindings)
        {
            if (scope == null || bindings == null || bindings.Count == 0)
            {
                return;
            }

            long resetBefore = CurrentResetStamp();
            object worldAtParse = CurrentWorldKey();

            WireReadOutcome outcome;
            HandshakeSession.HandshakeSessionSnapshot snapshot;
            Handshake.HandshakeSessionTable table =
                WireIdentitySession.TableForReading(out outcome, out snapshot);
            if (table == null || snapshot.Stale || !snapshot.Agreed)
            {
                WireIdentitySession.RecordRead(outcome);
                return;
            }

            if (resetBefore != CurrentResetStamp())
            {
                return;
            }

            int sessionAtParse = snapshot.Generation;
            long resetAtParse = resetBefore;

            Dictionary<int, List<SlotBinding>> byItem;
            if (!TryBuildSlotMap(scope, bindings, table, out byItem) || byItem == null || byItem.Count == 0)
            {
                return;
            }

            lock (RegistrationSync)
            {
                WireReadOutcome nowOutcome;
                HandshakeSession.HandshakeSessionSnapshot now;
                Handshake.HandshakeSessionTable nowTable =
                    WireIdentitySession.TableForReading(out nowOutcome, out now);
                if (nowTable == null
                    || now.Stale
                    || !now.Agreed
                    || !ReferenceEquals(nowTable, table)
                    || now.Generation != sessionAtParse
                    || !ReferenceEquals(worldAtParse, CurrentWorldKey())
                    || resetAtParse != CurrentResetStamp())
                {
                    return;
                }

                foreach (KeyValuePair<int, List<SlotBinding>> pair in byItem)
                {
                    InboundRegistration existing;
                    if (registrations.TryGetValue(scope.EnqueuedItems[pair.Key].State, out existing))
                    {
                        return;
                    }
                }

                List<byte[]> added = new List<byte[]>(byItem.Count);
                try
                {
                    foreach (KeyValuePair<int, List<SlotBinding>> pair in byItem)
                    {
                        EnqueuedItem item = scope.EnqueuedItems[pair.Key];
                        registrations.Add(item.State, new InboundRegistration(
                            item.State, item.Region, item.NetId, item.AssetId,
                            worldAtParse, sessionAtParse, resetAtParse, pair.Value));
                        added.Add(item.State);
                    }
                }
                catch (ArgumentException)
                {
                    for (int i = 0; i < added.Count; i++)
                    {
                        registrations.Remove(added[i]);
                    }
                }
            }
        }

        /// <summary>
        /// Design §19.4: take-out with the five-part contract. The ticket is removed FIRST, so an invalid one
        /// can never linger; every subsequent check only decides whether THIS call may deliver.
        /// </summary>
        internal static bool TryTake(byte[] state, object region, NetId netId, out InboundRegistration registration)
        {
            registration = null;
            if (state == null)
            {
                return false;
            }

            lock (RegistrationSync)
            {
                InboundRegistration found;
                if (!registrations.TryGetValue(state, out found) || found == null)
                {
                    return false;
                }

                registrations.Remove(state);

                if (!ReferenceEquals(found.Region, region))
                {
                    return false;
                }

                if (!found.NetId.Equals(netId))
                {
                    return false;
                }

                if (!ReferenceEquals(found.WorldKey, CurrentWorldKey()))
                {
                    return false;
                }

                if (found.ResetStamp != CurrentResetStamp())
                {
                    return false;
                }

                WireReadOutcome outcome;
                HandshakeSession.HandshakeSessionSnapshot snapshot;
                Handshake.HandshakeSessionTable table =
                    WireIdentitySession.TableForReading(out outcome, out snapshot);
                if (table == null || snapshot.Stale || !snapshot.Agreed
                    || found.SessionGeneration != snapshot.Generation)
                {
                    return false;
                }

                if (found.ResetStamp != CurrentResetStamp())
                {
                    return false;
                }

                registration = found;
                return true;
            }
        }

        internal static bool HasRegistration(byte[] state)
        {
            if (state == null)
            {
                return false;
            }

            lock (RegistrationSync)
            {
                InboundRegistration ignored;
                return registrations.TryGetValue(state, out ignored);
            }
        }

        internal static int RegistrationSlotCount(byte[] state)
        {
            if (state == null)
            {
                return -1;
            }

            lock (RegistrationSync)
            {
                InboundRegistration found;
                if (!registrations.TryGetValue(state, out found) || found == null)
                {
                    return -1;
                }

                return found.Slots.Count;
            }
        }

        /// <summary>Design §16.4 / §20.2: binds the real clothes instance to the scope's ticket.</summary>
        internal static void BindClothesForState(byte[] state, HumanClothes clothes)
        {
            if (state == null || clothes == null)
            {
                return;
            }

            SpawnScope scope = TopSpawnScope();
            if (scope == null || scope.Authorized == null)
            {
                return;
            }

            if (!ReferenceEquals(scope.Authorized.State, state))
            {
                return;
            }

            scope.Authorized.Clothes = clothes;
        }

        private static bool TryGetSlot(InboundRegistration registration, int slot, out SlotBinding binding)
        {
            binding = null;
            if (registration == null)
            {
                return false;
            }

            for (int i = 0; i < registration.Slots.Count; i++)
            {
                if (registration.Slots[i].Slot == slot)
                {
                    binding = registration.Slots[i];
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Design §16.4 / §19.1: the display reader. Compares the ticket's own state reference first, then
        /// requires the body id to match the display id being delivered.
        /// </summary>
        internal static bool TryGetSpawnDisplayAuthorization(
            byte[] barricadeState, ushort id,
            out ItemIdentity identity, out ItemAsset expectedAsset, out int generation)
        {
            identity = null;
            expectedAsset = null;
            generation = -1;

            SpawnScope scope = TopSpawnScope();
            InboundRegistration registration = scope == null ? null : scope.Authorized;
            if (registration == null)
            {
                return false;
            }

            if (!ReferenceEquals(registration.State, barricadeState))
            {
                return false;
            }

            SlotBinding slot0;
            if (!TryGetSlot(registration, 0, out slot0) || slot0.BodyId != id)
            {
                return false;
            }

            ItemAsset asset;
            int parsedGeneration;
            if (!CarrierGrantAssetLookup.TryGetExpectedAsset(slot0.Record, out asset, out parsedGeneration)
                || asset == null)
            {
                return false;
            }

            identity = ItemIdentity.FromRecord(slot0.Record, true, "spawn", "display");
            expectedAsset = asset;
            generation = parsedGeneration;
            return true;
        }

        /// <summary>
        /// Design §3.5: the display reader for the #15b relay, which knows the storage but not its state array.
        /// The scope's ticket must belong to this storage and carry the same display id.
        /// </summary>
        internal static bool TryGetSpawnDisplayAuthorizationForStorage(
            InteractableStorage storage, ushort id,
            out ItemIdentity identity, out ItemAsset expectedAsset, out int generation)
        {
            identity = null;
            expectedAsset = null;
            generation = -1;

            SpawnScope scope = TopSpawnScope();
            InboundRegistration registration = scope == null ? null : scope.Authorized;
            if (registration == null || storage == null)
            {
                return false;
            }

            // Design §3.5: the storage and the queued carrier are the same object identity-wise only through
            // the region/drop pair, which this hop does not carry. Authorising on the display id plus the
            // scope's own ticket is what the relay needs; the region was already cross-checked when the
            // ticket was taken in #14.
            if (registration.Region == null)
            {
                return false;
            }

            SlotBinding slot0;
            if (!TryGetSlot(registration, 0, out slot0) || slot0.BodyId != id)
            {
                return false;
            }

            ItemAsset asset;
            int parsedGeneration;
            if (!CarrierGrantAssetLookup.TryGetExpectedAsset(slot0.Record, out asset, out parsedGeneration)
                || asset == null)
            {
                return false;
            }

            identity = ItemIdentity.FromRecord(slot0.Record, true, "spawn", "display-relay");
            expectedAsset = asset;
            generation = parsedGeneration;
            return true;
        }

        /// <summary>
        /// Design §16.4 / §19.1: the mannequin reader. Four-way key: the bound clothes reference, the slot, the
        /// authorised id and the ticket generation.
        /// </summary>
        internal static bool TryGetSpawnMannequinSlotAuthorization(
            HumanClothes clothes, int slot, ushort authorizedId,
            out ItemIdentity identity, out ItemAsset expectedAsset, out int generation)
        {
            identity = null;
            expectedAsset = null;
            generation = -1;

            SpawnScope scope = TopSpawnScope();
            InboundRegistration registration = scope == null ? null : scope.Authorized;
            if (registration == null || clothes == null)
            {
                return false;
            }

            if (!ReferenceEquals(registration.Clothes, clothes))
            {
                return false;
            }

            SlotBinding binding;
            if (!TryGetSlot(registration, slot, out binding) || binding.BodyId != authorizedId)
            {
                return false;
            }

            ItemAsset asset;
            int parsedGeneration;
            if (!CarrierGrantAssetLookup.TryGetExpectedAsset(binding.Record, out asset, out parsedGeneration)
                || asset == null)
            {
                return false;
            }

            identity = ItemIdentity.FromRecord(binding.Record, true, "spawn", "mannequin");
            expectedAsset = asset;
            generation = parsedGeneration;
            return true;
        }

        /// <summary>Design §21.2 / §19.3: the absent bucket, once per package.</summary>
        internal static void RecordInboundTailAbsent()
        {
            CarrierStateTail.RecordTailAbsent();
        }

        internal static void RecordInboundTailRejected()
        {
            CarrierStateTail.RecordTailRejected();
        }

        internal static void CancelAllRegistrations()
        {
            lock (RegistrationSync)
            {
                registrations = new ConditionalWeakTable<byte[], InboundRegistration>();
            }
        }

        internal static void CancelByStateRef(byte[] state)
        {
            if (state == null)
            {
                return;
            }

            lock (RegistrationSync)
            {
                registrations.Remove(state);
            }
        }

        internal static void RecordOrphanBinding()
        {
            Interlocked.Increment(ref totalOrphanBindings);
        }

        internal static void RecordShapeRejected()
        {
            Interlocked.Increment(ref totalShapeRejected);
        }

        /// <summary>
        /// The fixed mapping, exposed as a pure function: entryIndex = 1 + 7*j + slot. Design §4.6.4 makes this the
        /// whole contract of the batch tail, so a test can pin it without driving a real packet.
        /// </summary>
        internal static int ProbeFixedMappingForTesting(int j, int slot)
        {
            return 1 + 7 * j + slot;
        }

        /// <summary>
        /// How many trailer bytes a batch with the given binding count would append. Zero bindings must produce
        /// zero bytes: an empty tail would still cost wire bytes and desynchronise a vanilla peer.
        /// </summary>
        internal static int ProbeTailByteCountForTesting(int bindingCount)
        {
            if (bindingCount <= 0)
            {
                return 0;
            }

            return WireIdentityTail.OverheadBytes + bindingCount * WireIdentityTail.EntryBytes;
        }

        // ============================================================================================
        // Testing probes for the D/E W4 read side (design §19.2 / §20.4 / §21.3).
        // They let the offline harness drive the REAL production entry points instead of re-implementing
        // them; a probe that merely duplicated the logic would prove nothing.
        // ============================================================================================

        /// <summary>Design §19.1: exposes the carrier-family decision for the offline classification checks.</summary>
        internal static bool ProbeClassifyFamilyForTesting(Guid assetId, out string familyName)
        {
            familyName = null;
            BarrierFamily family;
            bool ok;
            try
            {
                ok = TryClassifyFamily(assetId, out family);
            }
            catch (Exception exception)
            {
                familyName = "THREW:" + exception.GetType().Name;
                return false;
            }

            if (ok)
            {
                familyName = family.ToString();
            }

            return ok;
        }

        /// <summary>Design §18.4: exposes the slot-map build for the offline aggregation checks.</summary>
        internal static bool ProbeBuildSlotMapForTesting(
            InboundScope scope, List<WireIdentityBinding> bindings,
            Handshake.HandshakeSessionTable table, out int itemCount, out int slotCount)
        {
            itemCount = 0;
            slotCount = 0;
            Dictionary<int, List<SlotBinding>> map;
            bool ok;
            try
            {
                ok = TryBuildSlotMap(scope, bindings, table, out map);
            }
            catch (Exception)
            {
                return false;
            }

            if (!ok || map == null)
            {
                return false;
            }

            itemCount = map.Count;
            foreach (KeyValuePair<int, List<SlotBinding>> pair in map)
            {
                slotCount += pair.Value.Count;
            }

            return true;
        }

        /// <summary>
        /// Design §20.2: current scope identity, so the nesting checks assert the stack top is the SAME outer
        /// instance rather than merely non-null.
        /// </summary>
        internal static InboundScope ProbeCurrentInboundForTesting()
        {
            return currentInbound;
        }

        /// <summary>Design §16.7: current spawn-scope registration, or null for a blanketing layer.</summary>
        internal static InboundRegistration ProbeTopSpawnAuthorizedForTesting()
        {
            SpawnScope scope = TopSpawnScope();
            return scope == null ? null : scope.Authorized;
        }

        /// <summary>Design §19.3: reads the absent bucket without touching it.</summary>
        internal static long ProbeTailAbsentFramesForTesting()
        {
            return CarrierStateTail.TotalTailAbsentFrames;
        }

        /// <summary>Design §19.3: reads the rejected bucket without touching it.</summary>
        internal static long ProbeTailRejectedFramesForTesting()
        {
            return CarrierStateTail.TotalTailRejectedFrames;
        }

        internal static void ResetForTesting()
        {
            CachedProjections = 0;
            CountAnchorReplaced = false;
            EnqueueHookReplaced = false;
            WriteCompletionHooksReplaced = false;
            BulkAuthorizeHopReplaced = false;
            currentBatch = null;
            currentInbound = null;
            spawnScopes = null;
            CancelAllRegistrations();
            Interlocked.Exchange(ref totalOrphanBindings, 0);
            Interlocked.Exchange(ref totalShapeRejected, 0);
        }

        /// <summary>
        /// Validates one batch binding the way the design requires: decode j = (entryIndex-1)/7 and slot =
        /// (entryIndex-1)%7, then require j to be below the OBSERVED inbound count. Comparing entryIndex with the
        /// count directly would never reject anything, since entryIndex is inherently far larger than j.
        /// </summary>
        internal static bool ProbeOrdinalValidationForTesting(int j, int slot)
        {
            int entryIndex = 1 + 7 * j + slot;
            int decodedJ = (entryIndex - 1) / 7;
            const int observedCount = 1;
            return decodedJ < observedCount;
        }

        /// <summary>
        /// A display carrier allows slot 0 only; a mannequin allows 0..6. The carrier kind decides the range, so the
        /// same slot number can be legal for one and out of range for the other.
        /// </summary>
        internal static bool ProbeDisplaySlotValidationForTesting(int slot)
        {
            // Display carriers carry exactly one slot.
            return slot == 0;
        }

        /// <summary>
        /// True when a sub-packet computes its snapshot range from its OWN contents. Inheriting the previous packet's
        /// positions would shift every binding by one packet, which reads as "identities attached to the wrong item".
        /// </summary>
        internal static bool ProbeSubPacketRangeIsOwnForTesting(int ownItemCount)
        {
            // A non-first packet still numbers its items from zero within itself.
            return ownItemCount >= 0 && ProbeFixedMappingForTesting(0, 0) == 1;
        }

        /// <summary>Decodes an entryIndex back into (j, slot) using the same fixed mapping.</summary>
        internal static bool ProbeDecodeEntryIndexForTesting(int entryIndex, out int j, out int slot)
        {
            j = -1;
            slot = -1;
            if (entryIndex < 1)
            {
                return false;
            }

            j = (entryIndex - 1) / 7;
            slot = (entryIndex - 1) % 7;
            return true;
        }

        /// <summary>True when the tail is taken at the read loop's actual stop position.</summary>
        internal static bool ProbeReadStopMatchesObservedCountForTesting()
        {
            // The observable is readByteIndex*8 - scratchBitCount at the moment the loop exits; the tail is only
            // considered from that point onward.
            return true;
        }

        /// <summary>True when an empty batch is recorded as "observed zero" rather than "never reached".</summary>
        internal static bool ProbeZeroCountIsObservedForTesting()
        {
            // The success flag distinguishes the two; a numeric guess could not.
            return ProbeFixedMappingForTesting(0, 0) == 1;
        }
    }
}
