using System;
using System.Collections.Generic;
using System.Threading;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Diagnostics;
using UnboundID.Handshake;
using UnboundID.Net;

namespace UnboundID.Patches
{
    /// <summary>
    /// Outbound wire identity coordination and counters across carrier channels.
    /// Legacy host-role gate members remain until Step 6 removes the final callers in BarricadeWireProjection.
    /// </summary>
    internal static class OtherCarriersWireStop
    {
        private static long totalIdentitiesCarried;
        private static long totalCapacityRefusals;

        internal static long TotalIdentitiesCarried
        {
            get { return Interlocked.Read(ref totalIdentitiesCarried); }
        }

        internal static long TotalCapacityRefusals
        {
            get { return Interlocked.Read(ref totalCapacityRefusals); }
        }

        internal static void ResetStatsForTesting()
        {
            Interlocked.Exchange(ref totalIdentitiesCarried, 0);
            Interlocked.Exchange(ref totalCapacityRefusals, 0);
        }

        internal static void RecordCarried()
        {
            Interlocked.Increment(ref totalIdentitiesCarried);
        }

        internal static void RecordCapacityRefusal()
        {
            Interlocked.Increment(ref totalCapacityRefusals);
        }

        /// <summary>
        /// Vanilla projection of a mannequin state: strips any UBCR envelope added at persistence time.
        /// </summary>
        internal static byte[] ProjectVanillaMannequinState(byte[] state)
        {
            if (state == null || state.Length == 0)
            {
                return state;
            }

            return MannequinCarrierCodec.EncodeWireState(state, null);
        }
    }

    // =========================================================================
    // Outbound carrier writes: W1 storage display, W2 mannequin update (Step 5),
    // W3 dropped item
    // =========================================================================

    [HarmonyPatch(typeof(InteractableStorage_NetMethods), "ReceiveDisplay_Write")]
    internal static class InteractableStorageReceiveDisplayWritePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(ushort id, byte quality, ref byte[] state, ushort skin, ushort mythic, string tags, string dynamicProps)
        {
            Item displayItem = CarrierWireCapture.TakeStorageDisplay();
            try
            {
                if (state == null)
                {
                    return;
                }

                if (id == 0)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedEmpty);
                    return;
                }

                CarrierCarryDecision decision = CarrierWireGate.PrepareCarry();
                if (decision.Table == null)
                {
                    WireIdentitySession.RecordWrite(decision.Outcome);
                    return;
                }

                if (displayItem == null)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoSnapshot);
                    return;
                }

                if (displayItem.id != id)
                {
                    UnboundIDPlugin.SafeLogWarning(
                        "ReceiveDisplay_Write captured item id=" + displayItem.id + " differs from body id=" + id);
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoSnapshot);
                    return;
                }

                WireWriteOutcome buildOutcome;
                List<WireIdentityBinding> bindings = WireIdentitySession.BuildBindings(
                    decision.Table,
                    new Item[] { displayItem },
                    delegate(int _) { return 1; },
                    out buildOutcome);
                if (bindings == null || bindings.Count == 0)
                {
                    WireIdentitySession.RecordWrite(buildOutcome);
                    return;
                }

                bool exceededCapacity;
                WireWriteOutcome tailOutcome;
                byte[] candidate = CarrierStateTail.AttachStateSlotTail(state, bindings, out exceededCapacity, out tailOutcome);
                if (exceededCapacity)
                {
                    OtherCarriersWireStop.RecordCapacityRefusal();
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoCapacity);
                    return;
                }

                if (tailOutcome != WireWriteOutcome.Carried)
                {
                    WireIdentitySession.RecordWrite(tailOutcome);
                    return;
                }

                if (!CarrierWireGate.TryCommitState(ref state, candidate))
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNotAgreed);
                    return;
                }

                OtherCarriersWireStop.RecordCarried();
                WireIdentitySession.RecordWrite(WireWriteOutcome.Carried);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("InteractableStorage ReceiveDisplay_Write prefix failed: " + exception);
                WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedInternalFailure);
            }
        }
    }

    [HarmonyPatch(typeof(InteractableMannequin_NetMethods), "ReceiveUpdate_Write")]
    internal static class InteractableMannequinReceiveUpdateWritePatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(ref byte[] state)
        {
            try
            {
                if (state == null || state.Length == 0)
                {
                    return true;
                }

                // Layer 1: constant projection. The only walker decides where the vanilla body ends; a
                // walker failure is unknowable, never guessed from "the tail looks like an envelope".
                int bodyEnd;
                if (!CarrierStateTail.TryMannequinBodyEnd(state, out bodyEnd))
                {
                    CarrierWireGate.MarkFault("mannequin body unprovable", null);
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedInternalFailure);
                    return false;
                }

                ushort[] bodyIds;
                if (!CarrierStateTail.TryReadMannequinSlotIds(state, bodyEnd, out bodyIds))
                {
                    CarrierWireGate.MarkFault("mannequin body ids unreadable", null);
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedInternalFailure);
                    return false;
                }

                // Commit the vanilla body downstream first: from here the raw array is read-only.
                byte[] vanilla = CarrierStateTail.SlicePrefix(state, bodyEnd);

                CarrierCarryDecision decision = CarrierWireGate.PrepareCarry();
                if (decision.Table == null)
                {
                    state = vanilla;
                    WireIdentitySession.RecordWrite(decision.Outcome);
                    return true;
                }

                // W0c: the only source of slot items is a one-shot claim of the ticket bound to THIS array.
                Item[] claimed;
                bool claimedOk = CarrierWireCapture.TryClaimMannequinSendState(state, out claimed);

                ItemIdentity[] slotIds = CarrierStateTail.ValidateMannequinSlots(
                    state, bodyEnd, bodyIds, claimedOk ? claimed : null);
                if (slotIds == null)
                {
                    state = vanilla;
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoSnapshot);
                    return true;
                }

                Dictionary<ushort, HandshakeKeyEntry> keyMap = WireIdentitySession.BuildKeyMap(decision.Table);
                List<WireIdentityBinding> bindings = new List<WireIdentityBinding>(CarrierWireCapture.MannequinSlotTotal);
                for (byte slot = 0; slot < CarrierWireCapture.MannequinSlotTotal; slot++)
                {
                    ItemIdentity identity = slotIds[slot];
                    if (identity == null)
                    {
                        continue;
                    }

                    HandshakeKeyEntry keyEntry;
                    if (!keyMap.TryGetValue(bodyIds[slot], out keyEntry) || keyEntry == null)
                    {
                        continue;
                    }

                    int ordinal = WireIdentitySession.FindCandidateOrdinal(keyEntry, identity);
                    if (ordinal < 0)
                    {
                        continue;
                    }

                    bindings.Add(new WireIdentityBinding((ushort)(slot + 1), (ushort)ordinal));
                }

                if (bindings.Count == 0)
                {
                    state = vanilla;
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoConflictId);
                    return true;
                }

                bool exceededCapacity;
                WireWriteOutcome tailOutcome;
                byte[] candidate = CarrierStateTail.AttachStateSlotTail(vanilla, bindings, out exceededCapacity, out tailOutcome);
                if (exceededCapacity)
                {
                    OtherCarriersWireStop.RecordCapacityRefusal();
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoCapacity);
                    state = vanilla;
                    return true;
                }

                if (tailOutcome != WireWriteOutcome.Carried)
                {
                    WireIdentitySession.RecordWrite(tailOutcome);
                    state = vanilla;
                    return true;
                }

                if (!CarrierWireGate.TryCommitState(ref state, candidate))
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNotAgreed);
                    return true;
                }

                OtherCarriersWireStop.RecordCarried();
                WireIdentitySession.RecordWrite(WireWriteOutcome.Carried);
                return true;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("InteractableMannequin ReceiveUpdate_Write prefix failed: " + exception);
                WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedInternalFailure);
                return false;
            }
        }
    }

    [HarmonyPatch(typeof(ItemManager_NetMethods), "ReceiveItem_Write")]
    internal static class ItemManagerReceiveItemWritePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(
            byte x,
            byte y,
            ushort id,
            byte amount,
            byte quality,
            ref byte[] state,
            uint instanceID)
        {
            try
            {
                if (state == null)
                {
                    return;
                }

                if (id == 0)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedEmpty);
                    return;
                }

                CarrierCarryDecision decision = CarrierWireGate.PrepareCarry();
                if (decision.Table == null)
                {
                    WireIdentitySession.RecordWrite(decision.Outcome);
                    return;
                }

                if (!CarrierWireCapture.CallSitesReplaced)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoSnapshot);
                    return;
                }

                // A: dropItem (ItemManager.cs:192-194) and respawnItems (:648-650) both insert the
                // ItemData into regions[x,y].items before SendItem serializes, and the Item carries the
                // generation-frame stamp. Prefer this live world state over the legacy side table so a
                // stale instance id from a previous world can never be attached to a natural spawn.
                // If no current ItemData matches, the original drop capture/side-table path runs unchanged.
                ItemIdentity existing;
                bool fromItemData = WireIdentityWorldOutbound.TryFindLocalItemDataIdentity(
                    x, y, id, state, instanceID, out existing) && existing != null;
                if (!fromItemData)
                {
                    if (!CarrierWireCapture.TryTakeDropped(instanceID, out existing) || existing == null)
                    {
                        WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoSnapshot);
                        return;
                    }
                }

                if (!existing.Stamped || existing.Key.Type != EAssetType.ITEM)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoConflictId);
                    return;
                }

                if (existing.Key.Id != id)
                {
                    string source = fromItemData ? "local-itemdata" : "legacy-drop";
                    UnboundIDPlugin.SafeLogWarning(
                        "ReceiveItem_Write " + source + " instanceID=" + instanceID + " identity id=" + existing.Key.Id
                        + " differs from body id=" + id);
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoSnapshot);
                    return;
                }

                Dictionary<ushort, HandshakeKeyEntry> keyMap = WireIdentitySession.BuildKeyMap(decision.Table);
                HandshakeKeyEntry keyEntry;
                if (keyMap == null || !keyMap.TryGetValue(id, out keyEntry) || keyEntry == null)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoConflictId);
                    return;
                }

                int ordinal = WireIdentitySession.FindCandidateOrdinal(keyEntry, existing);
                if (ordinal < 0)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoConflictId);
                    return;
                }

                if (ordinal > ushort.MaxValue)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedTooMany);
                    return;
                }

                WireIdentityBinding[] bindings = new WireIdentityBinding[]
                {
                    new WireIdentityBinding(1, (ushort)ordinal)
                };

                bool exceededCapacity;
                WireWriteOutcome tailOutcome;
                byte[] candidate = CarrierStateTail.AttachStateSlotTail(state, bindings, out exceededCapacity, out tailOutcome);
                if (exceededCapacity)
                {
                    OtherCarriersWireStop.RecordCapacityRefusal();
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoCapacity);
                    return;
                }

                if (tailOutcome != WireWriteOutcome.Carried)
                {
                    WireIdentitySession.RecordWrite(tailOutcome);
                    return;
                }

                if (!CarrierWireGate.TryCommitState(ref state, candidate))
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNotAgreed);
                    return;
                }

                OtherCarriersWireStop.RecordCarried();
                if (fromItemData)
                {
                    WireIdentityWorldOutbound.RecordLocalItemDataSendCarried();
                }
                WireIdentitySession.RecordWrite(WireWriteOutcome.Carried);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("ItemManager ReceiveItem_Write prefix failed: " + exception);
                WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedInternalFailure);
            }
        }
    }
}
