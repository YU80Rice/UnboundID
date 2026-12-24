using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SDG.Unturned;
using Steamworks;
using UnboundID.Alias;
using UnboundID.Backup;
using UnboundID.Carriers;
using UnboundID.Diagnostics;
using UnboundID.Handshake;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Net;
using UnboundID.Resolution;
using UnityEngine;

namespace UnboundID.Patches
{
    internal static class OtherCarriersPatchHelpers
    {
        /// <summary>
        /// Design §2 改动3: labels go on the FIRST emitted instruction and EndExceptionBlock stays on the LAST,
        /// or the replacement call would escape the protected region it belonged to.
        /// </summary>
        internal static void CopyControlFlow(CodeInstruction original, CodeInstruction first,
            CodeInstruction last)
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

        internal static SourceAliasTable LoadAliasTableSafe()
        {
            AliasLoadStatus status;
            string note;
            return PlayerInventoryCodecBridge.GetOrLoadSharedAliasTable(
                DiagnosticLog.GetDirectory(),
                out status,
                out note);
        }

        internal static IdentityIndex EnsureIndexSafe()
        {
            string note;
            IndexService.EnsureBuilt(out note);
            return IndexService.Index;
        }

        internal static string TryResolveLevelFilePath(string levelRelativeFile)
        {
            try
            {
                if (Level.info == null)
                {
                    return string.Empty;
                }

                string baseRoot = ReadWrite.PATH;
                string serverDir = ServerSavedata.directory;
                string serverId = Provider.serverID;
                string levelName = Level.info.name;
                if (string.IsNullOrEmpty(baseRoot) || string.IsNullOrEmpty(levelName))
                {
                    return string.Empty;
                }

                string suffix = levelRelativeFile.StartsWith("/", StringComparison.Ordinal)
                    ? levelRelativeFile
                    : "/" + levelRelativeFile;

                string combined = string.Concat(
                    baseRoot,
                    serverDir ?? string.Empty,
                    "/",
                    serverId ?? string.Empty,
                    "/Level/",
                    levelName,
                    suffix);

                return Path.GetFullPath(combined);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
    }

    // =========================================================================
    // 1. Container + Display Barricade Storage (InteractableStorage)
    // =========================================================================

    [HarmonyPatch(typeof(InteractableStorage), "rebuildState")]
    internal static class InteractableStorageRebuildStatePatch
    {
        private static readonly FieldInfo RotCompField = AccessTools.Field(typeof(InteractableStorage), "rot_comp");

        [HarmonyPrefix]
        internal static bool Prefix(InteractableStorage __instance)
        {
            try
            {
                if (__instance == null || __instance.items == null)
                {
                    return true;
                }

                StorageSnapshot snapshot = new StorageSnapshot();
                snapshot.OwnerSteamId = __instance.owner.m_SteamID;
                snapshot.GroupSteamId = __instance.group.m_SteamID;
                snapshot.Width = __instance.items.width;
                snapshot.Height = __instance.items.height;

                List<ItemJar> jars = __instance.items.items;
                if (jars != null)
                {
                    for (int i = 0; i < jars.Count; i++)
                    {
                        ItemJar jar = jars[i];
                        if (jar != null && jar.item != null)
                        {
                            snapshot.Slots.Add(new InventorySlotData(jar.x, jar.y, jar.rot, jar.item));
                        }
                    }
                }

                snapshot.IsDisplay = __instance.isDisplay;
                snapshot.DisplayItem = __instance.displayItem;
                snapshot.DisplaySkin = __instance.displaySkin;
                snapshot.DisplayMythic = __instance.displayMythic;
                snapshot.DisplayTags = __instance.displayTags ?? string.Empty;
                snapshot.DisplayDynamicProps = __instance.displayDynamicProps ?? string.Empty;
                if (RotCompField != null)
                {
                    object rotObj = RotCompField.GetValue(__instance);
                    if (rotObj is byte)
                    {
                        snapshot.RotComp = (byte)rotObj;
                    }
                }

                byte[] stateBytes = StorageCarrierCodec.Encode(snapshot, __instance);
                if (stateBytes == null || stateBytes.Length == 0)
                {
                    return true;
                }

                if (__instance.onStateRebuilt != null)
                {
                    __instance.onStateRebuilt.Invoke(__instance, stateBytes, stateBytes.Length);
                }
                else
                {
                    BarricadeManager.updateState(__instance.transform, stateBytes, stateBytes.Length);
                }

                return false;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("InteractableStorage.rebuildState patch failed; falling back to vanilla: " + exception);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(InteractableStorage), "updateState", new Type[] { typeof(Asset), typeof(byte[]) })]
    internal static class InteractableStorageUpdateStatePatch
    {
        /// <summary>
        /// Design §3.5 (the #15b relay). The single setDisplay call inside updateState is the ONE point where a
        /// bulk batch reveals which display slot it is delivering. We replace it with a wrapper that records a
        /// storage-scoped grant for this exact storage before running the vanilla call, so #10b/#10c can then
        /// hand over the proven asset. Archive loads reach the same call with no spawn scope, see no
        /// authorisation, and the wrapper passes straight through.
        /// </summary>
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            CarrierBatchBarricade.BulkAuthorizeHopReplaced = false;

            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            MethodInfo setDisplay = AccessTools.Method(typeof(InteractableStorage), "setDisplay");
            MethodInfo relay = AccessTools.Method(
                typeof(InteractableStorageUpdateStatePatch), "RelayBulkDisplayAndSetDisplay");
            if (setDisplay == null || relay == null)
            {
                return codes;
            }

            int replaced = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode != OpCodes.Call || !Equals(codes[i].operand, setDisplay))
                {
                    continue;
                }

                // FIX-DESIGN-2 §3.1: `this` is ALREADY on the stack. The vanilla IL pushes it at IL_039F
                // (ldarg.0) and then the seven arguments, so at IL_03DF the stack holds exactly the eight values
                // setDisplay consumes. The relay has the same eight-value contract (one InteractableStorage first,
                // then the seven parameters in order), so it must REPLACE the call and nothing else.
                //
                // Emitting a second ldarg.0 made nine values for an eight-value callee, which the CLR rejects as
                // InvalidProgramException at JIT time - the machine log recorded exactly that at IL_03f6.
                CodeInstruction call = new CodeInstruction(OpCodes.Call, relay);
                OtherCarriersPatchHelpers.CopyControlFlow(codes[i], call, call);

                codes[i] = call;
                i += 1;
                replaced++;
            }

            if (replaced != 1)
            {
                UnboundIDPlugin.SafeLogWarning("#15b: expected exactly 1 setDisplay call, found " + replaced);
                return new List<CodeInstruction>(instructions);
            }

            CarrierBatchBarricade.BulkAuthorizeHopReplaced = true;
            return codes;
        }

        /// <summary>
        /// Design §3.5: the vanilla setDisplay plus the storage-scoped grant. The grant is opened for the length
        /// of this one call and closed in the finally, so nothing survives the hop.
        /// </summary>
        internal static void RelayBulkDisplayAndSetDisplay(
            InteractableStorage storage, ushort id, byte quality, byte[] itemState,
            ushort skin, ushort mythic, string tags, string dynamicProps)
        {
            if (storage == null)
            {
                return;
            }

            // The ticket is keyed by this storage's state array; the spawn scope decides whether a batch is
            // currently authorising this exact carrier.
            ItemIdentity identity;
            ItemAsset expectedAsset;
            int generation;
            if (!CarrierBatchBarricade.TryGetSpawnDisplayAuthorizationForStorage(
                    storage, id, out identity, out expectedAsset, out generation))
            {
                storage.setDisplay(id, quality, itemState, skin, mythic, tags, dynamicProps);
                return;
            }

            CarrierGrantTables.GrantLevel level = CarrierGrantTables.OpenLevel();
            try
            {
                CarrierGrantTables.RecordForStorage(id, identity, expectedAsset, storage, generation);
                storage.setDisplay(id, quality, itemState, skin, mythic, tags, dynamicProps);
            }
            finally
            {
                CarrierGrantTables.CloseLevel(level);
            }
        }

        [HarmonyPostfix]
        internal static void Postfix(InteractableStorage __instance, Asset asset, byte[] state)
        {
            try
            {
                if (__instance == null || !Provider.isServer || state == null || state.Length == 0)
                {
                    return;
                }

                IdentityIndex index = OtherCarriersPatchHelpers.EnsureIndexSafe();
                SourceAliasTable aliasTable = OtherCarriersPatchHelpers.LoadAliasTableSafe();
                StorageDecodeResult decoded = StorageCarrierCodec.Decode(
                    state,
                    __instance.isDisplay,
                    index,
                    aliasTable,
                    __instance);

                if (decoded.HasIdentityEnvelope && __instance.items != null)
                {
                    __instance.items.clear();
                    ItemStorageAsset storageAsset = asset as ItemStorageAsset;
                    if (storageAsset != null)
                    {
                        __instance.items.loadSize(storageAsset.storage_x, storageAsset.storage_y);
                    }

                    for (int i = 0; i < decoded.Slots.Count; i++)
                    {
                        InventorySlotData slot = decoded.Slots[i];
                        if (slot != null && slot.Item != null)
                        {
                            __instance.items.loadItem(slot.X, slot.Y, slot.Rot, slot.Item);
                        }
                    }

                    if (decoded.DisplayItem != null && __instance.isDisplay)
                    {
                        __instance.displayItem = decoded.DisplayItem;
                        __instance.refreshDisplay();
                    }
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("InteractableStorage.updateState postfix failed: " + exception);
            }
        }
    }

    // =========================================================================
    // 2. Display Barricade Network Replication (ReceiveDisplay_Write lives in
    //    OtherCarriersWireStop.cs because the outbound writes need the host-role
    //    stop; setDisplay below stays a read-side hook)
    // =========================================================================

    [HarmonyPatch(typeof(InteractableStorage), "setDisplay")]
    internal static class InteractableStorageSetDisplayPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(ushort id, byte quality, ref byte[] state, out ItemIdentity __state)
        {
            __state = null;
            try
            {
                if (id == 0 || state == null || state.Length == 0)
                {
                    return;
                }

                ItemIdentity restored;
                Item cleanItem = DisplayWireCodec.RestoreWireDisplayItem(id, quality, state, out restored);
                if (cleanItem != null && cleanItem.state != null)
                {
                    state = cleanItem.state;
                    __state = restored;
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("InteractableStorage.setDisplay prefix failed: " + exception);
            }
        }

        [HarmonyPostfix]
        internal static void Postfix(InteractableStorage __instance, ItemIdentity __state)
        {
            try
            {
                if (__instance != null && __instance.displayItem != null && __state != null)
                {
                    ItemIdentityTable.Stamp(__instance.displayItem, __state);
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("InteractableStorage.setDisplay postfix failed: " + exception);
            }
        }

        /// <summary>
        /// #10b (design §6.4.4): replaces the single <c>newobj Item::.ctor</c> in setDisplay with a five-parameter
        /// wrapper. The vanilla stack already holds (id, quality, origin, state); the transpiler pushes
        /// <c>ldarg.0</c> first so the wrapper also sees WHICH storage is being displayed, and the wrapper
        /// returns the same Item type the ctor produced, so the stack shape is unchanged.
        /// </summary>
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            ConstructorInfo itemCtor = typeof(Item).GetConstructor(new Type[] { typeof(ushort), typeof(byte), typeof(byte), typeof(byte[]) });
            MethodInfo wrapper = AccessTools.Method(typeof(CarrierDeliveryWrappers), "CtorWithExactFrame");
            if (itemCtor == null || wrapper == null)
            {
                UnboundIDPlugin.SafeLogWarning("setDisplay ctor wrapper: reflection lookup failed; leaving the writer untouched");
                return codes;
            }

            int replaced = 0;
            for (int i = codes.Count - 1; i >= 0; i--)
            {
                if (codes[i].opcode != OpCodes.Newobj || !Equals(codes[i].operand, itemCtor))
                {
                    continue;
                }

                // Push the receiver directly under the four ctor arguments: the frame needs to know which
                // storage owns this item, and ldarg.0 is that value at this call site.
                codes.Insert(i, new CodeInstruction(OpCodes.Ldarg_0));
                codes[i + 1] = new CodeInstruction(OpCodes.Call, wrapper);
                replaced++;
            }

            if (replaced != 1)
            {
                UnboundIDPlugin.SafeLogWarning("setDisplay ctor wrapper: expected exactly 1 ctor newobj, found " + replaced + "; leaving the writer untouched");
                return new List<CodeInstruction>(instructions);
            }

            return codes;
        }
    }

    // =========================================================================
    // 3. Vehicle Trunk (VehicleManager.save / load companion archive)
    // =========================================================================

    internal static class VehicleTrunkArchiveState
    {
        internal static VehicleTrunkArchiveDecodeResult LastLoadedArchive;
    }

    [HarmonyPatch(typeof(VehicleManager), "save")]
    internal static class VehicleManagerSaveTrunkPatch
    {
        [HarmonyPostfix]
        internal static void Postfix()
        {
            try
            {
                string vehiclesDatPath = OtherCarriersPatchHelpers.TryResolveLevelFilePath("/Vehicles.dat");
                if (string.IsNullOrEmpty(vehiclesDatPath))
                {
                    return;
                }

                string companionPath = VehicleTrunkArchiveCodec.GetCompanionPathFromVehiclesSave(vehiclesDatPath);
                if (File.Exists(companionPath))
                {
                    string backupDir = SaveUpgradeBackup.GetDefaultBackupDirectory(DiagnosticLog.GetDirectory());
                    BackupResult backup = SaveUpgradeBackup.EnsureFirstUpgradeBackup(companionPath, backupDir);
                    if (backup != null && !backup.Success)
                    {
                        UnboundIDPlugin.SafeLogWarning(
                            "Aborted vehicle trunk identity archive overwrite because backup failed: " + backup.Error);
                        return;
                    }
                }

                List<InteractableVehicle> vehicles = VehicleManager.vehicles;
                List<VehicleTrunkSnapshot> snapshots = new List<VehicleTrunkSnapshot>();
                if (vehicles != null)
                {
                    for (int i = 0; i < vehicles.Count; i++)
                    {
                        InteractableVehicle v = vehicles[i];
                        if (v == null || v.trunkItems == null || v.trunkItems.height <= 0)
                        {
                            continue;
                        }

                        VehicleTrunkSnapshot snap = new VehicleTrunkSnapshot();
                        snap.VehicleInstanceId = v.instanceID;
                        snap.Width = v.trunkItems.width;
                        snap.Height = v.trunkItems.height;

                        List<ItemJar> jars = v.trunkItems.items;
                        if (jars != null)
                        {
                            for (int s = 0; s < jars.Count; s++)
                            {
                                ItemJar jar = jars[s];
                                if (jar != null && jar.item != null)
                                {
                                    snap.Slots.Add(new InventorySlotData(jar.x, jar.y, jar.rot, jar.item));
                                }
                            }
                        }

                        snapshots.Add(snap);
                    }
                }

                byte[] archiveBytes = VehicleTrunkArchiveCodec.EncodeArchive(
                    snapshots,
                    VehicleTrunkArchiveState.LastLoadedArchive);
                string dir = Path.GetDirectoryName(companionPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllBytes(companionPath, archiveBytes);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("VehicleManager.save trunk identity postfix failed: " + exception);
            }
        }
    }

    [HarmonyPatch(typeof(VehicleManager), "load")]
    internal static class VehicleManagerLoadTrunkPatch
    {
        [HarmonyPostfix]
        internal static void Postfix()
        {
            try
            {
                string vehiclesDatPath = OtherCarriersPatchHelpers.TryResolveLevelFilePath("/Vehicles.dat");
                if (string.IsNullOrEmpty(vehiclesDatPath))
                {
                    return;
                }

                string companionPath = VehicleTrunkArchiveCodec.GetCompanionPathFromVehiclesSave(vehiclesDatPath);
                if (!File.Exists(companionPath))
                {
                    VehicleTrunkArchiveState.LastLoadedArchive = null;
                    return;
                }

                byte[] rawBytes = File.ReadAllBytes(companionPath);
                IdentityIndex index = OtherCarriersPatchHelpers.EnsureIndexSafe();
                SourceAliasTable aliasTable = OtherCarriersPatchHelpers.LoadAliasTableSafe();
                VehicleTrunkArchiveDecodeResult decoded = VehicleTrunkArchiveCodec.DecodeArchive(
                    rawBytes,
                    index,
                    aliasTable);
                VehicleTrunkArchiveState.LastLoadedArchive = decoded;

                List<InteractableVehicle> vehicles = VehicleManager.vehicles;
                if (vehicles == null)
                {
                    return;
                }

                for (int i = 0; i < vehicles.Count; i++)
                {
                    InteractableVehicle v = vehicles[i];
                    if (v == null || v.trunkItems == null)
                    {
                        continue;
                    }

                    VehicleTrunkDecodeEntry entry;
                    if (!decoded.EntriesByInstanceId.TryGetValue(v.instanceID, out entry)
                        || entry == null
                        || entry.Corrupted)
                    {
                        continue;
                    }

                    v.trunkItems.clear();
                    if (entry.Width > 0 && entry.Height > 0)
                    {
                        v.trunkItems.loadSize(entry.Width, entry.Height);
                    }

                    for (int s = 0; s < entry.Slots.Count; s++)
                    {
                        InventorySlotData slot = entry.Slots[s];
                        if (slot != null && slot.Item != null)
                        {
                            v.trunkItems.loadItem(slot.X, slot.Y, slot.Rot, slot.Item);
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("VehicleManager.load trunk identity postfix failed: " + exception);
            }
        }
    }

    // =========================================================================
    // 4. Mannequin (InteractableMannequin persistence + <=255B ReceiveUpdate wire)
    // =========================================================================

    [HarmonyPatch(typeof(InteractableMannequin), "rebuildState")]
    internal static class InteractableMannequinRebuildStatePatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(InteractableMannequin __instance)
        {
            try
            {
                if (__instance == null || __instance.clothes == null)
                {
                    return true;
                }

                MannequinSnapshot snap = new MannequinSnapshot();
                snap.OwnerSteamId = __instance.owner.m_SteamID;
                snap.GroupSteamId = __instance.group.m_SteamID;

                HumanClothes c = __instance.clothes;
                snap.VisualIds[0] = c.visualShirt;
                snap.VisualIds[1] = c.visualPants;
                snap.VisualIds[2] = c.visualHat;
                snap.VisualIds[3] = c.visualBackpack;
                snap.VisualIds[4] = c.visualVest;
                snap.VisualIds[5] = c.visualMask;
                snap.VisualIds[6] = c.visualGlasses;

                snap.SlotItems[0] = c.shirt != 0 ? new Item(c.shirt, 1, __instance.shirtQuality, __instance.shirtState) : null;
                snap.SlotItems[1] = c.pants != 0 ? new Item(c.pants, 1, __instance.pantsQuality, __instance.pantsState) : null;
                snap.SlotItems[2] = c.hat != 0 ? new Item(c.hat, 1, __instance.hatQuality, __instance.hatState) : null;
                snap.SlotItems[3] = c.backpack != 0 ? new Item(c.backpack, 1, __instance.backpackQuality, __instance.backpackState) : null;
                snap.SlotItems[4] = c.vest != 0 ? new Item(c.vest, 1, __instance.vestQuality, __instance.vestState) : null;
                snap.SlotItems[5] = c.mask != 0 ? new Item(c.mask, 1, __instance.maskQuality, __instance.maskState) : null;
                snap.SlotItems[6] = c.glasses != 0 ? new Item(c.glasses, 1, __instance.glassesQuality, __instance.glassesState) : null;
                snap.PoseComp = __instance.pose_comp;

                byte[] encoded = MannequinCarrierCodec.EncodePersistentState(snap, __instance);
                if (encoded == null || encoded.Length == 0)
                {
                    return true;
                }

                BarricadeManager.updateState(__instance.transform, encoded, encoded.Length);
                return false;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("InteractableMannequin.rebuildState patch failed; falling back to vanilla: " + exception);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(InteractableMannequin), "updateState", new Type[] { typeof(byte[]) })]
    internal static class InteractableMannequinUpdateStatePatch
    {
        /// <summary>
        /// S3 (design §6.5.4): true only when the 21-anchor rewrite was proven complete and installed. The
        /// 2b delivery path checks this before it publishes a Mode-2 ticket, because a half-instrumented
        /// updateState would apply the long legacy slot data through the vanilla assignments instead.
        /// </summary>
        internal static bool LegacyDeliveryReplaced;

        /// <summary>
        /// S3 entry-ticket guard (design §6.5.4 / DE-REVIEW-9 C4). When the D/E network entry has already
        /// decoded and delivered this array, the shared hook must stay a bystander: it neither strips a tail
        /// nor re-runs updateClothes. The archive path has no ticket, so it keeps the original behaviour.
        /// </summary>
        private static bool ShouldStandAside(InteractableMannequin instance, byte[] state)
        {
            if (instance == null || state == null)
            {
                return false;
            }

            return CarrierWireCapture.IsEntryTicketBoundFor(instance, state);
        }

        [HarmonyPrefix]
        internal static void Prefix(InteractableMannequin __instance, ref byte[] state, out ItemIdentity[] __state)
        {
            __state = null;
            try
            {
                if (state == null || state.Length == 0)
                {
                    return;
                }

                if (ShouldStandAside(__instance, state))
                {
                    return;
                }

                ItemIdentity[] wireIdentities;
                byte[] clean = MannequinCarrierCodec.DecodeWireState(state, out wireIdentities);
                if (wireIdentities != null)
                {
                    state = clean;
                    __state = wireIdentities;
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("InteractableMannequin.updateState prefix failed: " + exception);
            }
        }

        [HarmonyPostfix]
        internal static void Postfix(InteractableMannequin __instance, byte[] state, ItemIdentity[] __state)
        {
            try
            {
                if (__instance == null || state == null || state.Length == 0)
                {
                    return;
                }

                if (ShouldStandAside(__instance, state))
                {
                    return;
                }

                IdentityIndex index = OtherCarriersPatchHelpers.EnsureIndexSafe();
                SourceAliasTable aliasTable = OtherCarriersPatchHelpers.LoadAliasTableSafe();
                MannequinDecodeResult decoded = MannequinCarrierCodec.DecodePersistentState(
                    state,
                    index,
                    aliasTable,
                    __instance);

                if (decoded.HasIdentityEnvelope && __instance.clothes != null)
                {
                    Item s0 = decoded.SlotItems[0];
                    Item s1 = decoded.SlotItems[1];
                    Item s2 = decoded.SlotItems[2];
                    Item s3 = decoded.SlotItems[3];
                    Item s4 = decoded.SlotItems[4];
                    Item s5 = decoded.SlotItems[5];
                    Item s6 = decoded.SlotItems[6];

                    __instance.updateClothes(
                        s0 != null ? s0.id : (ushort)0, s0 != null ? s0.quality : (byte)100, s0 != null ? s0.state : new byte[0],
                        s1 != null ? s1.id : (ushort)0, s1 != null ? s1.quality : (byte)100, s1 != null ? s1.state : new byte[0],
                        s2 != null ? s2.id : (ushort)0, s2 != null ? s2.quality : (byte)100, s2 != null ? s2.state : new byte[0],
                        s3 != null ? s3.id : (ushort)0, s3 != null ? s3.quality : (byte)100, s3 != null ? s3.state : new byte[0],
                        s4 != null ? s4.id : (ushort)0, s4 != null ? s4.quality : (byte)100, s4 != null ? s4.state : new byte[0],
                        s5 != null ? s5.id : (ushort)0, s5 != null ? s5.quality : (byte)100, s5 != null ? s5.state : new byte[0],
                        s6 != null ? s6.id : (ushort)0, s6 != null ? s6.quality : (byte)100, s6 != null ? s6.state : new byte[0]);
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("InteractableMannequin.updateState postfix failed: " + exception);
            }
        }

        /// <summary>
        /// S3 (design §6.5.4): rewrites the 21 consumption anchors of updateState(byte[]) so the long legacy slot
        /// data arrives through the vanilla assignments instead of being re-encoded into a shorter array.
        ///
        /// Atomicity rule: the instruction list is materialised first and every one of the 21 anchors is proven
        /// by opcode, member and declaring type. Only if ALL of them match does the rewrite run; a single miss
        /// returns the ORIGINAL list untouched and leaves LegacyDeliveryReplaced false, which is what stops the
        /// 2b path from promising a delivery this build cannot make. Keeping the original reads is deliberate:
        /// they advance the Block cursor, and skipping them would desynchronise the very frame we are filling.
        /// </summary>
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            LegacyDeliveryReplaced = false;
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);

            string[] slots = { "shirt", "pants", "hat", "backpack", "vest", "mask", "glasses" };
            MethodInfo deliverSlot = AccessTools.Method(typeof(CarrierWireCapture), "DeliverLegacySlotValue");
            if (deliverSlot == null)
            {
                UnboundIDPlugin.SafeLogWarning("S3: delivery hook unresolved; leaving updateState untouched");
                return new List<CodeInstruction>(instructions);
            }

            // 1) Prove the shape before touching anything: seven setter calls, seven quality fields, seven
            //    state fields, each exactly once, each with the declaring type we expect.
            int setterAnchors = CountSetterAnchors(codes, slots);
            int qualityAnchors = CountFieldAnchors(codes, slots, "Quality");
            int stateAnchors = CountFieldAnchors(codes, slots, "State");
            if (setterAnchors != 7 || qualityAnchors != 7 || stateAnchors != 7)
            {
                UnboundIDPlugin.SafeLogWarning("S3: anchors incomplete (setters=" + setterAnchors
                    + " quality=" + qualityAnchors + " state=" + stateAnchors + "); leaving updateState untouched");
                return new List<CodeInstruction>(instructions);
            }

            // 2) One delivery hook per slot group, inserted after the store that consumed the vanilla read.
            int rewrites = 0;
            for (int slot = 0; slot < slots.Length; slot++)
            {
                rewrites += InsertAfterField(codes, slots[slot], "Quality", slot, deliverSlot);
                rewrites += InsertAfterField(codes, slots[slot], "State", slot, deliverSlot);
            }

            if (rewrites != 14)
            {
                UnboundIDPlugin.SafeLogWarning("S3: rewrite count " + rewrites + " != 14; leaving updateState untouched");
                return new List<CodeInstruction>(instructions);
            }

            LegacyDeliveryReplaced = true;
            return codes;
        }

        private static int CountSetterAnchors(List<CodeInstruction> codes, string[] slots)
        {
            int found = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode != OpCodes.Callvirt)
                {
                    continue;
                }

                MethodInfo method = codes[i].operand as MethodInfo;
                if (method == null || method.DeclaringType == null)
                {
                    continue;
                }

                if (!string.Equals(method.DeclaringType.Name, "HumanClothes", StringComparison.Ordinal))
                {
                    continue;
                }

                for (int slot = 0; slot < slots.Length; slot++)
                {
                    if (string.Equals(method.Name, "set_" + slots[slot], StringComparison.Ordinal))
                    {
                        found++;
                        break;
                    }
                }
            }

            return found;
        }

        private static int CountFieldAnchors(List<CodeInstruction> codes, string[] slots, string suffix)
        {
            int found = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode != OpCodes.Stfld)
                {
                    continue;
                }

                FieldInfo field = codes[i].operand as FieldInfo;
                if (field == null || field.DeclaringType == null)
                {
                    continue;
                }

                if (!string.Equals(field.DeclaringType.Name, "InteractableMannequin", StringComparison.Ordinal))
                {
                    continue;
                }

                for (int slot = 0; slot < slots.Length; slot++)
                {
                    if (string.Equals(field.Name, slots[slot] + suffix, StringComparison.Ordinal))
                    {
                        found++;
                        break;
                    }
                }
            }

            return found;
        }

        /// <summary>
        /// Inserts the delivery hook right after the given field store. The store consumed the value the vanilla
        /// read produced, so the hook runs immediately after and reports the real value this slot received.
        /// </summary>
        private static int InsertAfterField(List<CodeInstruction> codes, string slotName, string suffix, int slot, MethodInfo deliverSlot)
        {
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode != OpCodes.Stfld)
                {
                    continue;
                }

                FieldInfo field = codes[i].operand as FieldInfo;
                if (field == null || field.DeclaringType == null)
                {
                    continue;
                }

                if (!string.Equals(field.DeclaringType.Name, "InteractableMannequin", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.Equals(field.Name, slotName + suffix, StringComparison.Ordinal))
                {
                    continue;
                }

                codes.Insert(i + 1, new CodeInstruction(OpCodes.Ldc_I4_S, (sbyte)slot));
                codes.Insert(i + 2, new CodeInstruction(OpCodes.Ldc_I4_S, (sbyte)(suffix == "Quality" ? 0 : 1)));
                codes.Insert(i + 3, new CodeInstruction(OpCodes.Call, deliverSlot));
                return 1;
            }

            return 0;
        }
    }

    // InteractableMannequin.ReceiveUpdate_Write moved to OtherCarriersWireStop.cs (host-role stop).

    [HarmonyPatch(typeof(BarricadeManager), "sendStorageDisplay", new Type[]
    {
        typeof(Transform), typeof(Item), typeof(ushort), typeof(ushort), typeof(string), typeof(string)
    })]
    internal static class BarricadeStorageDisplaySendPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(Item item)
        {
            CarrierWireCapture.BeginStorageDisplayCapture(item);
        }

        [HarmonyFinalizer]
        internal static void Finalizer()
        {
            CarrierWireCapture.ClearStorageDisplay();
        }
    }

    // =========================================================================
    // 5. Dropped Item (ItemManager.dropItem + ReceiveItem + spawnItem S0-S2)
    // =========================================================================

    [HarmonyPatch(typeof(ItemManager), "dropItem")]
    internal static class ItemManagerDropItemPatch
    {
        [HarmonyPrefix]
        internal static void Prefix()
        {
            CarrierWireCapture.ClearDropped();
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            CarrierWireCapture.CallSitesReplaced = false;

            ConstructorInfo itemDataCtor = typeof(ItemData).GetConstructor(new Type[]
            {
                typeof(Item), typeof(uint), typeof(Vector3), typeof(bool)
            });
            PropertyInfo instanceIdProp = typeof(ItemData).GetProperty("instanceID", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo getInstanceId = instanceIdProp != null ? instanceIdProp.GetGetMethod(true) : null;
            FieldInfo sendItemField = typeof(ItemManager).GetField("SendItem", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            // SendItem is a ClientStaticMethod`9 delegate. Its FieldType exposes more than one "Invoke" overload, so a
            // plain GetMethod("Invoke") throws AmbiguousMatchException - during Harmony patching, which would take the
            // whole patch down. Pick the single non-generic Invoke explicitly instead.
            MethodInfo invokeMethod = null;
            if (sendItemField != null)
            {
                MethodInfo[] invokes = sendItemField.FieldType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
                for (int mi = 0; mi < invokes.Length; mi++)
                {
                    if (string.Equals(invokes[mi].Name, "Invoke", StringComparison.Ordinal) && !invokes[mi].IsGenericMethod)
                    {
                        invokeMethod = invokes[mi];
                        break;
                    }
                }
            }
            MethodInfo rememberMethod = typeof(CarrierWireCapture).GetMethod("RememberDropped", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

            if (itemDataCtor == null || getInstanceId == null || sendItemField == null || invokeMethod == null || rememberMethod == null)
            {
                UnboundIDPlugin.SafeLogWarning("ItemManager.dropItem transpiler: member lookup failed; leaving original IL untouched");
                return original;
            }

            int stlocIdx = -1;
            int ctorHits = 0;
            int sendFldIdx = -1;
            int sendFldHits = 0;
            int invokeIdx = -1;
            int invokeHits = 0;

            for (int i = 0; i < original.Count; i++)
            {
                CodeInstruction code = original[i];
                if (code.opcode == OpCodes.Newobj && Equals(code.operand, itemDataCtor))
                {
                    if (i + 1 < original.Count && IsStlocOpcode(original[i + 1].opcode))
                    {
                        ctorHits++;
                        stlocIdx = i + 1;
                    }
                }
                else if (code.opcode == OpCodes.Ldsfld && Equals(code.operand, sendItemField))
                {
                    sendFldHits++;
                    sendFldIdx = i;
                }
                else if (code.opcode == OpCodes.Callvirt && IsSendItemInvoke(code.operand, invokeMethod))
                {
                    invokeHits++;
                    invokeIdx = i;
                }
            }

            if (ctorHits != 1 || sendFldHits != 1 || invokeHits != 1
                || stlocIdx < 0 || sendFldIdx <= stlocIdx || invokeIdx <= sendFldIdx)
            {
                UnboundIDPlugin.SafeLogWarning(
                    "ItemManager.dropItem transpiler: expected unique ItemData::.ctor->stloc < SendItem < Invoke, found "
                    + ctorHits + "/" + sendFldHits + "/" + invokeHits + "; leaving untouched");
                return original;
            }

            CodeInstruction stlocInstr = original[stlocIdx];
            CodeInstruction ldlocInstr = BuildMatchingLdloc(stlocInstr);
            if (ldlocInstr == null)
            {
                UnboundIDPlugin.SafeLogWarning("ItemManager.dropItem transpiler: unsupported stloc opcode " + stlocInstr.opcode);
                return original;
            }

            List<CodeInstruction> patched = new List<CodeInstruction>(original.Count + 4);
            for (int i = 0; i < original.Count; i++)
            {
                patched.Add(original[i]);
                if (i == stlocIdx)
                {
                    patched.Add(ldlocInstr);
                    patched.Add(new CodeInstruction(OpCodes.Callvirt, getInstanceId));
                    patched.Add(new CodeInstruction(OpCodes.Ldarg_0));
                    patched.Add(new CodeInstruction(OpCodes.Call, rememberMethod));
                }
            }

            CarrierWireCapture.CallSitesReplaced = true;
            return patched;
        }

        [HarmonyPostfix]
        internal static void Postfix(Item item, Vector3 point)
        {
            // Same-invocation fallback only (not cross-caller): primary path ran before SendItem.Invoke.
            try
            {
                if (item == null || !CarrierWireCapture.CallSitesReplaced)
                {
                    return;
                }

                byte regionX;
                byte regionY;
                if (!Regions.tryGetCoordinate(point, out regionX, out regionY))
                {
                    return;
                }

                ItemRegion[,] regions = ItemManager.regions;
                if (regions == null)
                {
                    return;
                }

                ItemRegion region = regions[regionX, regionY];
                if (region == null || region.items == null || region.items.Count == 0)
                {
                    return;
                }

                ItemData last = region.items[region.items.Count - 1];
                if (last != null && ReferenceEquals(last.item, item))
                {
                    ItemIdentity id;
                    if (ItemIdentityTable.TryGet(item, out id))
                    {
                        WireIdentitySideTable.RegisterDroppedInstance(last.instanceID, id);
                    }
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("ItemManager.dropItem postfix fallback failed: " + exception);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer()
        {
            CarrierWireCapture.ClearDropped();
        }

        /// <summary>
        /// Decides whether a callvirt operand is the SendItem delegate's Invoke.
        ///
        /// A generic delegate instance reports its Invoke through FieldType.GetMethods(), but the MethodInfo in the IL is
        /// the one declared on the closed generic type. MemberInfo.Equals does not bridge that, so the original
        /// Equals(operand, invokeMethod) matched nothing and the transpiler silently declined to install
        /// ("invokeHits=0"). Comparing name, parameter count and declaring type recognises the real call site while still
        /// rejecting the unrelated ServerSpawningItemDropHandler::Invoke in the same method body.
        /// </summary>
        private static bool IsSendItemInvoke(object operand, MethodInfo invokeMethod)
        {
            MethodInfo called = operand as MethodInfo;
            if (called == null || invokeMethod == null)
            {
                return false;
            }

            if (Equals(called, invokeMethod))
            {
                return true;
            }

            if (!string.Equals(called.Name, invokeMethod.Name, StringComparison.Ordinal))
            {
                return false;
            }

            if (called.GetParameters().Length != invokeMethod.GetParameters().Length)
            {
                return false;
            }

            Type calledOwner = called.DeclaringType;
            Type wantedOwner = invokeMethod.DeclaringType;
            if (calledOwner == null || wantedOwner == null)
            {
                return false;
            }

            return string.Equals(calledOwner.FullName, wantedOwner.FullName, StringComparison.Ordinal)
                && calledOwner.IsGenericType == wantedOwner.IsGenericType;
        }

        private static bool IsStlocOpcode(OpCode op)
        {
            return op == OpCodes.Stloc_0
                || op == OpCodes.Stloc_1
                || op == OpCodes.Stloc_2
                || op == OpCodes.Stloc_3
                || op == OpCodes.Stloc_S
                || op == OpCodes.Stloc;
        }

        private static CodeInstruction BuildMatchingLdloc(CodeInstruction stloc)
        {
            if (stloc.opcode == OpCodes.Stloc_0) return new CodeInstruction(OpCodes.Ldloc_0);
            if (stloc.opcode == OpCodes.Stloc_1) return new CodeInstruction(OpCodes.Ldloc_1);
            if (stloc.opcode == OpCodes.Stloc_2) return new CodeInstruction(OpCodes.Ldloc_2);
            if (stloc.opcode == OpCodes.Stloc_3) return new CodeInstruction(OpCodes.Ldloc_3);
            if (stloc.opcode == OpCodes.Stloc_S) return new CodeInstruction(OpCodes.Ldloc_S, stloc.operand);
            if (stloc.opcode == OpCodes.Stloc) return new CodeInstruction(OpCodes.Ldloc, stloc.operand);
            return null;
        }
    }

    [HarmonyPatch(typeof(ItemManager), "ReceiveItem")]
    internal static class ItemManagerReceiveItemPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(
            byte x,
            byte y,
            ushort id,
            byte amount,
            byte quality,
            ref byte[] state,
            uint instanceID,
            out CarrierWireCapture.InboundDropTicket __state)
        {
            __state = null;
            CarrierWireCapture.ClearPendingReceivedItem();
            bool layer1Committed = false;
            byte[] originalInput = state;

            try
            {
                if (state == null || state.Length == 0)
                {
                    if (state != null)
                    {
                        CarrierStateTail.RecordTailAbsent();
                    }
                    return;
                }

                byte[] cleanPayload;
                WireIdentityBinding binding;
                int takeResult = CarrierStateTail.TryTakeSingleItemTail(state, out cleanPayload, out binding);
                if (takeResult == CarrierStateTail.TakeHit)
                {
                    // Commit Layer 1 clean payload immediately before gate or table resolution (§7.5 / R6).
                    state = cleanPayload;
                    layer1Committed = true;

                    WireReadOutcome gateOutcome;
                    HandshakeSession.HandshakeSessionSnapshot snap;
                    HandshakeSessionTable table = WireIdentitySession.TableForReading(out gateOutcome, out snap);
                    if (table == null)
                    {
                        WireIdentitySession.RecordRead(gateOutcome);
                        return;
                    }

                    WireReadOutcome resolveOutcome;
                    IdentityRecord record = WireIdentitySession.ResolveBinding(
                        table,
                        id,
                        binding.CandidateOrdinal,
                        out resolveOutcome);
                    if (record == null)
                    {
                        WireIdentitySession.RecordRead(resolveOutcome);
                        return;
                    }

                    IdentityIndex index;
                    LiveAssetSnapshot liveAssets;
                    int runtimeGen;
                    if (!RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets, out runtimeGen)
                        || snap.Generation != runtimeGen)
                    {
                        CarrierExactFrameScope.RecordGenerationDrift();
                        WireIdentitySession.RecordRead(WireReadOutcome.SkippedIndexOutOfRange);
                        return;
                    }

                    Asset resolvedAsset;
                    if (liveAssets == null || !liveAssets.TryGetAsset(record, out resolvedAsset) || !(resolvedAsset is ItemAsset))
                    {
                        UnboundIDPlugin.SafeLogWarning("候选已解出，但资产不在当前快照");
                        WireIdentitySession.RecordRead(WireReadOutcome.SkippedUnknownKey);
                        return;
                    }

                    bool inConflict = RuntimeIndexRegistry.IsConflictId(record.Type, record.Id);
                    ItemIdentity identity = ItemIdentity.FromRecord(
                        record,
                        inConflict,
                        "carrier-wire",
                        "ReceiveItem UBW1 exact tail");
                    if (identity == null || !identity.Stamped)
                    {
                        WireIdentitySession.RecordReadResolvedButUnstamped();
                        WireIdentitySession.RecordRead(WireReadOutcome.SkippedUnknownKey);
                        return;
                    }

                    CarrierWireCapture.InboundDropTicket ticket = new CarrierWireCapture.InboundDropTicket(
                        x,
                        y,
                        id,
                        state,
                        instanceID,
                        identity,
                        (ItemAsset)resolvedAsset,
                        snap.Generation,
                        CarrierWireCapture.CurrentWorldRegions);
                    CarrierWireCapture.StagePendingReceivedItem(ticket);
                    __state = ticket;
                    return;
                }

                if (takeResult == CarrierStateTail.TakeRejected)
                {
                    return;
                }

                // Layer 1 absent: legacy UBDI fallback runs only when no UBW1 tail was present (§7.6 M2).
                ItemIdentity resolved;
                Item cleanItem = DroppedItemCarrierBridge.RestoreReceivedDroppedItem(
                    instanceID,
                    id,
                    amount,
                    quality,
                    state,
                    out resolved);
                if (cleanItem != null && cleanItem.state != null)
                {
                    state = cleanItem.state;
                    if (resolved != null)
                    {
                        WireIdentitySideTable.RegisterDroppedInstance(instanceID, resolved);
                    }
                }
            }
            catch (Exception exception)
            {
                // R-25: if Layer 1 completed, keep cleanPayload committed; otherwise leave original bytes untouched.
                if (!layer1Committed)
                {
                    state = originalInput;
                }
                CarrierWireCapture.ClearPendingReceivedItem();
                __state = null;
                UnboundIDPlugin.SafeLogWarning("ItemManager.ReceiveItem prefix failed: " + exception);
            }
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            CarrierWireCapture.ReceiveItemCallSitesReplaced = false;

            FieldInfo pendingField = typeof(ItemManager).GetField(
                "pendingInstantiations",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo publishMethod = typeof(CarrierWireCapture).GetMethod(
                "PublishReceived",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

            if (pendingField == null || publishMethod == null || !pendingField.FieldType.IsGenericType)
            {
                UnboundIDPlugin.SafeLogWarning("ItemManager.ReceiveItem transpiler: member lookup failed");
                return original;
            }

            Type[] genArgs = pendingField.FieldType.GetGenericArguments();
            MethodInfo insertMethod = genArgs != null && genArgs.Length == 1
                ? pendingField.FieldType.GetMethod("Insert", new Type[] { typeof(int), genArgs[0] })
                : null;
            if (insertMethod == null)
            {
                UnboundIDPlugin.SafeLogWarning("ItemManager.ReceiveItem transpiler: Insert method lookup failed");
                return original;
            }

            int insertHits = 0;
            int insertIdx = -1;
            int pendingBeforeInsert = 0;

            for (int i = 0; i < original.Count; i++)
            {
                CodeInstruction code = original[i];
                if (code.opcode == OpCodes.Ldsfld && Equals(code.operand, pendingField))
                {
                    if (insertIdx < 0)
                    {
                        pendingBeforeInsert++;
                    }
                }
                else if (code.opcode == OpCodes.Callvirt && Equals(code.operand, insertMethod))
                {
                    insertHits++;
                    insertIdx = i;
                }
            }

            if (insertHits != 1 || pendingBeforeInsert < 1 || insertIdx < 0
                || insertIdx + 1 >= original.Count || original[insertIdx + 1].opcode != OpCodes.Ret)
            {
                UnboundIDPlugin.SafeLogWarning(
                    "ItemManager.ReceiveItem transpiler: unique Insert->ret anchor failed (hits=" + insertHits + ")");
                return original;
            }

            List<CodeInstruction> patched = new List<CodeInstruction>(original.Count + 8);
            for (int i = 0; i < original.Count; i++)
            {
                patched.Add(original[i]);
                if (i == insertIdx)
                {
                    patched.Add(new CodeInstruction(OpCodes.Ldarg_0));
                    patched.Add(new CodeInstruction(OpCodes.Ldarg_1));
                    patched.Add(new CodeInstruction(OpCodes.Ldarg_2));
                    patched.Add(new CodeInstruction(OpCodes.Ldarg_3));
                    patched.Add(new CodeInstruction(OpCodes.Ldarg_S, (byte)4));
                    patched.Add(new CodeInstruction(OpCodes.Ldarg_S, (byte)5));
                    patched.Add(new CodeInstruction(OpCodes.Ldarg_S, (byte)7));
                    patched.Add(new CodeInstruction(OpCodes.Call, publishMethod));
                }
            }

            CarrierWireCapture.ReceiveItemCallSitesReplaced = true;
            return patched;
        }

        [HarmonyFinalizer]
        internal static void Finalizer(Exception __exception, CarrierWireCapture.InboundDropTicket __state)
        {
            if (__exception != null)
            {
                UnboundIDPlugin.SafeLogWarning("ItemManager.ReceiveItem exception observed: " + __exception.Message);
            }

            CarrierWireCapture.ClearPendingReceivedItem(__state);
        }
    }

    internal static class CarrierWireSpawnOutbound
    {
        private static Func<EAssetType, ushort, Asset> vanillaAssetLookup = DefaultVanillaAssetLookup;

        internal static Func<EAssetType, ushort, Asset> VanillaAssetLookup
        {
            get { return vanillaAssetLookup ?? DefaultVanillaAssetLookup; }
            set { vanillaAssetLookup = value ?? DefaultVanillaAssetLookup; }
        }

        private static Asset DefaultVanillaAssetLookup(EAssetType type, ushort id)
        {
            return Assets.find(type, id);
        }

        /// <summary>
        /// S1 call-site replacement for C's InvokeAssetLookup in ItemManager.spawnItem:
        /// returns expectedAsset directly without pushing any generation frame when D/E qualified;
        /// delegates verbatim once to C's wrapper when unqualified.
        /// </summary>
        internal static Asset WireAssetLookup(EAssetType type, ushort id)
        {
            CarrierWireCapture.CarrierWorldSpawnHolder holder = CarrierWorldSpawnDeliveryPatch.PeekHolder();
            if (holder == null || !holder.HasQualification)
            {
                return WireIdentityWorldOutbound.InvokeAssetLookup(type, id);
            }

            if (type == EAssetType.ITEM && id == holder.TargetId && holder.ExpectedAsset != null)
            {
                holder.AssetAccepted = true;
                return holder.ExpectedAsset;
            }

            holder.AssetAccepted = false;
            return (vanillaAssetLookup ?? DefaultVanillaAssetLookup)(type, id);
        }

        /// <summary>
        /// S2 call-site replacement for C's InvokeItemCtor in ItemManager.spawnItem:
        /// opens a single-hop exact generation frame ONLY when D/E qualified and AssetAccepted == true;
        /// masks any outer exact frame via non-generation PushContext/PopContext when falling back to bare ctor.
        /// </summary>
        internal static Item WireItemCtor(ushort id, byte amount, byte quality, byte[] state)
        {
            CarrierWireCapture.CarrierWorldSpawnHolder holder = CarrierWorldSpawnDeliveryPatch.PeekHolder();
            if (holder == null || !holder.HasQualification)
            {
                return WireIdentityWorldOutbound.InvokeItemCtor(id, amount, quality, state);
            }

            if (holder.AssetAccepted && id == holder.TargetId && holder.ExpectedAsset != null)
            {
                bool opened = false;
                try
                {
                    opened = AssetsFindContextScope.BeginExactGenerationFrame(
                        holder.Identity,
                        holder.ExpectedAsset,
                        "carrier-world-spawn-ctor");
                    if (opened)
                    {
                        CarrierExactFrameScope.RecordOpened();
                        CarrierExactFrameScope.RecordHit();
                        return new Item(id, amount, quality, state);
                    }
                }
                finally
                {
                    if (opened)
                    {
                        AssetsFindContextScope.EndGenerationFrame(true);
                    }
                }
            }

            return ConstructBareShadowingOuterFrame(id, amount, quality, state);
        }

        private static Item ConstructBareShadowingOuterFrame(ushort id, byte amount, byte quality, byte[] state)
        {
            bool shadowed = AssetsFindContextScope.PushContext(
                new ResolveContext(),
                exactIdentity: null,
                siteLabel: "CarrierWorldSpawn.BareCtorFallback");
            try
            {
                return new Item(id, amount, quality, state);
            }
            finally
            {
                AssetsFindContextScope.PopContext(shadowed);
            }
        }
    }

    [HarmonyPatch(typeof(ItemManager), "spawnItem", new Type[]
    {
        typeof(byte), typeof(byte), typeof(ushort), typeof(byte), typeof(byte),
        typeof(byte[]), typeof(Vector3), typeof(uint), typeof(bool)
    })]
    [HarmonyPriority(Priority.Low)]
    internal static class CarrierWorldSpawnDeliveryPatch
    {
        [ThreadStatic]
        private static Stack<CarrierWireCapture.CarrierWorldSpawnHolder> holderStack;

        internal static bool CallSitesReplaced;
        internal static bool SpawnHolderReplaced;

        internal static Stack<CarrierWireCapture.CarrierWorldSpawnHolder> GetHolderStack()
        {
            Stack<CarrierWireCapture.CarrierWorldSpawnHolder> stack = holderStack;
            if (stack == null)
            {
                stack = new Stack<CarrierWireCapture.CarrierWorldSpawnHolder>();
                holderStack = stack;
            }

            return stack;
        }

        internal static CarrierWireCapture.CarrierWorldSpawnHolder PeekHolder()
        {
            Stack<CarrierWireCapture.CarrierWorldSpawnHolder> stack = holderStack;
            if (stack == null || stack.Count == 0)
            {
                return null;
            }

            return stack.Peek();
        }

        internal static void ResetForTesting()
        {
            if (holderStack != null)
            {
                holderStack.Clear();
            }

            CallSitesReplaced = false;
            SpawnHolderReplaced = false;
            CarrierWireSpawnOutbound.VanillaAssetLookup = null;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        internal static void Prefix(
            byte x,
            byte y,
            ushort id,
            byte[] state,
            uint instanceID,
            out CarrierWireCapture.CarrierWorldSpawnHolder __state)
        {
            __state = null;
            CarrierWireCapture.CarrierWorldSpawnHolder holder = CarrierWireCapture.CarrierWorldSpawnHolder.Empty();

            if (CallSitesReplaced)
            {
                CarrierWireCapture.CarrierWorldSpawnHolder matched;
                if (CarrierWireCapture.TryTakeReceivedDrop(x, y, id, state, instanceID, out matched) && matched != null)
                {
                    holder = matched;
                }
                else
                {
                    // B (singleplayer / same-process fallback): the live server-side ItemData already owns
                    // the stamped Item for this instance. Never override an existing C binding or an incoming
                    // wire ticket; if the region has no exact unique match, leave the holder empty so the
                    // vanilla lookup runs unchanged.
                    WorldSpawnCallSiteHolder worldHolder = WorldSpawnItemPatch.PeekHolder();
                    bool worldFrameAlreadyOpen = worldHolder != null && worldHolder.Scope.HasFrame;
                    if (!worldFrameAlreadyOpen)
                    {
                        ItemIdentity localIdentity;
                        ItemAsset localAsset;
                        if (WireIdentityWorldOutbound.TryResolveLocalItemDataAsset(
                                x, y, id, state, instanceID, out localIdentity, out localAsset)
                            && localIdentity != null && localAsset != null)
                        {
                            holder = new CarrierWireCapture.CarrierWorldSpawnHolder(
                                true, id, instanceID, state, localIdentity, localAsset);
                            WireIdentityWorldOutbound.RecordLocalItemDataSpawn();
                        }
                    }
                }
            }

            try
            {
                GetHolderStack().Push(holder);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("carrier world spawn holder push failed - " + exception.Message);
                return;
            }

            __state = holder;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            CallSitesReplaced = false;

            MethodInfo cAssetWrapper = typeof(WireIdentityWorldOutbound).GetMethod(
                "InvokeAssetLookup",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo cCtorWrapper = typeof(WireIdentityWorldOutbound).GetMethod(
                "InvokeItemCtor",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo deAssetWrapper = typeof(CarrierWireSpawnOutbound).GetMethod(
                "WireAssetLookup",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo deCtorWrapper = typeof(CarrierWireSpawnOutbound).GetMethod(
                "WireItemCtor",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

            if (cAssetWrapper == null || cCtorWrapper == null || deAssetWrapper == null || deCtorWrapper == null)
            {
                UnboundIDPlugin.SafeLogWarning("carrier spawn transpiler: method lookup failed; leaving call sites untouched");
                // FIX-DESIGN-4 §3: a lookup failure is a DIFFERENT miss from an anchor mismatch, and the two
                // produced identical silence before. Record it so the exit-time number says which one happened.
                CarrierWireCapture.RecordSpawnWrapperMiss(-1, -1);
                return original;
            }

            int assetHits = 0;
            int ctorHits = 0;
            for (int i = 0; i < original.Count; i++)
            {
                CodeInstruction code = original[i];
                if (code.opcode == OpCodes.Call && Equals(code.operand, cAssetWrapper))
                {
                    assetHits++;
                }
                else if (code.opcode == OpCodes.Call && Equals(code.operand, cCtorWrapper))
                {
                    ctorHits++;
                }
            }

            if (assetHits != 1 || ctorHits != 1)
            {
                UnboundIDPlugin.SafeLogWarning(
                    "carrier spawn transpiler: expected 1x C InvokeAssetLookup & 1x C InvokeItemCtor, found "
                    + assetHits + " and " + ctorHits + "; leaving untouched");
                // FIX-DESIGN-4 §3: count the miss too. The exit-time banner reported "found 0 and 0" with no way
                // to tell whether the wrapper was never installed or the anchor moved; a counter plus the hit
                // counts makes that distinguishable without a second run.
                CarrierWireCapture.RecordSpawnWrapperMiss(assetHits, ctorHits);
                return original;
            }

            List<CodeInstruction> patched = new List<CodeInstruction>(original.Count);
            for (int i = 0; i < original.Count; i++)
            {
                CodeInstruction code = original[i];
                if (code.opcode == OpCodes.Call && Equals(code.operand, cAssetWrapper))
                {
                    CodeInstruction replacement = new CodeInstruction(OpCodes.Call, deAssetWrapper);
                    CopyControlFlow(code, replacement);
                    patched.Add(replacement);
                    continue;
                }

                if (code.opcode == OpCodes.Call && Equals(code.operand, cCtorWrapper))
                {
                    CodeInstruction replacement = new CodeInstruction(OpCodes.Call, deCtorWrapper);
                    CopyControlFlow(code, replacement);
                    patched.Add(replacement);
                    continue;
                }

                patched.Add(code);
            }

            // FIX-DESIGN-4 §3: POSITIVE runtime counter. This is the observable the release gate needs: one
            // unique hit on each wrapper, recorded where the replacement actually happened, so the number is
            // readable BEFORE the process quits (the old evidence was only the exit banner).
            CarrierWireCapture.RecordSpawnWrapperHit(assetHits, ctorHits);
            UnboundIDPlugin.SafeLog(
                "carrier spawn transpiler POSITIVE: C wrappers replaced"
                + " assetHits=" + assetHits
                + " ctorHits=" + ctorHits
                + " totalAssetHits=" + CarrierWireCapture.SpawnWrapperAssetHits
                + " totalCtorHits=" + CarrierWireCapture.SpawnWrapperCtorHits);

            CallSitesReplaced = true;
            return patched;
        }

        [HarmonyFinalizer]
        [HarmonyPriority(Priority.Low)]
        internal static void Finalizer(Exception __exception, CarrierWireCapture.CarrierWorldSpawnHolder __state)
        {
            if (__exception != null)
            {
                UnboundIDPlugin.SafeLogWarning("carrier world spawn exception observed: " + __exception.Message);
            }

            if (__state == null)
            {
                return;
            }

            Stack<CarrierWireCapture.CarrierWorldSpawnHolder> stack = holderStack;
            if (stack == null || stack.Count == 0)
            {
                UnboundIDPlugin.SafeLogWarning("carrier world spawn finalizer: holder stack empty; nothing popped");
                return;
            }

            if (!ReferenceEquals(stack.Peek(), __state))
            {
                UnboundIDPlugin.SafeLogWarning(
                    "carrier world spawn finalizer: credential is not stack top; nothing popped");
                return;
            }

            stack.Pop();
        }

        internal static bool VerifyMountedSpawnItem(string expectedOwner, HarmonyLib.Patches patchInfo)
        {
            SpawnHolderReplaced = false;
            if (patchInfo == null || string.IsNullOrEmpty(expectedOwner))
            {
                return false;
            }

            MethodInfo expectedPrefix = typeof(CarrierWorldSpawnDeliveryPatch).GetMethod(
                "Prefix",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new Type[]
                {
                    typeof(byte), typeof(byte), typeof(ushort), typeof(byte[]), typeof(uint),
                    typeof(CarrierWireCapture.CarrierWorldSpawnHolder).MakeByRefType()
                },
                null);
            MethodInfo expectedFinalizer = typeof(CarrierWorldSpawnDeliveryPatch).GetMethod(
                "Finalizer",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new Type[] { typeof(Exception), typeof(CarrierWireCapture.CarrierWorldSpawnHolder) },
                null);
            MethodInfo cPrefix = typeof(WorldSpawnItemPatch).GetMethod(
                "Prefix",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new Type[]
                {
                    typeof(byte), typeof(byte), typeof(ushort), typeof(uint),
                    typeof(WorldSpawnCallSiteHolder).MakeByRefType()
                },
                null);
            MethodInfo deTranspiler = typeof(CarrierWorldSpawnDeliveryPatch).GetMethod(
                "Transpiler",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

            if (expectedPrefix == null || expectedFinalizer == null || cPrefix == null || deTranspiler == null)
            {
                return false;
            }

            int cPrefixIdx = -1;
            int dePrefixIdx = -1;
            if (patchInfo.Prefixes != null)
            {
                List<Patch> ordered = new List<Patch>(patchInfo.Prefixes);
                ordered.Sort();
                for (int i = 0; i < ordered.Count; i++)
                {
                    Patch p = ordered[i];
                    if (p == null || !string.Equals(p.owner, expectedOwner, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (Equals(p.PatchMethod, cPrefix)) cPrefixIdx = i;
                    if (Equals(p.PatchMethod, expectedPrefix)) dePrefixIdx = i;
                }
            }

            bool hasFinalizer = false;
            if (patchInfo.Finalizers != null)
            {
                foreach (Patch f in patchInfo.Finalizers)
                {
                    if (f != null && string.Equals(f.owner, expectedOwner, StringComparison.Ordinal)
                        && Equals(f.PatchMethod, expectedFinalizer))
                    {
                        hasFinalizer = true;
                        break;
                    }
                }
            }

            bool hasTranspiler = false;
            if (patchInfo.Transpilers != null)
            {
                foreach (Patch t in patchInfo.Transpilers)
                {
                    if (t != null && string.Equals(t.owner, expectedOwner, StringComparison.Ordinal)
                        && Equals(t.PatchMethod, deTranspiler))
                    {
                        hasTranspiler = true;
                        break;
                    }
                }
            }

            bool valid = cPrefixIdx >= 0 && dePrefixIdx > cPrefixIdx && hasFinalizer && hasTranspiler && CallSitesReplaced;
            SpawnHolderReplaced = valid;
            return valid;
        }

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
    }
}
