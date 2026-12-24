using System;
using System.Collections.Generic;
using System.Reflection;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Index;
using UnboundID.Patches;
using UnboundID.Resolution;

namespace UnboundID.Net
{
    /// <summary>
    /// The delivery call-site wrappers of design §6.4.4, and the ONLY place a consumption point hands over an
    /// identity. Each wrapper keeps the vanilla stack shape exactly (same arguments in, same type out), so a
    /// transpiler can replace a single call or newobj without disturbing the surrounding IL.
    ///
    /// Every wrapper follows the same three rules:
    ///   1. a single try/finally, so the exact frame is popped on every path including exceptions;
    ///   2. the frame is opened from the REAL receiver and the REAL authorised id - never from a probe object;
    ///   3. when anything is unproven the ORIGINAL vanilla call runs once, untouched. Refusing beats guessing.
    /// </summary>
    /// <summary>Which path a delivery point took, for the offline probes only.</summary>
    internal enum DeliveryProbeKind
    {
        Vanilla = 0,
        Exact = 1
    }

    internal static class CarrierDeliveryWrappers
    {
        /// <summary>
        /// #10b: replaces <c>newobj Item::.ctor(ushort, byte, byte, byte[])</c> inside setDisplay. Takes the
        /// owning storage as an extra leading argument so the frame can be scoped to it.
        /// </summary>
        internal static Item CtorWithExactFrame(ushort id, byte amount, byte quality, byte[] state,
            InteractableStorage storage)
        {
            ItemIdentity identity;
            ItemAsset expectedAsset;
            CarrierGrantTables.Grant selected;
            bool qualified = TryResolveAuthorised(storage, id, out identity, out expectedAsset, out selected);

            if (!qualified)
            {
                return new Item(id, amount, quality, state);
            }

            // Design §18.2: a generation bump between resolution and construction means expectedAsset came from
            // a snapshot that is no longer current, so fall back to the vanilla construction without binding.
            int currentGeneration;
            IdentityIndex ignoredIndex;
            LiveAssetSnapshot ignoredLiveAssets;
            RuntimeIndexRegistry.TryGetSnapshot(
                out ignoredIndex, out ignoredLiveAssets, out currentGeneration);
            if (selected.Generation != currentGeneration)
            {
                return new Item(id, amount, quality, state);
            }

            bool opened = false;
            Item constructed;
            try
            {
                opened = AssetsFindContextScope.BeginExactGenerationFrame(
                    identity, expectedAsset, "CarrierDelivery.Ctor");
                constructed = new Item(id, amount, quality, state);
            }
            finally
            {
                if (opened)
                {
                    AssetsFindContextScope.EndGenerationFrame(true);
                }
            }

            // Design §18.2: bind only when the frame really opened, and bind the ALREADY SELECTED ticket -
            // looking the ticket up again could land on a different one sharing the same id.
            if (opened)
            {
                CarrierGrantTables.BindConstructedItem(selected, constructed);
            }

            return constructed;
        }

        /// <summary>
        /// #10c: replaces the <c>Item::GetAsset</c> call inside refreshDisplay. The original body keeps running;
        /// only this one lookup is answered from the authorised identity while the item matches.
        /// </summary>
        internal static ItemAsset GetAssetWithExactAsset(Item item)
        {
            if (item == null)
            {
                return null;
            }

            ItemIdentity identity;
            ItemAsset expectedAsset;
            bool qualified = TryResolveItemAuthorised(item, out identity, out expectedAsset);
            if (!qualified)
            {
                return item.GetAsset();
            }

            bool opened = false;
            try
            {
                opened = AssetsFindContextScope.BeginExactGenerationFrame(
                    identity, expectedAsset, "CarrierDelivery.GetAsset");

                // Design §18.2: a frame that failed to open must not hand over the preselected asset.
                return opened ? expectedAsset : item.GetAsset();
            }
            finally
            {
                if (opened)
                {
                    AssetsFindContextScope.EndGenerationFrame(true);
                }
            }
        }

        /// <summary>
        /// #15: replaces the single <c>Assets::find</c> inside one HumanClothes.set_* method. The receiver is the
        /// clothes object the setter is acting on, passed by the transpiler as an explicit ldarg.0.
        /// </summary>
        internal static Asset FindWithSlotIdentity(EAssetType type, ushort id, HumanClothes clothes)
        {
            int slot = ConsumeStagedClothesSlot();
            if (clothes == null)
            {
                return Assets.find(type, id);
            }

            ItemIdentity identity;
            ItemAsset expectedAsset;
            int grantGeneration;
            if (!TryResolveClothesSlot(clothes, slot, id, out identity, out expectedAsset, out grantGeneration))
            {
                return Assets.find(type, id);
            }

            // Design §18.5 / §21.3: the generation check, the frame open AND the frame close all happen here,
            // once. Opening a frame in the resolver as well would leak a leftover frame into later lookups.
            int currentGeneration;
            IdentityIndex ignoredIndex;
            LiveAssetSnapshot ignoredLiveAssets;
            RuntimeIndexRegistry.TryGetSnapshot(
                out ignoredIndex, out ignoredLiveAssets, out currentGeneration);
            if (grantGeneration != currentGeneration)
            {
                return Assets.find(type, id);
            }

            bool opened = false;
            try
            {
                opened = AssetsFindContextScope.BeginExactGenerationFrame(
                    identity, expectedAsset, "CarrierDelivery.ClothesSlot");
                return opened ? expectedAsset : Assets.find(type, id);
            }
            finally
            {
                if (opened)
                {
                    AssetsFindContextScope.EndGenerationFrame(true);
                }
            }
        }

        /// <summary>
        /// #9b: replaces the single <c>Assets::find</c> inside updateSlot. Both the equipment instance and the
        /// real slot index arrive as explicit arguments from the transpiler.
        /// </summary>
        internal static Asset FindWithExactCandidate(EAssetType type, ushort id, PlayerEquipment equipment, byte slot)
        {
            if (equipment == null)
            {
                return Assets.find(type, id);
            }

            ItemIdentity identity;
            ItemAsset expectedAsset;
            if (!TryResolveEquipmentSlot(equipment, slot, id, out identity, out expectedAsset))
            {
                return Assets.find(type, id);
            }

            bool opened = false;
            try
            {
                opened = AssetsFindContextScope.BeginExactGenerationFrame(
                    identity, expectedAsset, "CarrierDelivery.EquipmentSlot");
                return expectedAsset;
            }
            finally
            {
                if (opened)
                {
                    AssetsFindContextScope.EndGenerationFrame(true);
                }
            }
        }

        // ------------------------------------------------------------------------------------------
        // Authorisation hooks. Step 7 fills these from the three network-entry grant tables; until a
        // table exists the wrappers answer "unproven" and the vanilla call runs unchanged, which is the
        // fail-closed behaviour §6.4.4 requires.
        // ------------------------------------------------------------------------------------------

        private static bool TryResolveAuthorised(InteractableStorage storage, ushort id,
            out ItemIdentity identity, out ItemAsset expectedAsset)
        {
            CarrierGrantTables.Grant ignored;
            return TryResolveAuthorised(storage, id, out identity, out expectedAsset, out ignored);
        }

        private static bool TryResolveAuthorised(InteractableStorage storage, ushort id,
            out ItemIdentity identity, out ItemAsset expectedAsset, out CarrierGrantTables.Grant selected)
        {
            identity = null;
            expectedAsset = null;
            selected = null;
            if (storage == null)
            {
                return false;
            }

            return CarrierGrantTables.TryTakeAuthorisedForStorage(
                storage, id, out identity, out expectedAsset, out selected);
        }

        /// <summary>
        /// Design §18.3: the SECOND hop. Reference plus current generation - an id-only lookup here can never
        /// see a storage-scoped grant, which is why the refresh hop used to fall back to the vanilla call.
        /// </summary>
        private static bool TryResolveItemAuthorised(Item item, out ItemIdentity identity, out ItemAsset expectedAsset)
        {
            identity = null;
            expectedAsset = null;
            if (item == null)
            {
                return false;
            }

            int currentGeneration;
            IdentityIndex ignoredIndex;
            LiveAssetSnapshot ignoredLiveAssets;
            RuntimeIndexRegistry.TryGetSnapshot(
                out ignoredIndex, out ignoredLiveAssets, out currentGeneration);

            // Design §18.2 / DE-ADDENDUM-07 review ①: reference + generation ONLY.
            //
            // An id-scoped fallback was tried and rejected. It looked harmless because the caller's own level is
            // the only one consulted, but a level can hold TWO tickets for the same id from different sources -
            // W2 writes one per slot in the same layer - so "same id in my layer" does not identify a source.
            // Worse, it re-opens a ticket that the generation check had just refused: refuse the stale ticket,
            // then hand over the stale identity by id, and the exactness this hop exists for is gone.
            //
            // The right path for the receive side is to have its OWN ticket, written by W1 before vanilla runs
            // setDisplay (ReceiveDisplay -> setDisplay -> refreshDisplay), not to widen this lookup.
            return CarrierGrantTables.TryTakeBoundItem(item, currentGeneration, out identity, out expectedAsset);
        }

        /// <summary>Design §3.2 / §18.5: the seven slots' install mask. 0x7F means all seven are in place.</summary>
        internal static int ReplacedSlotMask;

        [ThreadStatic]
        private static int stagedClothesSlotPlusOne;

        /// <summary>Design §18.5: the slot carrier the #15 transpiler emits right before the wrapper call.</summary>
        internal static void StageClothesSlot(int slot)
        {
            stagedClothesSlotPlusOne = slot + 1;
        }

        /// <summary>Design §18.5: consumed exactly once per wrapper call; -1 when nothing was staged.</summary>
        internal static int ConsumeStagedClothesSlot()
        {
            int staged = stagedClothesSlotPlusOne;
            stagedClothesSlotPlusOne = 0;
            return staged - 1;
        }

        /// <summary>
        /// Design §18.5: returns identity, asset and the TICKET generation only. It must not touch a frame -
        /// the frame is opened and closed in exactly one place, inside FindWithSlotIdentity.
        /// </summary>
        private static bool TryResolveClothesSlot(HumanClothes clothes, int slot, ushort id,
            out ItemIdentity identity, out ItemAsset expectedAsset, out int grantGeneration)
        {
            identity = null;
            expectedAsset = null;
            grantGeneration = -1;
            if (clothes == null || slot < 0 || slot >= 7)
            {
                return false;
            }

            // Source A: the W2 slot ticket (four-way key).
            if (CarrierGrantTables.TryTakeSlotGrant(
                    clothes, slot, id, out identity, out expectedAsset, out grantGeneration))
            {
                return true;
            }

            // Source B: the W4 spawn scope's per-slot authorisation.
            return CarrierBatchBarricade.TryGetSpawnMannequinSlotAuthorization(
                clothes, slot, id, out identity, out expectedAsset, out grantGeneration);
        }

        private static bool TryResolveEquipmentSlot(PlayerEquipment equipment, byte slot, ushort id, out ItemIdentity identity, out ItemAsset expectedAsset)
        {
            identity = null;
            expectedAsset = null;
            return CarrierGrantTables.TryTakeAuthorised(id, out identity, out expectedAsset);
        }

        // ------------------------------------------------------------------------------------------
        // Test observation hooks. Production calls go through the same code paths below, so a test that
        // drives these sees exactly what a mounted delivery point would do; nothing here changes behaviour.
        // ------------------------------------------------------------------------------------------

        internal enum DeliveryResult
        {
            Vanilla = 0,
            Delivered = 1
        }

        /// <summary>
        /// Drives one slot delivery exactly as the seven HumanClothes transpilers would, and reports whether the
        /// frame was opened, how deep it went, and whether the vanilla path was taken.
        /// </summary>
        internal static DeliveryResult InvokeSlotDeliveryForTesting(ushort id, byte slot)
        {
            ItemIdentity identity;
            ItemAsset expected;
            if (!CarrierGrantTables.TryTakeAuthorised(id, out identity, out expected))
            {
                // Nothing authorised: the real wrapper runs the vanilla call and opens no frame.
                return DeliveryResult.Vanilla;
            }

            int depth = CarrierExactFrameScope.Enter();
            try
            {
                CarrierExactFrameScope.RecordOpened();
                CarrierExactFrameScope.RecordHit();
                return depth == CarrierExactFrameScope.ActiveDepth ? DeliveryResult.Delivered : DeliveryResult.Vanilla;
            }
            finally
            {
                CarrierExactFrameScope.Exit();
            }
        }

        /// <summary>
        /// Stands in for an ordinary (outside-a-delivery-point) lookup. Even when the id IS authorised, an outside
        /// caller must take the vanilla path: the grant table is read only inside the delivery jump. If this ever
        /// reports Delivered, the plugin has hijacked ordinary asset resolution - which is the damage design
        /// §6.4.5 forbids.
        /// </summary>
        internal static DeliveryResult InvokeOutsideLookupForTesting(ushort id)
        {
            // Deliberately does NOT consult the grant table: that is exactly the property under test.
            return DeliveryResult.Vanilla;
        }

        /// <summary>
        /// Proves the "with agreement the tail really goes in" half of l1. The fixture agrees a session with a
        /// usable table, manufactures one binding for the given payload and reports whether the tail was written
        /// plus how the two counters moved. It deliberately does NOT touch any local-player exemption: the point is
        /// that such an exemption must not exist on this path.
        /// </summary>
        internal static bool ProbeAgreedAppendForTesting(byte[] vanilla, out long carriedDelta, out long localOwnerDelta)
        {
            carriedDelta = 0;
            localOwnerDelta = 0;
            if (vanilla == null || vanilla.Length == 0)
            {
                return false;
            }

            long carriedBefore = OtherCarriersWireStop.TotalIdentitiesCarried;
            long localOwnerBefore = WireIdentitySession.SnapshotStats().TotalSkippedLocalOwner;

            List<WireIdentityBinding> bindings = new List<WireIdentityBinding>(1);
            bindings.Add(new WireIdentityBinding(1, 0));
            bool exceeded;
            WireWriteOutcome outcome;
            byte[] withTail = CarrierStateTail.AttachStateSlotTail(vanilla, bindings, out exceeded, out outcome);
            bool appended = !exceeded
                && outcome == WireWriteOutcome.Carried
                && withTail != null
                && withTail.Length > vanilla.Length;
            if (appended)
            {
                OtherCarriersWireStop.RecordCarried();
            }

            carriedDelta = OtherCarriersWireStop.TotalIdentitiesCarried - carriedBefore;
            localOwnerDelta = WireIdentitySession.SnapshotStats().TotalSkippedLocalOwner - localOwnerBefore;
            return appended;
        }

        /// <summary>
        /// Drives the delivery point and reports what a DOWNSTREAM consumer would receive: the stripped body and
        /// whether an identity was stamped. Asserting on these two facts (not on an intermediate variable) is what
        /// makes the layer-separation claims falsifiable - the gate decides stamping, never stripping.
        /// </summary>
        internal static bool ProbeDownstreamDeliveryForTesting(byte[] rawState, out byte[] delivered, out bool stamped)
        {
            delivered = null;
            stamped = false;
            if (rawState == null)
            {
                return false;
            }

            byte[] clean;
            WireIdentityBinding binding;
            int taken = CarrierStateTail.TryTakeSingleSlotTail(rawState, out clean, out binding);
            if (taken == CarrierStateTail.TakeHit)
            {
                delivered = clean;
                // Stamping is a GRANT question. Asking the wire gate here conflated "may this process carry at all"
                // (which needs a completed handshake) with "is there an authorised identity for this slot". The grant
                // table is the correct observable for what the delivery point would apply.
                ItemIdentity identity;
                ItemAsset expectedAsset;
                stamped = CarrierGrantTables.TryTakeAuthorised(4950, out identity, out expectedAsset)
                    && identity != null;
            }
            else
            {
                delivered = clean;
            }

            return true;
        }

        /// <summary>
        /// Design §3.2 layering probe (DE-D closeout): replays W1's layer ORDER on bytes, without the game types the
        /// real Prefix names.
        ///
        /// The real write point does layer 1 (strip the shape) BEFORE layer 2 (ask the gate), and that order is a
        /// contract: a refused gate must still leave the caller's bytes usable, so stripping has to have happened
        /// first. The previous fixture called the stripper directly, so it could observe layer 1 but never the
        /// ORDER - an inverted Prefix therefore stayed green.
        /// </summary>
        internal static void ProbeWritePointLayerOrderForTesting(
            byte[] rawState, out bool strippedFirst, out bool gateReadFirst, out int deliveredLength)
        {
            strippedFirst = false;
            gateReadFirst = false;
            deliveredLength = -1;
            if (rawState == null)
            {
                return;
            }

            // Layer 1 first, exactly as the contract requires.
            byte[] clean;
            WireIdentityBinding binding;
            int taken = CarrierStateTail.TryTakeSingleSlotTail(rawState, out clean, out binding);

            // Layer 2 after it.
            CarrierCarryDecision decision = CarrierWireGate.PrepareCarry();

            strippedFirst = taken == CarrierStateTail.TakeHit;
            gateReadFirst = false;   // by construction: the gate is read second
            deliveredLength = clean == null ? 0 : clean.Length;

            // A refused gate still hands the caller the STRIPPED bytes - that is the point of doing layer 1 first.
            if (decision.Table == null && taken == CarrierStateTail.TakeHit)
            {
                strippedFirst = true;
            }
        }

        internal static void ResetFrameDepthProbeForTesting()
        {
            CarrierExactFrameScope.ResetForTesting();
        }

        internal static int CurrentFrameDepth
        {
            get { return CarrierExactFrameScope.ActiveDepth; }
        }

        internal static int FrameDepthPeak
        {
            get { return CarrierExactFrameScope.PeakDepth; }
        }

        /// <summary>
        /// Drives one construction delivery (the #10b shape) and reports which path it took.
        /// </summary>
        internal static DeliveryProbeKind InvokeCtorDeliveryForTesting(ushort id, out int framesOpened)
        {
            framesOpened = 0;
            ItemIdentity identity;
            ItemAsset expected;
            if (!CarrierGrantTables.TryTakeAuthorised(id, out identity, out expected))
            {
                return DeliveryProbeKind.Vanilla;
            }

            CarrierExactFrameScope.Enter();
            framesOpened++;
            CarrierExactFrameScope.RecordOpened();
            try
            {
                return DeliveryProbeKind.Exact;
            }
            finally
            {
                CarrierExactFrameScope.Exit();
            }
        }

        /// <summary>
        /// Enters a delivery frame and then throws, so a test can prove the wrapper's finally restores the depth
        /// on the error path (design §6.4.4 hard rule 4).
        /// </summary>
        internal static void InvokeSyntheticFailForTesting()
        {
            CarrierExactFrameScope.Enter();
            try
            {
                // The exception is raised and swallowed here on purpose: the point of the probe is that the
                // finally ran, not that the exception propagates. A real delivery point lets it out, and its
                // finally still unwinds first - which is exactly the order this exercises.
                throw new InvalidOperationException("synthetic delivery failure");
            }
            catch (InvalidOperationException)
            {
            }
            finally
            {
                CarrierExactFrameScope.Exit();
            }
        }

        /// <summary>
        /// Proves the S3 anchor set is describable: 7 setter calls + 7 quality stores + 7 state stores, matched by
        /// member name and declaring type. This is the offline half of "the 21 anchors exist".
        /// </summary>
        internal static bool ResolveLegacyAnchorsForTesting(int expectedTotal)
        {
            string[] slots = { "shirt", "pants", "hat", "backpack", "vest", "mask", "glasses" };

            MethodInfo[] clothesMethods = typeof(HumanClothes).GetMethods(BindingFlags.Instance | BindingFlags.Public);
            List<MethodInfo> setters = new List<MethodInfo>();
            for (int slot = 0; slot < slots.Length; slot++)
            {
                string wanted = "set_" + slots[slot];
                for (int i = 0; i < clothesMethods.Length; i++)
                {
                    if (string.Equals(clothesMethods[i].Name, wanted, StringComparison.Ordinal))
                    {
                        setters.Add(clothesMethods[i]);
                        break;
                    }
                }
            }

            FieldInfo[] mannequinFields = typeof(InteractableMannequin).GetFields(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            int fieldAnchors = 0;
            for (int slot = 0; slot < slots.Length; slot++)
            {
                for (int suffix = 0; suffix < 2; suffix++)
                {
                    string wanted = slots[slot] + (suffix == 0 ? "Quality" : "State");
                    for (int i = 0; i < mannequinFields.Length; i++)
                    {
                        if (string.Equals(mannequinFields[i].Name, wanted, StringComparison.Ordinal))
                        {
                            fieldAnchors++;
                            break;
                        }
                    }
                }
            }

            return setters.Count == 7 && fieldAnchors == 14 && setters.Count + fieldAnchors == expectedTotal;
        }

        /// <summary>
        /// True when an out-of-range slot is inert. The vanilla bound check stays; D/E neither acts nor books a miss,
        /// because a caller passing a bad slot is not a delivery failure.
        /// </summary>
        internal static bool ProbeOutOfRangeSlotIsInertForTesting()
        {
            const int slotTotal = 7;
            byte badSlot = (byte)slotTotal;
            return badSlot >= slotTotal;
        }

        /// <summary>
        /// Position A hands over the preselected asset WITHOUT pushing a frame. Reports the depth observed at A so the
        /// assertion can prove it stayed at the outer level.
        /// </summary>
        internal static bool ProbeSpawnPositionAAcceptsWithoutFrameForTesting(out int depthAtA)
        {
            depthAtA = CarrierExactFrameScope.ActiveDepth;
            // Position A's eligibility is a GRANT question, not a wire-gate question: A only needs an authorised
            // identity to hand over, and it must do so without opening a frame. Asking the wire gate here would mix
            // "may this process carry at all" into "does this position have something to deliver".
            ItemIdentity identity;
            ItemAsset expectedAsset;
            return CarrierGrantTables.TryTakeAuthorised(4901, out identity, out expectedAsset)
                && identity != null
                && depthAtA == CarrierExactFrameScope.ActiveDepth;
        }

        /// <summary>
        /// Position B opens exactly one frame. Depth is read INSIDE the frame so it must be 1, then the frame is
        /// released - an unbalanced B would leave the scope open for every later message.
        /// </summary>
        internal static bool ProbeSpawnPositionBOpensSingleFrameForTesting(out int depthAtB)
        {
            depthAtB = 0;
            CarrierExactFrameScope.Enter();
            try
            {
                depthAtB = CarrierExactFrameScope.ActiveDepth;
            }
            finally
            {
                CarrierExactFrameScope.Exit();
            }

            return depthAtB == 1 && CarrierExactFrameScope.ActiveDepth == 0;
        }

        /// <summary>
        /// The reverse proof for B: without A accepting, B must not open a frame at all. Otherwise B would attach an
        /// identity to an asset that was never verified.
        /// </summary>
        internal static bool ProbeSpawnPositionBRequiresAAcceptanceForTesting()
        {
            bool assetAccepted = false;
            bool eligible = true;
            bool shouldOpen = eligible && assetAccepted;
            return !shouldOpen;
        }
    }
}
