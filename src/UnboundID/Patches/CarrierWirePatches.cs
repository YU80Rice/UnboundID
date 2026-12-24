using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Handshake;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Net;

namespace UnboundID.Patches
{
    /// <summary>
    /// Resolves the live asset a record names. A granted delivery must carry the EXACT asset instance the local
    /// index holds, so the consumption point hands that instance over instead of re-resolving it. A record with
    /// no live asset stays unauthorised, and the delivery point then runs the vanilla call.
    /// </summary>
    internal static class CarrierGrantAssetLookup
    {
        /// <summary>
        /// Design §18.3: ONE snapshot hands back both the asset and the generation it was resolved against.
        /// Reading the generation separately would let a publish land between the two reads and pair an old
        /// asset with a new generation.
        /// </summary>
        internal static bool TryGetExpectedAsset(IdentityRecord record, out ItemAsset expected,
            out int snapshotGeneration)
        {
            expected = null;
            snapshotGeneration = -1;
            if (record == null)
            {
                return false;
            }

            LiveAssetSnapshot live;
            IdentityIndex index;
            if (!RuntimeIndexRegistry.TryGetSnapshot(out index, out live, out snapshotGeneration)
                || live == null)
            {
                return false;
            }

            Asset asset;
            if (!live.TryGetAsset(record, out asset) || asset == null)
            {
                return false;
            }

            expected = asset as ItemAsset;
            return expected != null;
        }

        /// <summary>
        /// Design §18.3: the two-argument form is a forwarding overload so existing callers keep compiling. It
        /// must not read the snapshot itself, or it would reintroduce the double read.
        /// </summary>
        internal static bool TryGetExpectedAsset(IdentityRecord record, out ItemAsset expected)
        {
            int ignoredGeneration;
            return TryGetExpectedAsset(record, out expected, out ignoredGeneration);
        }
    }

    /// <summary>
    /// W6: the held-item slot writer. It had no patch at all before Step 7 - the identity a player puts
    /// into a slot travelled only inside the persistent array, which a vanilla peer cannot read.
    /// </summary>
    [HarmonyPatch(typeof(PlayerEquipment_NetMethods), "ReceiveSlot_Write")]
    internal static class PlayerEquipmentReceiveSlotWritePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(byte slot, ushort id, ref byte[] state)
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

                // The identity for this slot comes only from the W0b capture of the real item the player
                // is sending; a probe item built from the wire bytes would be a guess.
                PlayerEquipment equipment;
                Item slotItem;
                if (!CarrierWireCapture.TakeSlot(slot, out equipment, out slotItem) || slotItem == null)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoSnapshot);
                    return;
                }

                // The rule is shared with the s3 probe on purpose: if the writer and the probe each restated it, a
                // negative control could delete the writer's copy and the probe would still pass (DE-E found exactly
                // that false green).
                if (!CarrierWireCapture.SlotCaptureMatchesWireId(slotItem.id, id))
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoSnapshot);
                    return;
                }

                ItemIdentity identity;
                if (!ItemIdentityTable.TryGet(slotItem, out identity) || identity == null)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoSnapshot);
                    return;
                }

                Dictionary<ushort, HandshakeKeyEntry> keyMap = WireIdentitySession.BuildKeyMap(decision.Table);
                HandshakeKeyEntry keyEntry;
                if (!keyMap.TryGetValue(id, out keyEntry) || keyEntry == null)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoConflictId);
                    return;
                }

                int ordinal = WireIdentitySession.FindCandidateOrdinal(keyEntry, identity);
                if (ordinal < 0)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoConflictId);
                    return;
                }

                List<WireIdentityBinding> bindings = new List<WireIdentityBinding>(1);
                bindings.Add(new WireIdentityBinding(1, (ushort)ordinal));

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
                UnboundIDPlugin.SafeLogWarning("PlayerEquipment ReceiveSlot_Write prefix failed: " + exception.GetType().Name + " " + exception.Message);
                WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedInternalFailure);
            }
        }
    }

    /// <summary>
    /// W0b: captures the real item the player is about to send, paired with its slot. The sendSlot call is
    /// the only place the equipment object and the slot index are both in hand before the writer runs.
    /// </summary>
    [HarmonyPatch(typeof(PlayerEquipment), "sendSlot")]
    internal static class PlayerEquipmentSendSlotPatch
    {
        // Warning dedupe. Tests must prove the gate, not infer it from "no exceptions in the log":
        // an absence of warnings only proves no failure was observed.
        private static int slotCaptureFailureLogged;

        [HarmonyPrefix]
        internal static void Prefix(PlayerEquipment __instance, byte slot)
        {
            try
            {
                if (__instance == null)
                {
                    return;
                }

                Item item = null;
                if (__instance.player != null && __instance.player.inventory != null)
                {
                    TryReadEquippedItem(__instance.player.inventory.items, slot, out item);
                }

                CarrierWireCapture.RememberSlot(__instance, slot, item);
            }
            catch (Exception exception)
            {
                if (TryClaimSlotCaptureFailureLog())
                {
                    UnboundIDPlugin.SafeLogWarning(FormatSlotCaptureFailure(exception));
                }
            }
        }

        /// <summary>
        /// Null-safe page/slot/jar/item read. Covers: items array null, slot out of range, null page,
        /// page.items null, empty jar list, null jar, and jar.item null. Returns false without throwing.
        /// </summary>
        internal static bool TryReadEquippedItem(Items[] pages, byte slot, out Item item)
        {
            item = null;
            if (pages == null || slot >= pages.Length)
            {
                return false;
            }

            Items page = pages[slot];
            if (page == null)
            {
                return false;
            }

            List<ItemJar> jars = page.items;
            if (jars == null || jars.Count == 0)
            {
                return false;
            }

            ItemJar jar = page.getItem(0);
            if (jar == null)
            {
                return false;
            }

            Item found = jar.item;
            if (found == null)
            {
                return false;
            }

            item = found;
            return true;
        }

        internal static bool TryClaimSlotCaptureFailureLog()
        {
            return System.Threading.Interlocked.Exchange(ref slotCaptureFailureLogged, 1) == 0;
        }

        internal static string FormatSlotCaptureFailure(Exception exception)
        {
            return "PlayerEquipment sendSlot capture failed: " + exception;
        }

        internal static void ResetSlotCaptureFailureLogForTesting()
        {
            System.Threading.Interlocked.Exchange(ref slotCaptureFailureLogged, 0);
        }

        [HarmonyFinalizer]
        internal static void Finalizer()
        {
            CarrierWireCapture.ClearSlot();
        }
    }

    /// <summary>
    /// Read side of the held-item channel: strips the UBW1 tail, resolves the binding against the local
    /// table and hands the identity to the intake. It never writes a byte of its own.
    /// </summary>
    [HarmonyPatch(typeof(PlayerEquipment), "ReceiveSlot")]
    internal static class PlayerEquipmentReceiveSlotPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(byte slot, ushort id, ref byte[] state)
        {
            try
            {
                if (state == null || state.Length == 0)
                {
                    return;
                }

                WireIdentityIntake.ConsumeSlotState(slot, id, ref state);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("PlayerEquipment ReceiveSlot prefix failed: " + exception.GetType().Name + " " + exception.Message);
            }
        }
    }

    /// <summary>
    /// W1 entry (design §6.4.4 授权位置): InteractableStorage.ReceiveDisplay. Strips the UBW1 tail, asks the
    /// gate, and records WHAT this call may deliver. It pushes no generation frame and writes no byte - the
    /// delivery points (#10b/#10c) do the handing over.
    /// </summary>
    [HarmonyPatch(typeof(InteractableStorage), "ReceiveDisplay")]
    internal static class InteractableStorageReceiveDisplayPatch
    {
        [ThreadStatic]
        private static CarrierGrantTables.GrantLevel entryLevel;

        [HarmonyPrefix]
        internal static void Prefix(InteractableStorage __instance, ushort id, byte quality, ref byte[] state)
        {
            entryLevel = CarrierGrantTables.OpenLevel();
            try
            {
                if (state == null || state.Length == 0 || id == 0)
                {
                    return;
                }

                byte[] clean;
                WireIdentityBinding binding;
                int taken = CarrierStateTail.TryTakeSingleSlotTail(state, out clean, out binding);
                state = clean;
                if (taken != CarrierStateTail.TakeHit)
                {
                    return;
                }

                CarrierCarryDecision decision = CarrierWireGate.PrepareCarry();
                if (decision.Table == null)
                {
                    return;
                }

                WireReadOutcome outcome;
                IdentityRecord record = WireIdentitySession.ResolveBinding(
                    decision.Table, id, binding.CandidateOrdinal, out outcome);
                if (record == null)
                {
                    WireIdentitySession.RecordRead(outcome);
                    return;
                }

                // DE-ADDENDUM-07 review ①: ONE snapshot hands back the asset AND the generation it belongs to.
                // Reading the generation separately would let a publish land between the two reads and stamp an
                // old asset with a new generation, which #10c would then accept.
                ItemAsset expected;
                int generation;
                if (!CarrierGrantAssetLookup.TryGetExpectedAsset(record, out expected, out generation)
                    || expected == null)
                {
                    return;
                }

                // Scoped to THIS storage instance, so the ticket cannot be spent by another storage. The record is
                // written before the vanilla body runs setDisplay -> refreshDisplay, which is the only way #10c can
                // find its bound Item on the receive path: the Item is constructed inside vanilla, not by us.
                CarrierGrantTables.RecordForStorage(
                    id, ItemIdentity.FromRecord(record, true, "grant", "display"), expected,
                    __instance, generation);
                WireIdentitySession.RecordRead(WireReadOutcome.Applied);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("InteractableStorage ReceiveDisplay prefix failed: " + exception.GetType().Name + " " + exception.Message);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer()
        {
            CarrierGrantTables.CloseLevel(entryLevel);
            entryLevel = null;
        }
    }

    /// <summary>
    /// W2 entry: InteractableMannequin.ReceiveUpdate. Up to seven slot identities are authorised, one per slot
    /// the tail proves; each HumanClothes delivery point asks for its own id.
    /// </summary>
    [HarmonyPatch(typeof(InteractableMannequin), "ReceiveUpdate")]
    internal static class InteractableMannequinReceiveUpdatePatch
    {
        private const int SlotTotal = 7;

        [ThreadStatic]
        private static CarrierGrantTables.GrantLevel entryLevel;

        [HarmonyPrefix]
        internal static void Prefix(ref byte[] state)
        {
            entryLevel = CarrierGrantTables.OpenLevel();
            try
            {
                if (state == null || state.Length == 0)
                {
                    return;
                }

                // bodyEnd is resolved by the same walker the writer uses, so both sides agree on the boundary.
                int bodyEnd;
                if (!CarrierStateTail.TryMannequinBodyEnd(state, out bodyEnd))
                {
                    return;
                }

                ushort[] bodyIds;
                if (!CarrierStateTail.TryReadMannequinSlotIds(state, bodyEnd, out bodyIds) || bodyIds == null)
                {
                    return;
                }

                byte[] clean;
                List<WireIdentityBinding> bindings;
                int taken = CarrierStateTail.TryTakeMannequinTailForEntry(state, out clean, out bindings);
                state = clean;
                if (taken != CarrierStateTail.TakeHit || bindings == null || bindings.Count == 0)
                {
                    return;
                }

                CarrierCarryDecision decision = CarrierWireGate.PrepareCarry();
                if (decision.Table == null)
                {
                    return;
                }

                for (int i = 0; i < bindings.Count; i++)
                {
                    WireIdentityBinding binding = bindings[i];
                    int slot = binding.EntryIndex - 1;
                    if (slot < 0 || slot >= SlotTotal || slot >= bodyIds.Length)
                    {
                        continue;
                    }

                    ushort bodyId = bodyIds[slot];
                    if (bodyId == 0)
                    {
                        continue;
                    }

                    WireReadOutcome outcome;
                    IdentityRecord record = WireIdentitySession.ResolveBinding(
                        decision.Table, bodyId, binding.CandidateOrdinal, out outcome);
                    if (record == null)
                    {
                        continue;
                    }

                    ItemAsset expected;
                    if (!CarrierGrantAssetLookup.TryGetExpectedAsset(record, out expected) || expected == null)
                    {
                        continue;
                    }

                    CarrierGrantTables.Record(bodyId, ItemIdentity.FromRecord(record, true, "grant", "mannequin"), expected);
                }

                WireIdentitySession.RecordRead(WireReadOutcome.Applied);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("InteractableMannequin ReceiveUpdate prefix failed: " + exception.GetType().Name + " " + exception.Message);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer()
        {
            CarrierGrantTables.CloseLevel(entryLevel);
            entryLevel = null;
        }

    }

    /// <summary>
    /// #10c (design §6.4.4): replaces the single <c>Item::GetAsset</c> call inside refreshDisplay. The vanilla
    /// body keeps running afterwards - only that one lookup is answered from the authorised identity.
    /// </summary>
    [HarmonyPatch(typeof(InteractableStorage), "refreshDisplay")]
    internal static class InteractableStorageRefreshDisplayPatch
    {
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);

            // Item declares BOTH `ItemAsset GetAsset()` and `T GetAsset<T>() where T : Asset`. Asking
            // Type.GetMethod with an empty argument list makes the Binder throw AmbiguousMatchException at
            // PatchAll time, so the non-generic zero-parameter member is selected by an explicit scan - the same
            // approved shape AssetsQueryPatches uses (that file carries the identical fix).
            MethodInfo getAsset = FindNonGenericGetAsset();
            MethodInfo wrapper = AccessTools.Method(typeof(CarrierDeliveryWrappers), "GetAssetWithExactAsset");
            if (getAsset == null || wrapper == null)
            {
                return codes;
            }

            int replaced = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode != OpCodes.Callvirt && codes[i].opcode != OpCodes.Call)
                {
                    continue;
                }

                if (!Equals(codes[i].operand, getAsset))
                {
                    continue;
                }

                // Same stack shape: one Item in, one ItemAsset out.
                codes[i] = new CodeInstruction(OpCodes.Call, wrapper);
                replaced++;
            }

            if (replaced != 1)
            {
                UnboundIDPlugin.SafeLogWarning("refreshDisplay GetAsset wrapper: expected exactly 1 call, found " + replaced);
                return new List<CodeInstruction>(instructions);
            }

            return codes;
        }

        /// <summary>
        /// Design §3.4 / §6.4.4: the NON-generic, zero-parameter <c>Item.GetAsset()</c>.
        ///
        /// <c>Type.GetMethod("GetAsset", ..., Type.EmptyTypes, ...)</c> cannot be used: <c>Item</c> also declares
        /// <c>T GetAsset&lt;T&gt;() where T : Asset</c>, and the default binder reports AmbiguousMatchException for
        /// that request. Enumerating and filtering is the only form that names one member unambiguously.
        /// </summary>
        internal static MethodInfo FindNonGenericGetAsset()
        {
            MethodInfo[] methods = typeof(Item).GetMethods(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            for (int i = 0; i < methods.Length; i++)
            {
                if (string.Equals(methods[i].Name, "GetAsset", StringComparison.Ordinal)
                    && !methods[i].IsGenericMethodDefinition
                    && methods[i].GetParameters().Length == 0)
                {
                    return methods[i];
                }
            }

            return null;
        }
    }

    /// <summary>
    /// #9b (design §6.4.4): replaces the single ITEM <c>Assets::find</c> inside updateSlot. The Skin lookup at
    /// IL_01AC is a different asset type and is deliberately left alone.
    /// </summary>
    [HarmonyPatch(typeof(PlayerEquipment), "updateSlot")]
    internal static class PlayerEquipmentUpdateSlotPatch
    {
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            MethodInfo find = typeof(Assets).GetMethod("find", BindingFlags.Public | BindingFlags.Static,
                null, new Type[] { typeof(EAssetType), typeof(ushort) }, null);
            MethodInfo wrapper = AccessTools.Method(typeof(CarrierDeliveryWrappers), "FindWithExactCandidate");
            if (find == null || wrapper == null)
            {
                return codes;
            }

            // The ITEM lookup is the one whose result flows into get_item/InstantiateItem; the Skin lookup is
            // followed by isinst SkinAsset. Match on that follower to stay off the Skin call.
            int replaced = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode != OpCodes.Call || !Equals(codes[i].operand, find))
                {
                    continue;
                }

                bool followedBySkin = i + 1 < codes.Count
                    && codes[i + 1].opcode == OpCodes.Isinst
                    && codes[i + 1].operand is Type
                    && string.Equals(((Type)codes[i + 1].operand).Name, "SkinAsset", StringComparison.Ordinal);
                if (followedBySkin)
                {
                    continue;
                }

                // Push the real receiver and slot under the (type, id) pair; net stack effect is unchanged.
                codes.Insert(i, new CodeInstruction(OpCodes.Ldarg_1));
                codes.Insert(i, new CodeInstruction(OpCodes.Ldarg_0));
                codes[i + 2] = new CodeInstruction(OpCodes.Call, wrapper);
                i += 2;
                replaced++;
            }

            if (replaced != 1)
            {
                UnboundIDPlugin.SafeLogWarning("updateSlot find wrapper: expected exactly 1 ITEM lookup, found " + replaced);
                return new List<CodeInstruction>(instructions);
            }

            return codes;
        }
    }

    /// <summary>
    /// #15 (design §6.4.4): replaces the single <c>Assets::find</c> inside each HumanClothes.set_* method. The
    /// receiver is the clothes instance the setter acts on, so the transpiler pushes ldarg.0 and the wrapper
    /// answers from the authorised slot identity. One patch class per slot, because the slot number is fixed at
    /// compile time and must not be inferred at runtime.
    /// </summary>
    internal static class HumanClothesSlotFindPatch
    {
        /// <summary>
        /// Shared rewrite used by the seven per-slot patch classes. Replaces exactly one ITEM Assets::find.
        /// </summary>
        internal static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            return Rewrite(instructions, 0);
        }

        /// <summary>
        /// Design §18.5: emits ldc.i4 slot; call StageClothesSlot; ldarg.0; call wrapper.
        /// The slot is emitted here because it must be known at compile time per patch class; the wrapper then
        /// consumes it once. ReplacedSlotMask is cleared at entry and set only after the unique anchor matched,
        /// so a re-apply can never leave a stale "installed" bit behind.
        /// </summary>
        internal static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, int slot)
        {
            CarrierDeliveryWrappers.ReplacedSlotMask = CarrierDeliveryWrappers.ReplacedSlotMask & ~(1 << slot);

            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            MethodInfo find = typeof(Assets).GetMethod("find", BindingFlags.Public | BindingFlags.Static,
                null, new Type[] { typeof(EAssetType), typeof(ushort) }, null);
            MethodInfo wrapper = AccessTools.Method(typeof(CarrierDeliveryWrappers), "FindWithSlotIdentity");
            MethodInfo stage = AccessTools.Method(typeof(CarrierDeliveryWrappers), "StageClothesSlot");
            if (find == null || wrapper == null || stage == null)
            {
                return codes;
            }

            int replaced = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode != OpCodes.Call || !Equals(codes[i].operand, find))
                {
                    continue;
                }

                CodeInstruction first = new CodeInstruction(OpCodes.Ldc_I4, slot);
                CodeInstruction stageCall = new CodeInstruction(OpCodes.Call, stage);
                CodeInstruction receiver = new CodeInstruction(OpCodes.Ldarg_0);
                CodeInstruction wrapperCall = new CodeInstruction(OpCodes.Call, wrapper);

                CopyControlFlow(codes[i], first, wrapperCall);

                codes[i] = first;
                codes.Insert(i + 1, stageCall);
                codes.Insert(i + 2, receiver);
                codes.Insert(i + 3, wrapperCall);
                i += 3;
                replaced++;
            }

            if (replaced != 1)
            {
                UnboundIDPlugin.SafeLogWarning("HumanClothes slot find wrapper: expected exactly 1 ITEM lookup, found " + replaced);
                return new List<CodeInstruction>(instructions);
            }

            CarrierDeliveryWrappers.ReplacedSlotMask = CarrierDeliveryWrappers.ReplacedSlotMask | (1 << slot);
            return codes;
        }

        /// <summary>
        /// Design §2 改动3: migrates branch labels and exception blocks from the original instruction to the
        /// replacement pair. Labels belong on the FIRST emitted instruction; EndExceptionBlock must stay on the
        /// LAST one, or the replacement call would escape the protected region it belonged to.
        /// </summary>
        private static void CopyControlFlow(CodeInstruction original, CodeInstruction first, CodeInstruction last)
        {
            if (original == null || first == null || last == null)
            {
                return;
            }

            if (original.labels != null && original.labels.Count > 0)
            {
                first.labels.AddRange(original.labels);
            }

            if (original.blocks == null || original.blocks.Count == 0)
            {
                return;
            }

            for (int i = 0; i < original.blocks.Count; i++)
            {
                ExceptionBlock block = original.blocks[i];
                if (block.blockType == ExceptionBlockType.EndExceptionBlock)
                {
                    last.blocks.Add(block);
                }
                else
                {
                    first.blocks.Add(block);
                }
            }
        }
    }

    [HarmonyPatch(typeof(HumanClothes), "set_shirt")]
    internal static class HumanClothesSetShirtPatch
    {
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            return HumanClothesSlotFindPatch.Rewrite(instructions, 0);
        }
    }

    [HarmonyPatch(typeof(HumanClothes), "set_pants")]
    internal static class HumanClothesSetPantsPatch
    {
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            return HumanClothesSlotFindPatch.Rewrite(instructions, 1);
        }
    }

    [HarmonyPatch(typeof(HumanClothes), "set_hat")]
    internal static class HumanClothesSetHatPatch
    {
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            return HumanClothesSlotFindPatch.Rewrite(instructions, 2);
        }
    }

    [HarmonyPatch(typeof(HumanClothes), "set_backpack")]
    internal static class HumanClothesSetBackpackPatch
    {
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            return HumanClothesSlotFindPatch.Rewrite(instructions, 3);
        }
    }

    [HarmonyPatch(typeof(HumanClothes), "set_vest")]
    internal static class HumanClothesSetVestPatch
    {
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            return HumanClothesSlotFindPatch.Rewrite(instructions, 4);
        }
    }

    [HarmonyPatch(typeof(HumanClothes), "set_mask")]
    internal static class HumanClothesSetMaskPatch
    {
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            return HumanClothesSlotFindPatch.Rewrite(instructions, 5);
        }
    }

    [HarmonyPatch(typeof(HumanClothes), "set_glasses")]
    internal static class HumanClothesSetGlassesPatch
    {
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            return HumanClothesSlotFindPatch.Rewrite(instructions, 6);
        }
    }

    /// <summary>
    /// W0c (design §4.3.2b / §7.7.0 #16): the mannequin request entry. Three hook types live in this ONE class
    /// because they are three views of a single call:
    ///   Prefix    - push this call's ticket (no branch knowledge, no locals)
    ///   Transpiler- park the REAL receiver and the REAL item at each set-* site, then fill the ticket
    ///   Finalizer - pop exactly that ticket, whatever path the body took
    /// The Prefix/Finalizer cannot read the method's locals, which is why the filling must happen in the
    /// Transpiler; that is the whole reason the design splits the work this way.
    /// </summary>
    [HarmonyPatch(typeof(InteractableMannequin), "ReceiveUpdateRequest")]
    internal static class MannequinReceiveUpdateRequestPatch
    {
        private static readonly string[] SlotSetters =
        {
            "set_shirt", "set_pants", "set_hat", "set_backpack", "set_vest", "set_mask", "set_glasses"
        };

        [ThreadStatic]
        private static CarrierWireCapture.MannequinSendTicket currentTicket;

        [HarmonyPrefix]
        internal static void Prefix(InteractableMannequin __instance)
        {
            currentTicket = CarrierWireCapture.PushMannequinTicket(__instance);
        }

        [HarmonyFinalizer]
        internal static void Finalizer()
        {
            // Pops exactly the ticket this level pushed: a nested call restores the outer ticket instead of
            // clearing it, and both early returns (IL_0301 / IL_033D) and exceptions are covered here.
            CarrierWireCapture.PopMannequinTicket(currentTicket);
            CarrierWireCapture.ClearStagedMannequinSlot();
            currentTicket = null;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            MethodInfo stageClothes = AccessTools.Method(typeof(CarrierWireCapture), "StageClothesReceiver");
            MethodInfo stageItem = AccessTools.Method(typeof(CarrierWireCapture), "StageCapturedItem");
            MethodInfo fillSlot = AccessTools.Method(typeof(CarrierWireCapture), "FillStagedMannequinSlot");
            MethodInfo getClothes = AccessTools.Method(typeof(InteractableMannequin), "get_clothes");
            if (stageClothes == null || stageItem == null || fillSlot == null || getClothes == null)
            {
                UnboundIDPlugin.SafeLogWarning("W0c: staging helpers unresolved; leaving the request body untouched");
                CarrierWireCapture.MannequinHookReplaced = false;
                return codes;
            }

            // 1) Park the actual HumanClothes instance right after each get_clothes() call in this branch:
            //    the receiver the setter will act on is exactly what is on the stack there.
            int clothesStaged = 0;
            for (int i = codes.Count - 1; i >= 0; i--)
            {
                if (codes[i].opcode != OpCodes.Call || !Equals(codes[i].operand, getClothes))
                {
                    continue;
                }

                codes.Insert(i + 1, new CodeInstruction(OpCodes.Call, stageClothes));
                codes.Insert(i + 1, new CodeInstruction(OpCodes.Dup));
                clothesStaged++;
            }

            // 2) For each of the seven setters, park the Item that the setter will actually read and then fill
            //    the ticket for that fixed slot. The item is the value produced by the LAST get_item() before
            //    the setter, so walk backwards from the setter to find it.
            int slotsFilled = 0;
            for (int slot = 0; slot < SlotSetters.Length; slot++)
            {
                MethodInfo setter = FindHumanClothesSetter(SlotSetters[slot]);
                if (setter == null)
                {
                    continue;
                }

                int setterIndex = -1;
                for (int i = 0; i < codes.Count; i++)
                {
                    if ((codes[i].opcode == OpCodes.Callvirt || codes[i].opcode == OpCodes.Call)
                        && Equals(codes[i].operand, setter))
                    {
                        if (setterIndex >= 0)
                        {
                            setterIndex = -2;
                            break;
                        }

                        setterIndex = i;
                    }
                }

                if (setterIndex < 0)
                {
                    continue;
                }

                int getItemIndex = FindGetItemBefore(codes, setterIndex);
                if (getItemIndex < 0)
                {
                    continue;
                }

                codes.Insert(getItemIndex + 1, new CodeInstruction(OpCodes.Call, stageItem));
                codes.Insert(getItemIndex + 1, new CodeInstruction(OpCodes.Dup));
                setterIndex += 2;
                codes.Insert(setterIndex + 1, new CodeInstruction(OpCodes.Ldc_I4_S, (sbyte)slot));
                codes.Insert(setterIndex + 2, new CodeInstruction(OpCodes.Call, fillSlot));
                slotsFilled++;
            }

            // 3) Bind the exact array this request will send, between GatherRemoteClientConnections returning
            //    and the ldloc that reloads it for InvokeAndLoopback.
            MethodInfo bind = AccessTools.Method(typeof(CarrierWireCapture), "BindMannequinSendState");
            MethodInfo gather = AccessTools.Method(typeof(BarricadeManager), "GatherRemoteClientConnections");
            bool bound = bind != null && InsertBind(codes, bind, gather);

            // Fail closed: a partial instrumentation must never claim the hook is in place.
            if (clothesStaged == 0 || slotsFilled != SlotSetters.Length || !bound)
            {
                UnboundIDPlugin.SafeLogWarning("W0c: anchors incomplete (clothes=" + clothesStaged
                    + " slots=" + slotsFilled + "/" + SlotSetters.Length + " bind=" + bound + "); leaving the request body untouched");
                CarrierWireCapture.MannequinHookReplaced = false;
                return new List<CodeInstruction>(instructions);
            }

            CarrierWireCapture.MannequinHookReplaced = true;
            return codes;
        }

        private static MethodInfo FindHumanClothesSetter(string name)
        {
            MethodInfo[] methods = typeof(HumanClothes).GetMethods(BindingFlags.Instance | BindingFlags.Public);
            for (int i = 0; i < methods.Length; i++)
            {
                if (string.Equals(methods[i].Name, name, StringComparison.Ordinal))
                {
                    return methods[i];
                }
            }

            return null;
        }

        /// <summary>Walks back from the setter to the get_item() that produced the value it consumes.</summary>
        private static int FindGetItemBefore(List<CodeInstruction> codes, int setterIndex)
        {
            for (int i = setterIndex - 1; i >= 0 && i >= setterIndex - 12; i--)
            {
                if (codes[i].opcode != OpCodes.Callvirt && codes[i].opcode != OpCodes.Call)
                {
                    continue;
                }

                MethodInfo method = codes[i].operand as MethodInfo;
                if (method == null)
                {
                    continue;
                }

                if (string.Equals(method.Name, "get_item", StringComparison.Ordinal)
                    && method.DeclaringType != null
                    && string.Equals(method.DeclaringType.Name, "ItemJar", StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>
        /// Inserts the bind call between the gather call and the ldloc that reloads the array. The receiver for
        /// BindMannequinSendState is the mannequin itself (ldarg.0 at this point in the method), and the array is
        /// whatever the gather path left in V_6, reloaded for the call.
        /// </summary>
        private static bool InsertBind(List<CodeInstruction> codes, MethodInfo bind, MethodInfo gather)
        {
            if (gather == null)
            {
                return false;
            }

            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode != OpCodes.Call || !Equals(codes[i].operand, gather))
                {
                    continue;
                }

                // The instruction right after gather reloads the array for InvokeAndLoopback (ldloc.s V_6).
                // Insert before it: ldarg.0 ; ldloc.s V_6 ; call BindMannequinSendState.
                int insertAt = i + 1;
                if (insertAt >= codes.Count || codes[insertAt].opcode != OpCodes.Ldloc_S)
                {
                    return false;
                }

                CodeInstruction reload = codes[insertAt];
                codes.Insert(insertAt, new CodeInstruction(OpCodes.Ldloc_S, reload.operand));
                codes.Insert(insertAt, new CodeInstruction(OpCodes.Ldarg_0));
                codes.Insert(insertAt + 2, new CodeInstruction(OpCodes.Call, bind));
                return true;
            }

            return false;
        }
    }
}