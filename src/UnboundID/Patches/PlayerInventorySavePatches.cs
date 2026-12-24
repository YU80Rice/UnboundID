using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Alias;
using UnboundID.Backup;
using UnboundID.Carriers;
using UnboundID.Diagnostics;
using UnboundID.Index;

namespace UnboundID.Patches
{
    /// <summary>
    /// B1 Harmony integration on <see cref="PlayerInventory.save"/>:
    ///   - Transpiles the <c>PlayerSavedata.writeBlock(SteamPlayerID, string, Block)</c> call site
    ///     so UnboundID appends the UBID identity trailer (or emits a lossless UBXS container),
    ///     enforces the R5 first-upgrade backup gate, and refuses to overwrite unsafe/damaged
    ///     source payloads in-place.
    ///   - Guards oversized inventories whose vanilla <c>new Block()</c> scratch buffer (>65535 B)
    ///     would overflow before reaching <c>writeBlock</c>.
    /// </summary>
    [HarmonyPatch(typeof(PlayerInventory), "save")]
    internal static class PlayerInventorySavePatch
    {
        private const string InventoryRelativePath = "/Player/Inventory.dat";

        private static readonly MethodInfo WriteBlockMethod = AccessTools.Method(
            typeof(PlayerSavedata),
            "writeBlock",
            new Type[] { typeof(SteamPlayerID), typeof(string), typeof(Block) });

        private static readonly MethodInfo InterceptWriteBlockMethod = AccessTools.Method(
            typeof(PlayerInventorySavePatch),
            nameof(InterceptWriteInventoryBlock),
            new Type[] { typeof(SteamPlayerID), typeof(string), typeof(Block), typeof(PlayerInventory) });

        private static readonly FieldInfo WasLoadCalledField = AccessTools.Field(
            typeof(PlayerInventory),
            "wasLoadCalled");

        [HarmonyPrefix]
        internal static bool Prefix(PlayerInventory __instance)
        {
            try
            {
                if (__instance == null || WasLoadCalledField == null)
                {
                    return true;
                }

                object wasLoadedObj = WasLoadCalledField.GetValue(__instance);
                if (!(wasLoadedObj is bool) || !(bool)wasLoadedObj)
                {
                    return true;
                }

                if (PlayerInventorySaveHelpers.IsDeathWipeActive(__instance))
                {
                    return true;
                }

                List<InventoryPageData> pages = PlayerInventoryCodecBridge.CapturePagesFromUnturned(
                    __instance.items,
                    PlayerInventorySaveHelpers.GetSavedPageCount());
                if (!PlayerInventoryCodecBridge.WouldVanillaBlockBufferOverflow(pages))
                {
                    return true;
                }

                SteamPlayerID playerId = PlayerInventorySaveHelpers.TryGetPlayerId(__instance);
                if (ReferenceEquals(playerId, null))
                {
                    return true;
                }

                InterceptWriteInventoryBlock(playerId, InventoryRelativePath, null, __instance);
                return false;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("PlayerInventory.save prefix failed; falling back to vanilla path: " + exception);
                return true;
            }
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            if (WriteBlockMethod == null || InterceptWriteBlockMethod == null)
            {
                UnboundIDPlugin.SafeLogWarning("PlayerInventory.save transpiler could not resolve writeBlock/intercept method; keeping original IL.");
                return original;
            }

            List<CodeInstruction> patched = new List<CodeInstruction>(original.Count + 1);
            int replacedCount = 0;

            for (int index = 0; index < original.Count; index++)
            {
                CodeInstruction instruction = original[index];
                if (instruction.opcode == OpCodes.Call && Equals(instruction.operand, WriteBlockMethod))
                {
                    CodeInstruction loadSelf = new CodeInstruction(OpCodes.Ldarg_0);
                    if (instruction.labels != null && instruction.labels.Count > 0)
                    {
                        loadSelf.labels.AddRange(instruction.labels);
                    }
                    if (instruction.blocks != null && instruction.blocks.Count > 0)
                    {
                        loadSelf.blocks.AddRange(instruction.blocks);
                    }

                    patched.Add(loadSelf);
                    patched.Add(new CodeInstruction(OpCodes.Call, InterceptWriteBlockMethod));
                    replacedCount++;
                }
                else
                {
                    patched.Add(instruction);
                }
            }

            if (replacedCount != 1)
            {
                UnboundIDPlugin.SafeLogWarning(
                    "PlayerInventory.save transpiler expected 1 PlayerSavedata.writeBlock call, found "
                    + replacedCount + "; keeping original IL.");
                return original;
            }

            return patched;
        }

        internal static void InterceptWriteInventoryBlock(
            SteamPlayerID playerId,
            string path,
            Block vanillaBlock,
            PlayerInventory instance)
        {
            try
            {
                // SteamPlayerID is a class whose op_Equality dereferences BOTH operands
                // (ldarg.0; callvirt get_steamID; ldarg.1; callvirt get_steamID), so "playerId == null"
                // throws before it can answer. Every guard on this path must be a reference comparison.
                if (ReferenceEquals(playerId, null) || instance == null || instance.items == null)
                {
                    WriteVanillaFallback(playerId, path, vanillaBlock);
                    return;
                }

                string saveFilePath = PlayerInventorySaveHelpers.TryResolveLocalSaveFilePath(playerId, path);
                string backupDir = SaveUpgradeBackup.GetDefaultBackupDirectory(DiagnosticLog.GetDirectory());
                List<InventoryPageData> pages = PlayerInventoryCodecBridge.CapturePagesFromUnturned(
                    instance.items,
                    PlayerInventorySaveHelpers.GetSavedPageCount());

                InventorySaveDecision decision = PlayerInventoryCodecBridge.PrepareInventorySave(
                    instance,
                    pages,
                    saveFilePath,
                    backupDir);

                if (decision.Action == InventorySaveAction.AbortUnsafeSource)
                {
                    UnboundIDPlugin.SafeLogWarning(
                        "Aborted inventory save overwrite to preserve damaged/untrusted original file ("
                        + saveFilePath + "): " + decision.Note);
                    return;
                }

                if (decision.Action == InventorySaveAction.AbortBackupFailed)
                {
                    UnboundIDPlugin.SafeLogWarning(
                        "Aborted inventory upgrade write because first-upgrade backup failed ("
                        + saveFilePath + "): " + decision.Note);
                    return;
                }

                if (decision.EncodedPayload != null && decision.EncodedPayload.Length > 0)
                {
                    Block encodedBlock = new Block(decision.EncodedPayload);
                    PlayerSavedata.writeBlock(playerId, path, encodedBlock);
                    return;
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning(
                    "PlayerInventory.save codec intercept threw; falling back to vanilla block: " + exception);
            }

            WriteVanillaFallback(playerId, path, vanillaBlock);
        }

        private static void WriteVanillaFallback(SteamPlayerID playerId, string path, Block vanillaBlock)
        {
            // Reference comparison on purpose: see the note in InterceptWriteInventoryBlock. A "==" here
            // threw at IL_0001, i.e. before this method's own try block, so the vanilla save was skipped
            // entirely and the player's inventory file was never written.
            if (ReferenceEquals(playerId, null) || vanillaBlock == null)
            {
                return;
            }

            try
            {
                PlayerSavedata.writeBlock(playerId, path, vanillaBlock);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("PlayerInventory.save vanilla fallback write failed: " + exception);
            }
        }
    }

    /// <summary>
    /// B1 Harmony integration on <see cref="PlayerInventory.load"/>:
    ///   - Prefix intercepts extended <c>UBXS</c> containers before vanilla <c>Block.readByte</c>
    ///     attempts to interpret magic bytes as a legacy version header.
    ///   - Postfix decodes full inventory payloads + UBID identity trailers, runs
    ///     <see cref="SourceAliasTable"/> fallback for relocated mods, preserves missing-mod items
    ///     as <c>PreservedUnresolved</c> instead of discarding them, and records unsafe source flags
    ///     so subsequent saves will never overwrite damaged files.
    /// </summary>
    [HarmonyPatch(typeof(PlayerInventory), "load")]
    internal static class PlayerInventoryLoadPatch
    {
        private const string InventoryRelativePath = "/Player/Inventory.dat";

        private static readonly FieldInfo WasLoadCalledField = AccessTools.Field(
            typeof(PlayerInventory),
            "wasLoadCalled");

        [HarmonyPrefix]
        internal static bool Prefix(PlayerInventory __instance, out bool __state)
        {
            __state = false;

            try
            {
                if (__instance == null || WasLoadCalledField == null)
                {
                    return true;
                }

                if (!PlayerInventorySaveHelpers.IsSurvivalSaveReadable(__instance, out SteamPlayerID playerId))
                {
                    return true;
                }

                if (!PlayerSavedata.fileExists(playerId, InventoryRelativePath))
                {
                    return true;
                }

                Block block = PlayerSavedata.readBlock(playerId, InventoryRelativePath, 0);
                byte[] rawBytes = PlayerInventorySaveHelpers.ExtractBlockBytes(block);
                if (!PlayerInventoryCodecBridge.StartsWithExtendedContainerMagic(rawBytes))
                {
                    return true;
                }

                WasLoadCalledField.SetValue(__instance, true);
                ApplyDecodedLoad(__instance, playerId, rawBytes, forceApply: true);
                __state = true;
                return false;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("PlayerInventory.load prefix failed; letting vanilla run: " + exception);
                __state = false;
                return true;
            }
        }

        [HarmonyPostfix]
        internal static void Postfix(PlayerInventory __instance, bool __state)
        {
            if (__state)
            {
                return;
            }

            try
            {
                if (__instance == null)
                {
                    return;
                }

                if (!PlayerInventorySaveHelpers.IsSurvivalSaveReadable(__instance, out SteamPlayerID playerId)
                    || !PlayerSavedata.fileExists(playerId, InventoryRelativePath))
                {
                    InventoryLoadState cleanState = PlayerInventoryCodecBridge.GetOrCreateLoadState(__instance);
                    cleanState.LoadedFromFile = false;
                    cleanState.CanSafelyOverwriteOriginal = true;
                    cleanState.UnsafeOverwriteReason = string.Empty;
                    cleanState.UnassignedTrailerBytes = new byte[0];
                    return;
                }

                Block block = PlayerSavedata.readBlock(playerId, InventoryRelativePath, 0);
                byte[] rawBytes = PlayerInventorySaveHelpers.ExtractBlockBytes(block);
                ApplyDecodedLoad(__instance, playerId, rawBytes, forceApply: false);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("PlayerInventory.load postfix failed: " + exception);
            }
        }

        private static void ApplyDecodedLoad(
            PlayerInventory inventory,
            SteamPlayerID playerId,
            byte[] rawBytes,
            bool forceApply)
        {
            if (inventory == null || inventory.items == null)
            {
                return;
            }

            string note;
            IndexService.EnsureBuilt(out note);
            IdentityIndex index = IndexService.Index;

            AliasLoadStatus aliasStatus;
            string aliasStatusNote;
            SourceAliasTable aliasTable = PlayerInventoryCodecBridge.GetOrLoadSharedAliasTable(
                DiagnosticLog.GetDirectory(),
                out aliasStatus,
                out aliasStatusNote);

            string saveFilePath = PlayerInventorySaveHelpers.TryResolveLocalSaveFilePath(playerId, InventoryRelativePath);
            int savedPageCount = PlayerInventorySaveHelpers.GetSavedPageCount();

            InventoryLoadApplyResult applyResult = PlayerInventoryCodecBridge.DecodeInventoryLoad(
                inventory,
                rawBytes,
                savedPageCount,
                saveFilePath,
                index,
                aliasTable,
                targetPages: null);

            if ((forceApply || applyResult.ShouldReplaceInventoryContents) && applyResult.DecodeResult != null)
            {
                int pagesApplied;
                int itemsLoaded;
                PlayerInventoryCodecBridge.ApplyDecodeToUnturnedPages(
                    applyResult.DecodeResult,
                    inventory.items,
                    savedPageCount,
                    out pagesApplied,
                    out itemsLoaded);
            }

            if (applyResult.DecodeResult != null && applyResult.DecodeResult.Warnings.Count > 0)
            {
                UnboundIDPlugin.SafeLogWarning(
                    "PlayerInventory.load decoded with warnings (" + applyResult.Note + "): "
                    + string.Join(" | ", applyResult.DecodeResult.Warnings.ToArray()));
            }
        }
    }

    internal static class PlayerInventorySaveHelpers
    {
        internal static int GetSavedPageCount()
        {
            int count = PlayerInventory.PAGES - 2;
            return count > 0 ? count : 0;
        }

        internal static SteamPlayerID TryGetPlayerId(PlayerInventory inventory)
        {
            if (inventory == null || inventory.channel == null || inventory.channel.owner == null)
            {
                return null;
            }

            return inventory.channel.owner.playerID;
        }

        internal static bool IsSurvivalSaveReadable(PlayerInventory inventory, out SteamPlayerID playerId)
        {
            playerId = TryGetPlayerId(inventory);
            if (ReferenceEquals(playerId, null))
            {
                return false;
            }

            return Level.info != null && Level.info.type == ELevelType.SURVIVAL;
        }

        internal static bool IsDeathWipeActive(PlayerInventory inventory)
        {
            if (inventory == null || inventory.player == null || inventory.player.life == null)
            {
                return false;
            }

            if (!inventory.player.life.isDead)
            {
                return false;
            }

            ModeConfigData mode = Provider.modeConfigData;
            if (mode == null || mode.Players == null)
            {
                return false;
            }

            bool pvp = inventory.player.life.wasPvPDeath;
            bool loseWeapons = pvp ? mode.Players.Lose_Weapons_PvP : mode.Players.Lose_Weapons_PvE;
            bool loseClothes = pvp ? mode.Players.Lose_Clothes_PvP : mode.Players.Lose_Clothes_PvE;
            return loseWeapons && loseClothes;
        }

        internal static byte[] ExtractBlockBytes(Block block)
        {
            if (block == null)
            {
                return null;
            }

            int size;
            byte[] raw = block.getBytes(out size);
            if (raw == null || size <= 0)
            {
                return new byte[0];
            }

            if (size == raw.Length)
            {
                return raw;
            }

            int copyLen = Math.Min(size, raw.Length);
            byte[] copy = new byte[copyLen];
            Buffer.BlockCopy(raw, 0, copy, 0, copyLen);
            return copy;
        }

        internal static string TryResolveLocalSaveFilePath(SteamPlayerID playerId, string relativeSavePath)
        {
            try
            {
                if (PlayerSavedata.hasSync || ReferenceEquals(playerId, null) || Level.info == null)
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

                string suffix = string.IsNullOrEmpty(relativeSavePath)
                    ? "/Player/Inventory.dat"
                    : (relativeSavePath.StartsWith("/", StringComparison.Ordinal)
                        ? relativeSavePath
                        : "/" + relativeSavePath);

                string combined = string.Concat(
                    baseRoot,
                    serverDir ?? string.Empty,
                    "/",
                    serverId ?? string.Empty,
                    "/Players/",
                    playerId.steamID.ToString(),
                    "_",
                    playerId.characterID.ToString(),
                    "/",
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
}