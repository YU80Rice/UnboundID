using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using SDG.Unturned;
using UnboundID.Alias;
using UnboundID.Backup;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Serialization;

namespace UnboundID.Carriers
{
    /// <summary>
    /// Decision produced by <see cref="PlayerInventoryCodecBridge.PrepareInventorySave"/>.
    /// Explicit abort decisions forbid overwriting the player's primary save file.
    /// </summary>
    internal enum InventorySaveAction
    {
        WriteUpgraded = 0,
        AbortUnsafeSource = 1,
        AbortBackupFailed = 2
    }

    /// <summary>
    /// Pure managed representation of a single item slot in an inventory page so B1 logic
    /// can be exercised identically both against Unturned <see cref="Items"/> arrays and
    /// inside offline self-tests without invoking UnityEngine initializers.
    /// </summary>
    internal sealed class InventorySlotData
    {
        public byte X;
        public byte Y;
        public byte Rot;
        public Item Item;

        public InventorySlotData()
        {
        }

        public InventorySlotData(byte x, byte y, byte rot, Item item)
        {
            X = x;
            Y = y;
            Rot = rot;
            Item = item;
        }
    }

    /// <summary>
    /// Pure managed representation of one inventory page.
    /// </summary>
    internal sealed class InventoryPageData
    {
        public ushort PageIndex;
        public byte Width;
        public byte Height;
        public readonly List<InventorySlotData> Slots = new List<InventorySlotData>();

        public InventoryPageData()
        {
        }

        public InventoryPageData(ushort pageIndex, byte width, byte height)
        {
            PageIndex = pageIndex;
            Width = width;
            Height = height;
        }
    }

    /// <summary>
    /// Tracks per-inventory load provenance and safety gates across load -> save cycles.
    /// </summary>
    internal sealed class InventoryLoadState
    {
        public bool LoadedFromFile;
        public bool HasIdentityTrailer;
        public bool IsExtendedContainer;
        public bool CanSafelyOverwriteOriginal = true;
        public string UnsafeOverwriteReason = string.Empty;
        public string SaveFilePath = string.Empty;
        public byte[] UnassignedTrailerBytes = new byte[0];
        public int AliasResolvedCount;
        public int MissingPreservedCount;
    }

    /// <summary>
    /// Output of save preparation, including gated decision, first-upgrade backup result,
    /// and encoded payload ready to hand to <c>PlayerSavedata.writeBlock</c>.
    /// </summary>
    internal sealed class InventorySaveDecision
    {
        public InventorySaveAction Action;
        public byte[] EncodedPayload;
        public BackupResult Backup;
        public string Note = string.Empty;
    }

    /// <summary>
    /// Output of decoding an inventory save payload and applying alias/identity restoration.
    /// </summary>
    internal sealed class InventoryLoadApplyResult
    {
        public MultiPageSaveDecodeResult DecodeResult;
        public InventoryLoadState State;
        public int PagesApplied;
        public int ItemsLoaded;
        public int AliasResolvedCount;
        public int MissingPreservedCount;
        public bool ShouldReplaceInventoryContents;
        public string Note = string.Empty;
    }

    /// <summary>
    /// B1 pure coordinator bridging Unturned's <c>PlayerInventory</c> save/load flow with
    /// <see cref="ItemSaveCodec"/>, <see cref="SaveUpgradeBackup"/>, and <see cref="SourceAliasTable"/>.
    /// </summary>
    internal static class PlayerInventoryCodecBridge
    {
        public const int DefaultVanillaSavedPageCount = 7;

        private static readonly byte[] ExtendedContainerMagic = new byte[]
        {
            (byte)'U', (byte)'B', (byte)'X', (byte)'S'
        };

        private static readonly ConditionalWeakTable<object, InventoryLoadState> LoadStates =
            new ConditionalWeakTable<object, InventoryLoadState>();

        private static readonly object AliasSync = new object();
        private static SourceAliasTable sharedAliasTable;
        private static string loadedAliasFilePath = string.Empty;

        public static bool StartsWithExtendedContainerMagic(byte[] payload)
        {
            if (payload == null || payload.Length < ExtendedContainerMagic.Length)
            {
                return false;
            }

            for (int index = 0; index < ExtendedContainerMagic.Length; index++)
            {
                if (payload[index] != ExtendedContainerMagic[index])
                {
                    return false;
                }
            }

            return true;
        }

        public static bool TryGetLoadState(object stateKey, out InventoryLoadState state)
        {
            if (stateKey == null)
            {
                state = null;
                return false;
            }

            return LoadStates.TryGetValue(stateKey, out state);
        }

        public static InventoryLoadState GetOrCreateLoadState(object stateKey)
        {
            if (stateKey == null)
            {
                return new InventoryLoadState();
            }

            return LoadStates.GetOrCreateValue(stateKey);
        }

        public static void SetSharedAliasTable(SourceAliasTable table, string aliasFilePath = "")
        {
            lock (AliasSync)
            {
                sharedAliasTable = table;
                loadedAliasFilePath = aliasFilePath ?? string.Empty;
            }
        }

        public static SourceAliasTable GetOrLoadSharedAliasTable(
            string pluginDataDirectory,
            out AliasLoadStatus status,
            out string statusMessage)
        {
            string filePath = SourceAliasTable.GetDefaultFilePath(pluginDataDirectory);
            lock (AliasSync)
            {
                if (sharedAliasTable != null
                    && string.Equals(loadedAliasFilePath, filePath, StringComparison.OrdinalIgnoreCase))
                {
                    status = AliasLoadStatus.Loaded;
                    statusMessage = "using cached alias table at " + filePath;
                    return sharedAliasTable;
                }

                SourceAliasTable loaded = SourceAliasTable.LoadFromFile(filePath, out status, out statusMessage);
                sharedAliasTable = loaded;
                loadedAliasFilePath = filePath;
                return loaded;
            }
        }

        public static List<InventoryPageData> CapturePagesFromUnturned(IList<Items> pages, int maxPageCount)
        {
            List<InventoryPageData> captured = new List<InventoryPageData>();
            if (pages == null || maxPageCount <= 0)
            {
                return captured;
            }

            int limit = Math.Min(pages.Count, maxPageCount);
            for (int pageIndex = 0; pageIndex < limit; pageIndex++)
            {
                Items page = pages[pageIndex];
                if (page == null)
                {
                    // Vanilla PlayerInventory.save writes a frame for every saved page slot in order and
                    // encodes "no Items object here" as width=0, height=0, itemCount=0 (three zero bytes).
                    // Dropping the page instead shortened the payload by three bytes per null page and, when
                    // the gap was not at the tail, also broke the sequential PageIndex run the encoder needs
                    // to stay on the vanilla stream. Keep the slot, zero-sized, so page order is preserved.
                    captured.Add(new InventoryPageData((ushort)pageIndex, 0, 0));
                    continue;
                }

                InventoryPageData pageData = new InventoryPageData((ushort)pageIndex, page.width, page.height);
                List<ItemJar> jars = page.items;
                if (jars != null)
                {
                    for (int slotIndex = 0; slotIndex < jars.Count; slotIndex++)
                    {
                        ItemJar jar = jars[slotIndex];
                        if (jar == null || jar.item == null)
                        {
                            continue;
                        }

                        pageData.Slots.Add(new InventorySlotData(jar.x, jar.y, jar.rot, jar.item));
                    }
                }

                captured.Add(pageData);
            }

            return captured;
        }

        public static bool WouldVanillaBlockBufferOverflow(IList<InventoryPageData> pages)
        {
            if (pages == null)
            {
                return false;
            }

            // Conservative estimate mirroring PlayerInventory.save(): 1 header byte + per page
            // (3 bytes + per jar (9 bytes + state length)). Block.BUFFER_SIZE is 65535.
            long estimatedBytes = 1;
            for (int pageIndex = 0; pageIndex < pages.Count; pageIndex++)
            {
                InventoryPageData page = pages[pageIndex];
                estimatedBytes += 3;
                if (page == null)
                {
                    continue;
                }

                for (int slotIndex = 0; slotIndex < page.Slots.Count; slotIndex++)
                {
                    InventorySlotData slot = page.Slots[slotIndex];
                    int stateLength = (slot != null && slot.Item != null && slot.Item.state != null)
                        ? slot.Item.state.Length
                        : 0;
                    estimatedBytes += 9L + stateLength;
                    if (estimatedBytes >= 60000L)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public static InventorySaveDecision PrepareInventorySave(
            object stateKey,
            IList<InventoryPageData> pages,
            string saveFilePath,
            string backupDirectory)
        {
            InventorySaveDecision decision = new InventorySaveDecision();

            InventoryLoadState loadState;
            if (TryGetLoadState(stateKey, out loadState) && !loadState.CanSafelyOverwriteOriginal)
            {
                decision.Action = InventorySaveAction.AbortUnsafeSource;
                decision.Note = "refusing to overwrite unsafe/damaged original save (" + loadState.UnsafeOverwriteReason + ")";
                return decision;
            }

            string effectiveSourcePath = !string.IsNullOrWhiteSpace(saveFilePath)
                ? saveFilePath
                : (loadState != null ? loadState.SaveFilePath : string.Empty);

            if (!string.IsNullOrWhiteSpace(effectiveSourcePath) && File.Exists(effectiveSourcePath))
            {
                BackupResult backup = SaveUpgradeBackup.EnsureFirstUpgradeBackup(effectiveSourcePath, backupDirectory);
                decision.Backup = backup;
                if (backup == null || !backup.Success)
                {
                    decision.Action = InventorySaveAction.AbortBackupFailed;
                    decision.Note = "first-upgrade backup failed: " + (backup != null ? backup.Error : "null backup result");
                    return decision;
                }
            }

            List<SavePage> savePages = BuildSavePages(pages);
            byte[] unassigned = loadState != null ? loadState.UnassignedTrailerBytes : null;

            decision.EncodedPayload = ItemSaveCodec.EncodeMultiPageSave(
                savePages,
                includeIdentityTrailer: true,
                unassignedTrailerBytes: unassigned);
            decision.Action = InventorySaveAction.WriteUpgraded;
            decision.Note = decision.Backup != null
                ? "prepared save payload with backup status=" + decision.Backup.Status
                : "prepared save payload for new save file";
            return decision;
        }

        public static InventoryLoadApplyResult DecodeInventoryLoad(
            object stateKey,
            byte[] payload,
            int expectedLegacyPageCount,
            string saveFilePath,
            IdentityIndex index,
            SourceAliasTable aliasTable,
            IList<InventoryPageData> targetPages = null)
        {
            InventoryLoadApplyResult output = new InventoryLoadApplyResult();
            InventoryLoadState state = GetOrCreateLoadState(stateKey);
            output.State = state;

            if (payload == null || payload.Length == 0)
            {
                state.LoadedFromFile = false;
                state.CanSafelyOverwriteOriginal = true;
                state.UnsafeOverwriteReason = string.Empty;
                state.SaveFilePath = saveFilePath ?? string.Empty;
                state.UnassignedTrailerBytes = new byte[0];
                output.Note = "empty inventory payload";
                return output;
            }

            MultiPageSaveDecodeResult decode = ItemSaveCodec.DecodeMultiPageSave(
                payload,
                index,
                dependencies: null,
                expectedLegacyPageCount: expectedLegacyPageCount);

            output.DecodeResult = decode;
            state.LoadedFromFile = true;
            state.HasIdentityTrailer = decode.HasIdentityTrailer;
            state.IsExtendedContainer = decode.IsExtendedContainer;
            state.CanSafelyOverwriteOriginal = decode.CanSafelyOverwriteOriginal;
            state.UnsafeOverwriteReason = decode.UnsafeOverwriteReason ?? string.Empty;
            state.SaveFilePath = saveFilePath ?? string.Empty;
            state.UnassignedTrailerBytes = decode.UnassignedTrailerBytes != null
                ? CopyBytes(decode.UnassignedTrailerBytes)
                : new byte[0];

            int aliasCount = 0;
            int missingCount = 0;

            for (int pageIndex = 0; pageIndex < decode.Pages.Count; pageIndex++)
            {
                DecodedSavePage decodedPage = decode.Pages[pageIndex];
                if (decodedPage == null)
                {
                    continue;
                }

                for (int slotIndex = 0; slotIndex < decodedPage.Slots.Count; slotIndex++)
                {
                    DecodedSaveSlot slot = decodedPage.Slots[slotIndex];
                    if (slot == null || slot.Item == null || slot.Identity == null)
                    {
                        continue;
                    }

                    if (!slot.IdentityRestored
                        && slot.HasIdentityBlock
                        && !string.IsNullOrEmpty(slot.Identity.SourceKey)
                        && !string.IsNullOrEmpty(slot.Identity.RelativePath)
                        && aliasTable != null
                        && index != null)
                    {
                        EAssetType lookupType = slot.Identity.Key.Type == EAssetType.NONE
                            ? EAssetType.ITEM
                            : slot.Identity.Key.Type;

                        IdentityRecord liveRecord;
                        AliasLookupResult aliasResult;
                        if (aliasTable.TryResolveLiveRecord(
                            index,
                            lookupType,
                            slot.Identity.SourceKey,
                            slot.Identity.RelativePath,
                            out liveRecord,
                            out aliasResult)
                            && liveRecord != null)
                        {
                            bool inConflict = index.IsCrossSourceConflict(new AssetIdKey(liveRecord.Type, liveRecord.Id));
                            ItemIdentity aliasIdentity = ItemIdentity.FromRecord(
                                liveRecord,
                                inConflict,
                                "alias-fallback",
                                aliasResult != null ? aliasResult.Reason : "resolved via alias table");

                            byte[] copiedState = CopyBytes(slot.Item.state);
                            Item rebound = new Item(liveRecord.Id, slot.Item.amount, slot.Item.quality, copiedState);
                            ItemIdentityTable.Stamp(rebound, aliasIdentity);

                            slot.Item = rebound;
                            slot.Identity = aliasIdentity;
                            slot.IdentityRestored = true;
                            slot.DecodeNote = aliasIdentity.Reason;
                            aliasCount++;
                            continue;
                        }
                    }

                    if (!slot.Identity.Stamped)
                    {
                        missingCount++;
                    }
                }
            }

            state.AliasResolvedCount = aliasCount;
            state.MissingPreservedCount = missingCount;
            output.AliasResolvedCount = aliasCount;
            output.MissingPreservedCount = missingCount;
            output.ShouldReplaceInventoryContents = decode.IsExtendedContainer
                || decode.HasIdentityTrailer
                || aliasCount > 0;

            if (targetPages != null)
            {
                ApplyDecodeToPageBuffers(decode, targetPages, out int pagesApplied, out int itemsLoaded);
                output.PagesApplied = pagesApplied;
                output.ItemsLoaded = itemsLoaded;
            }

            output.Note = "decoded pages=" + decode.Pages.Count
                + ", extended=" + decode.IsExtendedContainer
                + ", hasTrailer=" + decode.HasIdentityTrailer
                + ", safeOverwrite=" + decode.CanSafelyOverwriteOriginal
                + ", aliasResolved=" + aliasCount
                + ", preservedOrUnresolved=" + missingCount;
            return output;
        }

        public static void ApplyDecodeToUnturnedPages(
            MultiPageSaveDecodeResult decode,
            IList<Items> pages,
            int maxPageCount,
            out int pagesApplied,
            out int itemsLoaded)
        {
            pagesApplied = 0;
            itemsLoaded = 0;
            if (decode == null || pages == null || maxPageCount <= 0)
            {
                return;
            }

            int pageLimit = Math.Min(pages.Count, maxPageCount);
            for (int i = 0; i < decode.Pages.Count; i++)
            {
                DecodedSavePage decodedPage = decode.Pages[i];
                if (decodedPage == null || decodedPage.PageIndex >= pageLimit)
                {
                    continue;
                }

                Items page = pages[decodedPage.PageIndex];
                if (page == null)
                {
                    continue;
                }

                page.clear();
                page.loadSize(decodedPage.Width, decodedPage.Height);
                pagesApplied++;

                for (int slotIndex = 0; slotIndex < decodedPage.Slots.Count; slotIndex++)
                {
                    DecodedSaveSlot slot = decodedPage.Slots[slotIndex];
                    if (slot == null || slot.Item == null)
                    {
                        continue;
                    }

                    page.loadItem(slot.X, slot.Y, slot.Rot, slot.Item);
                    itemsLoaded++;
                }
            }
        }

        private static void ApplyDecodeToPageBuffers(
            MultiPageSaveDecodeResult decode,
            IList<InventoryPageData> targetPages,
            out int pagesApplied,
            out int itemsLoaded)
        {
            pagesApplied = 0;
            itemsLoaded = 0;
            if (decode == null || targetPages == null)
            {
                return;
            }

            targetPages.Clear();
            for (int i = 0; i < decode.Pages.Count; i++)
            {
                DecodedSavePage decodedPage = decode.Pages[i];
                if (decodedPage == null)
                {
                    continue;
                }

                InventoryPageData pageBuffer = new InventoryPageData(
                    decodedPage.PageIndex,
                    decodedPage.Width,
                    decodedPage.Height);
                for (int slotIndex = 0; slotIndex < decodedPage.Slots.Count; slotIndex++)
                {
                    DecodedSaveSlot slot = decodedPage.Slots[slotIndex];
                    if (slot == null || slot.Item == null)
                    {
                        continue;
                    }

                    pageBuffer.Slots.Add(new InventorySlotData(slot.X, slot.Y, slot.Rot, slot.Item));
                    itemsLoaded++;
                }

                targetPages.Add(pageBuffer);
                pagesApplied++;
            }
        }

        private static List<SavePage> BuildSavePages(IList<InventoryPageData> pages)
        {
            List<SavePage> result = new List<SavePage>(pages != null ? pages.Count : 0);
            if (pages == null)
            {
                return result;
            }

            for (int i = 0; i < pages.Count; i++)
            {
                InventoryPageData page = pages[i];
                if (page == null)
                {
                    continue;
                }

                List<SaveItemSlot> slots = new List<SaveItemSlot>(page.Slots.Count);
                for (int j = 0; j < page.Slots.Count; j++)
                {
                    InventorySlotData slot = page.Slots[j];
                    if (slot == null || slot.Item == null)
                    {
                        continue;
                    }

                    slots.Add(new SaveItemSlot(slot.X, slot.Y, slot.Rot, slot.Item));
                }

                result.Add(new SavePage(page.PageIndex, page.Width, page.Height, slots));
            }

            return result;
        }

        private static byte[] CopyBytes(byte[] source)
        {
            if (source == null || source.Length == 0)
            {
                return new byte[0];
            }

            byte[] copy = new byte[source.Length];
            Buffer.BlockCopy(source, 0, copy, 0, source.Length);
            return copy;
        }
    }
}
