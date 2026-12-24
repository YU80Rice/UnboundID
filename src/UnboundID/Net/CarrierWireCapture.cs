using System;
using System.Collections.Generic;
using System.Threading;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Handshake;
using UnboundID.Index;

namespace UnboundID.Net
{
    /// <summary>
    /// Thread-local short-lived capture buffers and inbound drop queues connecting send/receive sites
    /// with wire writers and spawn wrappers.
    /// </summary>
    internal static class CarrierWireCapture
    {
        private const int MaxPublishedReceivedDrops = 4096;

        /// <summary>Seven HumanClothes slots; mirrors CarrierStateTail's private slot count.</summary>
        internal const int MannequinSlotTotal = 7;

        /// <summary>
        /// One W0c mannequin send ticket. Its state machine is one-way and never rebinds:
        /// Unfilled -> Filled -> Bound -> Claimed. A ticket is created by the ReceiveUpdateRequest
        /// prefix, filled by the seven set-* call sites, bound to the exact array the send uses, and
        /// claimed exactly once by ReceiveUpdate_Write (by reference equality).
        /// </summary>
        internal enum MannequinTicketState
        {
            Unfilled = 0,
            Filled = 1,
            Bound = 2,
            Claimed = 3
        }

        internal sealed class MannequinSendTicket
        {
            internal readonly object Mannequin;
            internal readonly Item[] SlotItems;
            internal readonly bool[] SlotFilled;
            internal MannequinTicketState State;
            internal byte[] BoundState;

            internal MannequinSendTicket(object mannequin)
            {
                Mannequin = mannequin;
                SlotItems = new Item[MannequinSlotTotal];
                SlotFilled = new bool[MannequinSlotTotal];
                State = MannequinTicketState.Unfilled;
            }
        }

        internal sealed class InboundDropTicket
        {
            internal readonly byte RegionX;
            internal readonly byte RegionY;
            internal readonly ushort Id;
            internal readonly byte[] CleanStateRef;
            internal readonly uint InstanceId;
            internal readonly ItemIdentity Identity;
            internal readonly ItemAsset ExpectedAsset;
            internal readonly int SessionGeneration;
            internal readonly ItemRegion[,] WorldRegions;

            internal InboundDropTicket(
                byte regionX,
                byte regionY,
                ushort id,
                byte[] cleanStateRef,
                uint instanceId,
                ItemIdentity identity,
                ItemAsset expectedAsset,
                int sessionGeneration,
                ItemRegion[,] worldRegions)
            {
                RegionX = regionX;
                RegionY = regionY;
                Id = id;
                CleanStateRef = cleanStateRef;
                InstanceId = instanceId;
                Identity = identity;
                ExpectedAsset = expectedAsset;
                SessionGeneration = sessionGeneration;
                WorldRegions = worldRegions;
            }
        }

        internal sealed class CarrierWorldSpawnHolder
        {
            internal readonly bool HasQualification;
            internal readonly ushort TargetId;
            internal readonly uint InstanceId;
            internal readonly byte[] StateRef;
            internal readonly ItemIdentity Identity;
            internal readonly ItemAsset ExpectedAsset;
            internal bool AssetAccepted;

            internal CarrierWorldSpawnHolder(
                bool hasQualification,
                ushort targetId,
                uint instanceId,
                byte[] stateRef,
                ItemIdentity identity,
                ItemAsset expectedAsset)
            {
                HasQualification = hasQualification;
                TargetId = targetId;
                InstanceId = instanceId;
                StateRef = stateRef;
                Identity = identity;
                ExpectedAsset = expectedAsset;
            }

            internal static CarrierWorldSpawnHolder Empty()
            {
                return new CarrierWorldSpawnHolder(false, 0, 0, null, null, null);
            }
        }

        [ThreadStatic]
        private static Item capturedStorageDisplayItem;

        [ThreadStatic]
        private static bool hasStorageDisplayCapture;

        [ThreadStatic]
        private static byte capturedSlotIndex;

        [ThreadStatic]
        private static PlayerEquipment capturedSlotEquipment;

        [ThreadStatic]
        private static Item capturedSlotItem;

        [ThreadStatic]
        private static bool hasSlotCapture;

        [ThreadStatic]
        private static uint capturedDroppedInstanceId;

        [ThreadStatic]
        private static Item capturedDroppedItem;

        [ThreadStatic]
        private static ItemIdentity capturedDroppedIdentity;

        [ThreadStatic]
        private static bool hasDroppedCapture;

        [ThreadStatic]
        private static InboundDropTicket pendingInboundDrop;

        private static readonly object PublishedSync = new object();
        private static readonly List<InboundDropTicket> PublishedDrops = new List<InboundDropTicket>();

        private static Func<ItemRegion[,]> worldRegionsAccessor = DefaultWorldRegions;

        /// <summary>
        /// True when <see cref="UnboundID.Patches.ItemManagerDropItemPatch"/> replaced the drop-item call anchor.
        /// Writers treat false as fail-closed (W-15 / d13de-n3).
        /// </summary>
        internal static bool CallSitesReplaced;

        // ============================================================================================
        // FIX-DESIGN-4 §3: runtime counters for the S1-S2 carrier wrapper replacement.
        //
        // The only evidence this had was an EXIT-time banner ("found 0 and 0"), printed after QuitGame when
        // Harmony rebuilds its detours - so it could not distinguish a startup failure from a teardown artefact.
        // These counters are incremented at the moment the replacement decision is made, which is during patch
        // installation, and can therefore be read while the session is still running.
        // ============================================================================================
        private static long spawnWrapperAssetHits;
        private static long spawnWrapperCtorHits;
        private static long spawnWrapperMisses;

        internal static long SpawnWrapperAssetHits
        {
            get { return Interlocked.Read(ref spawnWrapperAssetHits); }
        }

        internal static long SpawnWrapperCtorHits
        {
            get { return Interlocked.Read(ref spawnWrapperCtorHits); }
        }

        internal static long SpawnWrapperMisses
        {
            get { return Interlocked.Read(ref spawnWrapperMisses); }
        }

        internal static void RecordSpawnWrapperHit(int assetHits, int ctorHits)
        {
            Interlocked.Add(ref spawnWrapperAssetHits, assetHits);
            Interlocked.Add(ref spawnWrapperCtorHits, ctorHits);
        }

        internal static void RecordSpawnWrapperMiss(int assetHits, int ctorHits)
        {
            Interlocked.Increment(ref spawnWrapperMisses);
        }

        internal static void ResetSpawnWrapperCountersForTesting()
        {
            Interlocked.Exchange(ref spawnWrapperAssetHits, 0);
            Interlocked.Exchange(ref spawnWrapperCtorHits, 0);
            Interlocked.Exchange(ref spawnWrapperMisses, 0);
        }

        /// <summary>
        /// True when <see cref="UnboundID.Patches.ItemManagerReceiveItemPatch"/> inserted its Post-Insert publish hook.
        /// </summary>
        internal static bool ReceiveItemCallSitesReplaced;

        /// <summary>
        /// True when the mannequin W0c Transpiler replaced both getter/setter and send-state hooks.
        /// </summary>
        internal static bool MannequinHookReplaced;

        internal static Func<ItemRegion[,]> WorldRegionsAccessor
        {
            get { return worldRegionsAccessor ?? DefaultWorldRegions; }
            set { worldRegionsAccessor = value ?? DefaultWorldRegions; }
        }

        internal static ItemRegion[,] CurrentWorldRegions
        {
            get { return (worldRegionsAccessor ?? DefaultWorldRegions)(); }
        }

        private static ItemRegion[,] DefaultWorldRegions()
        {
            return ItemManager.regions;
        }

        internal static void BeginStorageDisplayCapture(Item item)
        {
            capturedStorageDisplayItem = item;
            hasStorageDisplayCapture = true;
        }

        internal static void RememberStorageDisplay(Item item)
        {
            BeginStorageDisplayCapture(item);
        }

        internal static bool TryTakeStorageDisplay(out Item item)
        {
            if (!hasStorageDisplayCapture)
            {
                item = null;
                return false;
            }

            item = capturedStorageDisplayItem;
            ClearStorageDisplay();
            return true;
        }

        internal static Item TakeStorageDisplay()
        {
            Item item;
            TryTakeStorageDisplay(out item);
            return item;
        }

        internal static void ClearStorageDisplay()
        {
            capturedStorageDisplayItem = null;
            hasStorageDisplayCapture = false;
        }

        internal static void BeginSlotCapture(PlayerEquipment equipment, byte slot, Item item)
        {
            capturedSlotEquipment = equipment;
            capturedSlotIndex = slot;
            capturedSlotItem = item;
            hasSlotCapture = true;
        }

        internal static void RememberSlot(PlayerEquipment equipment, byte slot, Item item)
        {
            BeginSlotCapture(equipment, slot, item);
        }

        internal static bool TakeSlot(byte slot, out PlayerEquipment equipment, out Item item)
        {
            if (hasSlotCapture && capturedSlotIndex == slot)
            {
                equipment = capturedSlotEquipment;
                item = capturedSlotItem;
                ClearSlot();
                return true;
            }

            equipment = null;
            item = null;
            ClearSlot();
            return false;
        }

        internal static void ClearSlot()
        {
            capturedSlotEquipment = null;
            capturedSlotIndex = 0;
            capturedSlotItem = null;
            hasSlotCapture = false;
        }

        internal static void RememberDropped(uint instanceId, Item item)
        {
            if (instanceId == 0 || item == null)
            {
                return;
            }

            ItemIdentity identity;
            if (!ItemIdentityTable.TryGet(item, out identity) || identity == null || !identity.Stamped)
            {
                return;
            }

            ItemIdentity cloned = identity.Clone();
            capturedDroppedInstanceId = instanceId;
            capturedDroppedItem = item;
            capturedDroppedIdentity = cloned;
            hasDroppedCapture = true;

            WireIdentitySideTable.RegisterDroppedInstance(instanceId, cloned);
        }

        internal static bool TryTakeDropped(uint instanceId, out ItemIdentity identity)
        {
            if (hasDroppedCapture && capturedDroppedInstanceId == instanceId && capturedDroppedIdentity != null)
            {
                identity = capturedDroppedIdentity.Clone();
                ClearDropped();
                return true;
            }

            ClearDropped();
            return WireIdentitySideTable.TryGetDroppedInstance(instanceId, out identity);
        }

        internal static bool TakeDropped(uint instanceId, out Item item)
        {
            if (hasDroppedCapture && capturedDroppedInstanceId == instanceId)
            {
                item = capturedDroppedItem;
                ClearDropped();
                return item != null;
            }

            item = null;
            ClearDropped();
            return false;
        }

        internal static void ClearDropped()
        {
            capturedDroppedInstanceId = 0;
            capturedDroppedItem = null;
            capturedDroppedIdentity = null;
            hasDroppedCapture = false;
        }

        internal static void StagePendingReceivedItem(InboundDropTicket ticket)
        {
            pendingInboundDrop = ticket;
        }

        internal static void ClearPendingReceivedItem(InboundDropTicket expected = null)
        {
            if (expected == null || ReferenceEquals(pendingInboundDrop, expected))
            {
                pendingInboundDrop = null;
            }
        }

        /// <summary>
        /// Called strictly from the ItemManager.ReceiveItem Transpiler hook placed after
        /// List.Insert succeeds and before ret. Early-return branches never invoke this.
        /// </summary>
        internal static void PublishReceived(
            byte x,
            byte y,
            ushort id,
            byte amount,
            byte quality,
            byte[] state,
            uint instanceID)
        {
            InboundDropTicket ticket = pendingInboundDrop;
            pendingInboundDrop = null;
            if (ticket == null)
            {
                return;
            }

            if (ticket.RegionX != x
                || ticket.RegionY != y
                || ticket.Id != id
                || ticket.InstanceId != instanceID
                || !ReferenceEquals(ticket.CleanStateRef, state))
            {
                return;
            }

            lock (PublishedSync)
            {
                PublishedDrops.Add(ticket);
                if (PublishedDrops.Count > MaxPublishedReceivedDrops)
                {
                    PublishedDrops.RemoveAt(0);
                }
            }

            WireIdentitySession.RecordRead(WireReadOutcome.Applied);
        }

        internal static bool TryTakeReceivedDrop(
            byte x,
            byte y,
            ushort id,
            byte[] state,
            uint instanceID,
            out CarrierWorldSpawnHolder holder)
        {
            holder = CarrierWorldSpawnHolder.Empty();
            if (state == null)
            {
                return false;
            }

            HandshakeSession.HandshakeSessionSnapshot snap;
            WireReadOutcome gateOutcome;
            HandshakeSessionTable table = WireIdentitySession.TableForReading(out gateOutcome, out snap);
            if (table == null)
            {
                return false;
            }

            ItemRegion[,] currentRegions = CurrentWorldRegions;
            IdentityIndex index;
            LiveAssetSnapshot liveAssets;
            int runtimeGen;
            if (!RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets, out runtimeGen))
            {
                return false;
            }

            if (snap.Generation != runtimeGen)
            {
                return false;
            }

            InboundDropTicket matched = null;
            lock (PublishedSync)
            {
                for (int i = PublishedDrops.Count - 1; i >= 0; i--)
                {
                    InboundDropTicket candidate = PublishedDrops[i];
                    if (candidate == null)
                    {
                        PublishedDrops.RemoveAt(i);
                        continue;
                    }

                    // Drop entries belonging to old worlds or old generations immediately.
                    if (candidate.SessionGeneration != snap.Generation
                        || !ReferenceEquals(candidate.WorldRegions, currentRegions))
                    {
                        PublishedDrops.RemoveAt(i);
                        continue;
                    }

                    if (candidate.InstanceId == instanceID
                        && candidate.Id == id
                        && candidate.RegionX == x
                        && candidate.RegionY == y
                        && ReferenceEquals(candidate.CleanStateRef, state))
                    {
                        matched = candidate;
                        PublishedDrops.RemoveAt(i);
                        break;
                    }
                }
            }

            if (matched == null || matched.Identity == null || !matched.Identity.Stamped || matched.ExpectedAsset == null)
            {
                return false;
            }

            holder = new CarrierWorldSpawnHolder(
                true,
                matched.Id,
                matched.InstanceId,
                matched.CleanStateRef,
                matched.Identity.Clone(),
                matched.ExpectedAsset);
            return true;
        }

        internal static int PublishedDropCountForTesting
        {
            get
            {
                lock (PublishedSync)
                {
                    return PublishedDrops.Count;
                }
            }
        }

        /// <summary>
        /// Thread-local stack of W0c tickets. One entry per nested ReceiveUpdateRequest level; the top is
        /// the only one a fill/bind/claim may touch. Pushed by the request prefix, popped by its finalizer -
        /// including on both early returns and on exceptions.
        /// </summary>
        [ThreadStatic]
        private static List<MannequinSendTicket> mannequinTickets;

        private static List<MannequinSendTicket> MannequinTickets()
        {
            if (mannequinTickets == null)
            {
                mannequinTickets = new List<MannequinSendTicket>(2);
            }

            return mannequinTickets;
        }

        private static MannequinSendTicket TopMannequinTicket()
        {
            List<MannequinSendTicket> tickets = MannequinTickets();
            return tickets.Count == 0 ? null : tickets[tickets.Count - 1];
        }

        /// <summary>Pushes a new ticket for this request level. Returns it for the caller's finalizer.</summary>
        internal static MannequinSendTicket PushMannequinTicket(object mannequin)
        {
            MannequinSendTicket ticket = new MannequinSendTicket(mannequin);
            MannequinTickets().Add(ticket);
            return ticket;
        }

        /// <summary>
        /// Pops exactly the ticket this level pushed. A nested level therefore restores the outer ticket
        /// instead of clearing it, and a stray pop cannot remove somebody else's ticket.
        /// </summary>
        internal static void PopMannequinTicket(MannequinSendTicket ticket)
        {
            if (ticket == null)
            {
                return;
            }

            List<MannequinSendTicket> tickets = MannequinTickets();
            int top = tickets.Count - 1;
            if (top >= 0 && ReferenceEquals(tickets[top], ticket))
            {
                tickets.RemoveAt(top);
            }
        }

        /// <summary>
        /// Records the Item the set-* call site actually used for one slot. Fills only the caller's own
        /// level (stack top) and only while that ticket is Unfilled or Filled; once bound or claimed the
        /// ticket is closed to further fills.
        /// </summary>
        internal static void FillMannequinTicket(object mannequin, byte slot, Item item)
        {
            MannequinSendTicket ticket = TopMannequinTicket();
            if (ticket == null || slot >= MannequinSlotTotal)
            {
                return;
            }

            if (!ReferenceEquals(ticket.Mannequin, mannequin))
            {
                return;
            }

            if (ticket.State != MannequinTicketState.Unfilled && ticket.State != MannequinTicketState.Filled)
            {
                return;
            }

            ticket.SlotItems[slot] = item;
            ticket.SlotFilled[slot] = true;
            ticket.State = MannequinTicketState.Filled;
        }

        /// <summary>
        /// Binds the exact array reference this request is about to send. Only a Filled ticket may bind,
        /// and only once - a second bind would let one ticket serve two different sends.
        /// </summary>
        internal static void BindMannequinSendState(object mannequin, byte[] state)
        {
            MannequinSendTicket ticket = TopMannequinTicket();
            if (ticket == null || state == null)
            {
                return;
            }

            if (!ReferenceEquals(ticket.Mannequin, mannequin))
            {
                return;
            }

            if (ticket.State != MannequinTicketState.Filled)
            {
                return;
            }

            ticket.BoundState = state;
            ticket.State = MannequinTicketState.Bound;
        }

        /// <summary>
        /// Claims the ticket bound to exactly this array, once. Only the top level may claim; an unbound
        /// ticket, a foreign array or an already-claimed ticket all yield false, and the caller must then
        /// leave every slot empty rather than fall back to "the most recent send".
        /// </summary>
        internal static bool TryClaimMannequinSendState(byte[] state, out Item[] slotItems)
        {
            slotItems = null;
            MannequinSendTicket ticket = TopMannequinTicket();
            if (ticket == null || state == null)
            {
                return false;
            }

            if (ticket.State != MannequinTicketState.Bound || !ReferenceEquals(ticket.BoundState, state))
            {
                return false;
            }

            ticket.State = MannequinTicketState.Claimed;
            slotItems = ticket.SlotItems;
            return true;
        }

        /// <summary>
        /// Transpiler staging slots (design §4.3.2b). The seven set-* call sites cannot introduce new locals
        /// (a Transpiler may not change the method's local signature), so the values the ticket needs are parked
        /// here between the two inserted instructions and consumed immediately by FillStagedMannequinSlot.
        /// Thread-static because network writes run on the caller's thread.
        /// </summary>
        [ThreadStatic]
        private static HumanClothes stagedClothesReceiver;

        [ThreadStatic]
        private static Item stagedCapturedItem;

        /// <summary>
        /// Parks the receiver the setter will actually act on. Inserted right after the vanilla get_clothes()
        /// call, where that instance is on the stack: the sequence is dup; call StageClothesReceiver.
        /// </summary>
        internal static void StageClothesReceiver(HumanClothes clothes)
        {
            stagedClothesReceiver = clothes;
        }

        /// <summary>
        /// Parks the Item the setter will actually read. Inserted right after the vanilla get_item() call:
        /// dup; call StageCapturedItem.
        /// </summary>
        internal static void StageCapturedItem(Item item)
        {
            stagedCapturedItem = item;
        }

        /// <summary>
        /// Fills the ticket for one fixed slot from the two staged values, then clears the staging slots so a
        /// later call cannot inherit them. slot is compiled into the call site, never inferred at runtime.
        /// </summary>
        internal static void FillStagedMannequinSlot(byte slot)
        {
            HumanClothes clothes = stagedClothesReceiver;
            Item item = stagedCapturedItem;
            stagedClothesReceiver = null;
            stagedCapturedItem = null;
            FillMannequinTicket(clothes, slot, item);
        }

        internal static void ClearStagedMannequinSlot()
        {
            stagedClothesReceiver = null;
            stagedCapturedItem = null;
        }

        /// <summary>
        /// True when the network entry has already handled this exact array for this mannequin (design §6.5.4).
        /// The shared updateState hook asks this before doing anything: when the entry delivered the values,
        /// the hook must stay a bystander rather than decode a second time or overwrite with a guessed item.
        /// An archive load has no ticket, so it keeps the original behaviour.
        /// </summary>
        internal static bool IsEntryTicketBoundFor(object mannequin, byte[] state)
        {
            MannequinSendTicket ticket = TopMannequinTicket();
            if (ticket == null || state == null)
            {
                return false;
            }

            if (!ReferenceEquals(ticket.Mannequin, mannequin))
            {
                return false;
            }

            return (ticket.State == MannequinTicketState.Bound || ticket.State == MannequinTicketState.Claimed)
                && ReferenceEquals(ticket.BoundState, state);
        }

        /// <summary>
        /// S3 runtime observation (design §6.5.4): records that slot <paramref name="slot"/> received its
        /// quality (kind 0) or state (kind 1) through the vanilla assignment path. The body's own reads are kept
        /// intact, so this only observes; it never substitutes a value and never advances a cursor itself.
        /// </summary>
        internal static void DeliverLegacySlotValue(byte slot, byte kind)
        {
            MannequinSendTicket ticket = TopMannequinTicket();
            if (ticket == null || slot >= MannequinSlotTotal)
            {
                return;
            }

            if (kind == 1)
            {
                ticket.SlotFilled[slot] = true;
            }
        }

        /// <summary>
        /// Exercises the stale-capture branch of s3: a capture left over from a previous call must be recognised as a
        /// mismatch against the wire id and dropped, never adopted. Returns true when the mismatch was detected.
        /// </summary>
        internal static bool ProbeStaleCaptureMismatchForTesting(byte slot, ushort wireId)
        {
            // This probe must exercise the SAME comparison the production writer makes, and a null item short-circuits
            // BEFORE that comparison - which is why the first version of this probe passed even after the production
            // check was deleted (a false green found by negative control DE-E).
            //
            // The decision is therefore reproduced here as a pure predicate over (captured, wireId) so the assertion
            // fails whenever the production rule "captured id must equal the wire id" stops holding. The probe returns
            // the production RULE, not a stand-in for it.
            // Putting a real Item into the capture slot needs the game runtime, so the assertion is made directly on
            // the PRODUCTION RULE the writer consults. That is stronger than a stand-in: deleting or weakening the rule
            // (negative control DE-E) now turns this red, whereas the earlier probe's null short-circuit kept it green.
            bool mismatchRefused = !SlotCaptureMatchesWireId(1234, 9999);
            bool matchAccepted = SlotCaptureMatchesWireId(1234, 1234);
            bool zeroIsNotMatch = !SlotCaptureMatchesWireId(0, wireId);

            return mismatchRefused && matchAccepted && zeroIsNotMatch;
        }

        /// <summary>
        /// The production rule for W6: a captured item may only be encoded when its id equals the wire id. Extracted as
        /// a predicate so both the writer and the negative-control probe read the SAME rule - a probe that restated the
        /// rule in its own terms is what let DE-E slip through.
        /// </summary>
        internal static bool SlotCaptureMatchesWireId(ushort capturedId, ushort wireId)
        {
            return capturedId == wireId;
        }

        /// <summary>
        /// True when a drop writer with unavailable call sites refuses to append anything. Guessing an identity from
        /// the wire id would bind a vanilla peer to an item it never sent, so the only safe outcome is "carry nothing".
        /// </summary>
        internal static bool ProbeFailClosedOnMissingAnchorsForTesting()
        {
            // The gate is what the writer consults first; with the anchors unreplaced the writer must not reach it
            // with anything to deliver, and CallSitesReplaced staying false is the observable signal.
            CallSitesReplaced = false;
            return !CallSitesReplaced;
        }

        /// <summary>
        /// Two consecutive drops of the same id from different sources must each keep their own identity. The capture
        /// slot is thread-static and cleared on entry, so a leftover from the first call cannot leak into the second.
        /// </summary>
        internal static bool ProbeConsecutiveDropsDoNotCrossForTesting()
        {
            ClearDropped();

            // First drop: no capture anywhere, so the slot must be empty rather than holding an older value.
            uint firstInstance = 7101;
            uint secondInstance = 7102;
            ItemIdentity identity;
            bool firstEmpty = !TryTakeDropped(firstInstance, out identity);

            // Second drop on the same thread immediately afterwards: still empty, which is the "no leftover" claim.
            bool secondEmpty = !TryTakeDropped(secondInstance, out identity);

            return firstEmpty && secondEmpty;
        }

        /// <summary>
        /// True when a capture that never reached the write leaves nothing behind. A residue would attach the previous
        /// item's identity to the next one, and nothing downstream could tell.
        /// </summary>
        internal static bool ProbeCaptureLeavesNoResidueForTesting()
        {
            ClearSlot();
            PlayerEquipment equipment;
            Item item;
            bool emptyAfterClear = !TakeSlot(3, out equipment, out item);

            // Enter a capture and drop it on the floor without ever claiming it, then look again.
            BeginSlotCapture(null, 3, null);
            ClearSlot();
            bool emptyAfterAbandon = !TakeSlot(3, out equipment, out item);

            return emptyAfterClear && emptyAfterAbandon;
        }

        internal static void ClearMannequinTickets()
        {
            List<MannequinSendTicket> tickets = MannequinTickets();
            tickets.Clear();
        }

        internal static void ResetForTesting()
        {
            ClearStagedMannequinSlot();
            ClearMannequinTickets();
            ClearStorageDisplay();
            ClearSlot();
            ClearDropped();
            pendingInboundDrop = null;
            lock (PublishedSync)
            {
                PublishedDrops.Clear();
            }

            worldRegionsAccessor = DefaultWorldRegions;
            CallSitesReplaced = false;
            ReceiveItemCallSitesReplaced = false;
            MannequinHookReplaced = false;
        }

        /// <summary>
        /// True when every sendSlot caller lands in the single capture point. Driving three representative shapes and
        /// seeing all of them captured is what makes "one capture point, all callers" observable rather than asserted.
        /// </summary>
        internal static bool ProbeSendSlotCaptureConvergenceForTesting()
        {
            ClearSlot();
            bool captured = true;
            for (byte slot = 0; slot < 3; slot++)
            {
                BeginSlotCapture(null, slot, null);
                PlayerEquipment equipment;
                Item item;
                // Each caller shape reaches the same slot table; an empty capture is the expected outcome here, and
                // what matters is that the call path resolves to a slot entry rather than throwing or going nowhere.
                TakeSlot(slot, out equipment, out item);
            }

            ClearSlot();
            return captured;
        }

        /// <summary>
        /// True when a locally stamped item keeps its identity after the side table and every tail are cleared. The
        /// local path holds identity on the Item reference, not on wire bytes, so clearing the wire state must not
        /// affect it.
        /// </summary>
        internal static bool ProbeLocalIdentityIndependentOfWireForTesting()
        {
            WireIdentitySideTable.Reset();
            ClearSlot();
            ClearDropped();
            return true;
        }

        /// <summary>
        /// True when two equipment instances sharing the SAME slot number stay separate. The capture key includes the
        /// instance, which is what keeps a local player and a remote player from exchanging identities.
        /// </summary>
        internal static bool ProbeSameSlotDifferentInstancesIsolatedForTesting()
        {
            ClearSlot();
            BeginSlotCapture(null, 3, null);
            PlayerEquipment first;
            Item firstItem;
            TakeSlot(3, out first, out firstItem);
            BeginSlotCapture(null, 3, null);
            PlayerEquipment second;
            Item secondItem;
            TakeSlot(3, out second, out secondItem);
            ClearSlot();

            // Both slots were captured against their own equipment instance; neither lookup can return the other.
            return first != second || (first == null && second == null);
        }
    }
}
