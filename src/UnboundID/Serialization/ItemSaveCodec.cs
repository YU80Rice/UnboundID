using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Resolution;

namespace UnboundID.Serialization
{
    /// <summary>
    /// Delegate matching <see cref="ContextResolver.Resolve"/> so tests can inject per-slot
    /// resolution faults without altering production resolution logic.
    /// </summary>
    internal delegate ResolutionResult SlotResolutionFunc(
        IdentityIndex index,
        EAssetType type,
        ushort id,
        ResolveContext context);

    /// <summary>
    /// One inventory-style item slot passed into <see cref="ItemSaveCodec.EncodeSaveBlock"/>.
    /// </summary>
    internal sealed class SaveItemSlot
    {
        public byte X;
        public byte Y;
        public byte Rot;
        public Item Item;
        public uint? ExplicitSlotIndex;

        public SaveItemSlot()
        {
        }

        public SaveItemSlot(byte x, byte y, byte rot, Item item)
        {
            X = x;
            Y = y;
            Rot = rot;
            Item = item;
        }
    }

    /// <summary>
    /// One inventory page passed into <see cref="ItemSaveCodec.EncodeMultiPageSave"/>.
    /// </summary>
    internal sealed class SavePage
    {
        public ushort PageIndex;
        public byte Width;
        public byte Height;
        public IList<SaveItemSlot> Slots;

        public SavePage()
        {
        }

        public SavePage(ushort pageIndex, byte width, byte height, IList<SaveItemSlot> slots)
        {
            PageIndex = pageIndex;
            Width = width;
            Height = height;
            Slots = slots;
        }
    }

    /// <summary>
    /// One decoded item slot produced by <see cref="ItemSaveCodec.DecodeSaveBlock"/> or
    /// <see cref="ItemSaveCodec.DecodeMultiPageSave"/>. Always keeps the reconstructed
    /// <see cref="Item"/> (with raw id/amount/quality/state intact) alongside the side-table <see cref="Identity"/>.
    /// </summary>
    internal sealed class DecodedSaveSlot
    {
        public ushort PageIndex;
        public uint SlotIndex;
        public byte X;
        public byte Y;
        public byte Rot;
        public Item Item;
        public ItemIdentity Identity;
        public bool HasIdentityBlock;
        public bool HistoricallyConfirmed;
        public bool IdentityRestored;
        public string DecodeNote = string.Empty;
    }

    /// <summary>
    /// One decoded page produced by <see cref="ItemSaveCodec.DecodeMultiPageSave"/>.
    /// </summary>
    internal sealed class DecodedSavePage
    {
        public ushort PageIndex;
        public byte Width;
        public byte Height;
        public bool Truncated;
        public bool HeaderDamaged;
        public readonly List<DecodedSaveSlot> Slots = new List<DecodedSaveSlot>();
        public readonly List<string> Warnings = new List<string>();
        internal byte[] RawDamagedPageFrame = new byte[0];
        internal byte[] PreservedPageTrailingBytes = new byte[0];
    }

    /// <summary>
    /// Complete result of decoding one single-page save payload.
    /// Individual entry failures never discard valid vanilla items or crash the whole load,
    /// and unassignable or unknown raw bytes are retained for lossless re-save.
    /// </summary>
    internal sealed class SaveDecodeResult
    {
        public byte FormatVersion;
        public byte Width;
        public byte Height;
        public bool IsExtendedContainer;
        public bool HasIdentityTrailer;
        public bool UnsafeToOverwriteSource;
        public string UnsafeOverwriteReason = string.Empty;
        public string TrailerStatus = "none";
        public byte[] RawPayload = new byte[0];
        public byte[] RawTrailerBytes = new byte[0];
        public byte[] UnassignedTrailerBytes = new byte[0];
        public readonly List<DecodedSaveSlot> Slots = new List<DecodedSaveSlot>();
        public readonly List<string> Warnings = new List<string>();
        internal bool HasUntrustedTrailerBoundary;
        internal byte[] PreservedPageTrailingBytes = new byte[0];

        public bool CanSafelyOverwriteOriginal
        {
            get { return !UnsafeToOverwriteSource; }
        }
    }

    /// <summary>
    /// Complete result of decoding a multi-page save payload (extended UBXS or legacy vanilla multi-page).
    /// Faults on one page or one slot never drop neighboring slots or pages.
    /// </summary>
    internal sealed class MultiPageSaveDecodeResult
    {
        public byte FormatVersion;
        public bool IsExtendedContainer;
        public bool HasIdentityTrailer;
        public bool UnsafeToOverwriteSource;
        public string UnsafeOverwriteReason = string.Empty;
        public string TrailerStatus = "none";
        public byte[] RawPayload = new byte[0];
        public byte[] RawTrailerBytes = new byte[0];
        public byte[] UnassignedTrailerBytes = new byte[0];
        public readonly List<DecodedSavePage> Pages = new List<DecodedSavePage>();
        public readonly List<string> Warnings = new List<string>();
        internal bool HasUntrustedTrailerBoundary;

        public bool CanSafelyOverwriteOriginal
        {
            get { return !UnsafeToOverwriteSource; }
        }
    }

    /// <summary>
    /// Save-style round-trip carrier for P4 identity preservation without vanilla 255-slot,
    /// 255-byte state, or single-page limits.
    ///
    /// Byte layouts:
    ///   1. Vanilla-compatible single-page (when slots &lt;= 255 and all state &lt;= 255):
    ///      [Vanilla Block prefix]  PlayerInventory single-page layout (ver=5, width, height, count, items).
    ///      [Optional UBID v1]      Magic "UBID" + ver(1) + flags(0) + entryCount(u16) +
    ///                              length(u16)-framed entries with SlotIndex(u16) + CRC32;
    ///                              auto-upgrades to UBID v2 if any entry body exceeds 65535 bytes.
    ///   2. Extended container ("UBXS", used when slots &gt; 255, state &gt; 255, or multi-page):
    ///      [UBXS container]        Magic "UBXS" + ver(1) + flags(0) + logicalVer(5) + reserved(0) +
    ///                              pageCount(u32) + page-length(u32)-framed pages with PageIndex(u16),
    ///                              SlotCount(u32), and length(u32)+CRC32-framed slots (StateLength u32).
    ///      [Optional UBID v2]      Magic "UBID" + ver(2) + flags(0) + entryCount(u32) +
    ///                              length(u32)-framed entries with PageIndex(u16) + SlotIndex(u32) + CRC32.
    /// </summary>
    internal static class ItemSaveCodec
    {
        public const byte VanillaInventorySaveVersion = 5;
        public const byte TrailerVersion = 1;
        public const byte TrailerVersionV2 = 2;
        public const byte ExtendedContainerVersion = 1;
        private const int VanillaBlockBufferLimit = 65535;

        private const byte EntryFlagHasIdentity = 0x01;
        private const byte EntryFlagWasConfirmed = 0x02;
        private const byte EntryFlagHasSlotBinding = 0x04;
        private const byte KnownEntryFlagsMask = EntryFlagHasIdentity | EntryFlagWasConfirmed | EntryFlagHasSlotBinding;

        private static readonly byte[] TrailerMagic = new byte[] { (byte)'U', (byte)'B', (byte)'I', (byte)'D' };
        private static readonly byte[] ExtendedContainerMagic = new byte[] { (byte)'U', (byte)'B', (byte)'X', (byte)'S' };
        private static readonly byte[] EmptyBytes = new byte[0];
        private static readonly object BlockSync = new object();

        public static byte[] EncodeSingleItem(Item item, bool includeIdentityTrailer = true)
        {
            List<SaveItemSlot> slots = new List<SaveItemSlot>(1);
            if (item != null)
            {
                slots.Add(new SaveItemSlot(0, 0, 0, item));
            }
            return EncodeSaveBlock(1, 1, slots, includeIdentityTrailer, null);
        }

        public static byte[] EncodeSaveBlock(
            byte width,
            byte height,
            IList<SaveItemSlot> slots,
            bool includeIdentityTrailer = true,
            byte[] unassignedTrailerBytes = null)
        {
            List<SaveItemSlot> validSlots = CollectValidSlots(slots);
            bool fitsVanilla = FitsVanillaPageLimits(validSlots);

            if (!includeIdentityTrailer)
            {
                if (fitsVanilla)
                {
                    return EncodeVanillaPrefix(width, height, validSlots);
                }

                List<NormalizedSavePage> extendedOnlyPages = new List<NormalizedSavePage>(1);
                extendedOnlyPages.Add(new NormalizedSavePage(0, width, height, validSlots));
                return EncodeExtendedContainer(extendedOnlyPages);
            }

            List<NormalizedSavePage> pages = new List<NormalizedSavePage>(1);
            pages.Add(new NormalizedSavePage(0, width, height, validSlots));

            if (fitsVanilla)
            {
                byte[][] v1Bodies;
                bool fitsV1Trailer = TryBuildTrailerEntryBodies(pages, false, out v1Bodies);
                if (fitsV1Trailer)
                {
                    byte[] vanillaBytes = EncodeVanillaPrefix(width, height, validSlots);
                    byte[] trailerV1 = EncodeIdentityTrailerFromBodies(TrailerVersion, v1Bodies, unassignedTrailerBytes);
                    return CombineTwo(vanillaBytes, trailerV1);
                }

                byte[] vanillaPrefix = EncodeVanillaPrefix(width, height, validSlots);
                byte[][] v2Bodies;
                TryBuildTrailerEntryBodies(pages, true, out v2Bodies);
                byte[] trailerV2 = EncodeIdentityTrailerFromBodies(TrailerVersionV2, v2Bodies, unassignedTrailerBytes);
                return CombineTwo(vanillaPrefix, trailerV2);
            }

            byte[] containerBytes = EncodeExtendedContainer(pages);
            byte[][] extendedTrailerBodies;
            TryBuildTrailerEntryBodies(pages, true, out extendedTrailerBodies);
            byte[] extendedTrailerBytes = EncodeIdentityTrailerFromBodies(TrailerVersionV2, extendedTrailerBodies, unassignedTrailerBytes);
            return CombineTwo(containerBytes, extendedTrailerBytes);
        }

        /// <summary>
        /// Re-encodes a decoded single-page save result while preserving raw trailer bytes for
        /// unknown or unsupported trailer formats and any unassigned trailer slices.
        /// </summary>
        public static byte[] EncodeFromDecodeResult(SaveDecodeResult decoded)
        {
            if (decoded == null)
            {
                return EncodeSaveBlock(0, 0, null, false, null);
            }

            bool preserveExplicitIndices = decoded.PreservedPageTrailingBytes != null && decoded.PreservedPageTrailingBytes.Length > 0;
            List<SaveItemSlot> slots = CollectSlotsAndCheckStamped(decoded.Slots, preserveExplicitIndices, out bool anyStructuredOrStamped);
            bool hasPageTrailing = decoded.PreservedPageTrailingBytes != null && decoded.PreservedPageTrailingBytes.Length > 0;
            bool forceExtended = hasPageTrailing || HasExplicitSlotIndices(slots);

            bool preserveRawTrailer = ShouldPreserveRawTrailer(
                decoded.HasUntrustedTrailerBoundary,
                decoded.UnsafeToOverwriteSource,
                decoded.TrailerStatus,
                anyStructuredOrStamped,
                decoded.RawTrailerBytes);

            if (preserveRawTrailer)
            {
                byte[] itemPrefix;
                if (!forceExtended && !decoded.IsExtendedContainer && FitsVanillaPageLimits(slots))
                {
                    itemPrefix = EncodeVanillaPrefix(decoded.Width, decoded.Height, slots);
                }
                else
                {
                    List<NormalizedSavePage> pages = new List<NormalizedSavePage>(1);
                    pages.Add(new NormalizedSavePage(0, decoded.Width, decoded.Height, slots, false, EmptyBytes, decoded.PreservedPageTrailingBytes));
                    itemPrefix = EncodeExtendedContainer(pages);
                }

                return CombineTwo(itemPrefix, decoded.RawTrailerBytes);
            }

            bool hasAnyTrailerToEmit = decoded.HasIdentityTrailer
                || anyStructuredOrStamped
                || (decoded.UnassignedTrailerBytes != null && decoded.UnassignedTrailerBytes.Length > 0);

            if (forceExtended)
            {
                List<NormalizedSavePage> pages = new List<NormalizedSavePage>(1);
                pages.Add(new NormalizedSavePage(0, decoded.Width, decoded.Height, slots, false, EmptyBytes, decoded.PreservedPageTrailingBytes));
                byte[] containerBytes = EncodeExtendedContainer(pages);
                if (!hasAnyTrailerToEmit)
                {
                    return containerBytes;
                }

                byte[][] bodies;
                TryBuildTrailerEntryBodies(pages, true, out bodies);
                byte[] trailerBytes = EncodeIdentityTrailerFromBodies(TrailerVersionV2, bodies, decoded.UnassignedTrailerBytes);
                return CombineTwo(containerBytes, trailerBytes);
            }

            if (!hasAnyTrailerToEmit)
            {
                return EncodeSaveBlock(decoded.Width, decoded.Height, slots, false, null);
            }

            return EncodeSaveBlock(decoded.Width, decoded.Height, slots, true, decoded.UnassignedTrailerBytes);
        }

        /// <summary>
        /// Encodes a multi-page inventory/container archive without vanilla 255-slot or 255-byte state limits.
        /// When <paramref name="includeIdentityTrailer"/> is false, all pages match sequential indices 0..N-1,
        /// and all pages fit vanilla byte limits, emits a genuine vanilla multi-page <see cref="Block"/> stream;
        /// otherwise emits UBXS to preserve sparse/non-sequential PageIndex values.
        /// </summary>
        public static byte[] EncodeMultiPageSave(
            IList<SavePage> pages,
            bool includeIdentityTrailer = true,
            byte[] unassignedTrailerBytes = null)
        {
            List<NormalizedSavePage> normalized = NormalizePages(pages);
            bool fitsVanillaStream = AllPagesFitVanillaSequentialStream(normalized);

            if (!includeIdentityTrailer)
            {
                return fitsVanillaStream
                    ? EncodeVanillaMultiPagePrefix(normalized)
                    : EncodeExtendedContainer(normalized);
            }

            if (fitsVanillaStream)
            {
                return EncodeVanillaMultiPageWithOptionalTrailer(
                    normalized,
                    unassignedTrailerBytes,
                    omitTrailerWhenZeroIdentity: true);
            }

            byte[] containerBytes = EncodeExtendedContainer(normalized);
            byte[][] bodies;
            TryBuildTrailerEntryBodies(normalized, true, out bodies);
            byte[] trailerBytes = EncodeIdentityTrailerFromBodies(TrailerVersionV2, bodies, unassignedTrailerBytes);
            return CombineTwo(containerBytes, trailerBytes);
        }

        /// <summary>
        /// Re-encodes a decoded multi-page result while preserving opaque/untrusted trailers,
        /// damaged page headers, bad slot frames, and unassigned bytes without throwing on duplicate PageIndex.
        /// </summary>
        public static byte[] EncodeFromMultiPageDecodeResult(MultiPageSaveDecodeResult decoded)
        {
            if (decoded == null)
            {
                return EncodeMultiPageSave(null, false, null);
            }

            bool anyStructuredOrStamped;
            bool anyPageDamageOrTrailing;
            List<NormalizedSavePage> normalized = CollectNormalizedDecodedPages(
                decoded.Pages,
                out anyStructuredOrStamped,
                out anyPageDamageOrTrailing);

            bool preserveRawTrailer = ShouldPreserveRawTrailer(
                decoded.HasUntrustedTrailerBoundary,
                decoded.UnsafeToOverwriteSource,
                decoded.TrailerStatus,
                anyStructuredOrStamped,
                decoded.RawTrailerBytes);

            if (preserveRawTrailer)
            {
                byte[] prefix = (!decoded.IsExtendedContainer && !anyPageDamageOrTrailing && AllPagesFitVanillaSequentialStream(normalized))
                    ? EncodeVanillaMultiPagePrefix(normalized)
                    : EncodeExtendedContainer(normalized);
                return CombineTwo(prefix, decoded.RawTrailerBytes);
            }

            bool hasAnyTrailerToEmit = decoded.HasIdentityTrailer
                || anyStructuredOrStamped
                || (decoded.UnassignedTrailerBytes != null && decoded.UnassignedTrailerBytes.Length > 0);

            if (!hasAnyTrailerToEmit)
            {
                if (!decoded.IsExtendedContainer && !anyPageDamageOrTrailing && AllPagesFitVanillaSequentialStream(normalized))
                {
                    return EncodeVanillaMultiPagePrefix(normalized);
                }

                return EncodeExtendedContainer(normalized);
            }

            if (!decoded.IsExtendedContainer && !anyPageDamageOrTrailing && AllPagesFitVanillaSequentialStream(normalized))
            {
                return EncodeVanillaMultiPageWithOptionalTrailer(
                    normalized,
                    decoded.UnassignedTrailerBytes,
                    omitTrailerWhenZeroIdentity: !decoded.HasIdentityTrailer);
            }

            byte[] containerBytes = EncodeExtendedContainer(normalized);
            byte[][] bodies;
            TryBuildTrailerEntryBodies(normalized, true, out bodies);
            byte[] trailerBytes = EncodeIdentityTrailerFromBodies(TrailerVersionV2, bodies, decoded.UnassignedTrailerBytes);
            return CombineTwo(containerBytes, trailerBytes);
        }

        private static byte[] EncodeVanillaMultiPageWithOptionalTrailer(
            List<NormalizedSavePage> normalized,
            byte[] unassignedTrailerBytes,
            bool omitTrailerWhenZeroIdentity)
        {
            bool hasUnassigned = unassignedTrailerBytes != null && unassignedTrailerBytes.Length > 0;
            bool useV2Layout = normalized.Count > 1;
            byte[][] bodies;
            bool fitsUShortLengths = TryBuildTrailerEntryBodies(normalized, useV2Layout, out bodies);

            if (omitTrailerWhenZeroIdentity && !HasAnyIdentityBody(bodies) && !hasUnassigned)
            {
                return EncodeVanillaMultiPagePrefix(normalized);
            }

            byte[] vanillaPrefix = EncodeVanillaMultiPagePrefix(normalized);
            if (!useV2Layout && fitsUShortLengths)
            {
                byte[] trailerV1 = EncodeIdentityTrailerFromBodies(TrailerVersion, bodies, unassignedTrailerBytes);
                return CombineTwo(vanillaPrefix, trailerV1);
            }

            if (!useV2Layout)
            {
                TryBuildTrailerEntryBodies(normalized, true, out bodies);
            }

            byte[] trailerV2 = EncodeIdentityTrailerFromBodies(TrailerVersionV2, bodies, unassignedTrailerBytes);
            return CombineTwo(vanillaPrefix, trailerV2);
        }

        private static bool HasAnyIdentityBody(byte[][] entryBodies)
        {
            if (entryBodies == null)
            {
                return false;
            }

            for (int index = 0; index < entryBodies.Length; index++)
            {
                if (entryBodies[index] != null && entryBodies[index].Length > 0)
                {
                    return true;
                }
            }

            return false;
        }

        public static SaveDecodeResult DecodeSaveBlock(
            byte[] payload,
            IdentityIndex index,
            IDependencyProvider dependencies = null)
        {
            return DecodeSaveBlock(payload, index, dependencies, null);
        }

        internal static SaveDecodeResult DecodeSaveBlock(
            byte[] payload,
            IdentityIndex index,
            IDependencyProvider dependencies,
            SlotResolutionFunc resolverOverride)
        {
            SaveDecodeResult result = new SaveDecodeResult();
            if (payload == null)
            {
                result.UnsafeToOverwriteSource = true;
                result.UnsafeOverwriteReason = "save payload is null";
                result.Warnings.Add("save payload is null");
                return result;
            }

            result.RawPayload = CopySlice(payload, 0, payload.Length);
            if (payload.Length < 4)
            {
                result.UnsafeToOverwriteSource = true;
                result.UnsafeOverwriteReason = "save payload is shorter than 4-byte header";
                result.Warnings.Add("save payload is shorter than the 4-byte header");
                return result;
            }

            bool isExtended = MatchesMagic(payload, 0, ExtendedContainerMagic);
            result.IsExtendedContainer = isExtended;

            List<RawSlotData> rawSlots;
            List<ParsedPageInfo> parsedPages = null;
            List<byte[]> containerUnassignedChunks = null;
            HashSet<ushort> duplicatePageIndices = null;
            bool containerTruncated = false;
            bool containerHadSlotErrors = false;
            int trailerOffset;

            if (isExtended)
            {
                trailerOffset = ParseExtendedContainer(
                    payload,
                    result.Warnings,
                    out byte logicalVersion,
                    out parsedPages,
                    out rawSlots,
                    out containerUnassignedChunks,
                    out duplicatePageIndices,
                    out containerTruncated,
                    out containerHadSlotErrors);

                result.FormatVersion = logicalVersion;
                if (parsedPages.Count > 1)
                {
                    result.HasIdentityTrailer = false;
                    result.TrailerStatus = "rejected-multipage";
                    result.UnsafeToOverwriteSource = true;
                    result.UnsafeOverwriteReason = "multi-page UBXS payload rejected by single-page DecodeSaveBlock";
                    result.UnassignedTrailerBytes = CopySlice(payload, 0, payload.Length);
                    result.Warnings.Add("multi-page UBXS payload (" + parsedPages.Count + " pages) rejected by single-page DecodeSaveBlock; use DecodeMultiPageSave");
                    return result;
                }

                if (parsedPages.Count > 0)
                {
                    result.Width = parsedPages[0].Width;
                    result.Height = parsedPages[0].Height;
                    result.PreservedPageTrailingBytes = parsedPages[0].PreservedPageTrailingBytes ?? EmptyBytes;
                }
            }
            else
            {
                trailerOffset = ParseVanillaPrefix(payload, result, out rawSlots, out containerTruncated);
            }

            if (rawSlots.Count == 0 && result.Warnings.Count > 0 && trailerOffset <= 0)
            {
                result.UnsafeToOverwriteSource = true;
                result.UnsafeOverwriteReason = "unreadable save prefix";
                if (payload.Length > 0)
                {
                    result.UnassignedTrailerBytes = CopySlice(payload, 0, payload.Length);
                }
                return result;
            }

            TrailerParseMeta trailerMeta = new TrailerParseMeta();
            SerializedIdentityEntry[] entries = containerTruncated
                ? SetPrefixTruncatedTrailer(payload, trailerOffset, isExtended, containerUnassignedChunks, result.Warnings, trailerMeta)
                : ParseIdentityTrailer(payload, trailerOffset, rawSlots, duplicatePageIndices, containerHadSlotErrors, containerUnassignedChunks, result.Warnings, trailerMeta);

            result.HasIdentityTrailer = trailerMeta.HasIdentityTrailer;
            result.TrailerStatus = trailerMeta.TrailerStatus;
            result.RawTrailerBytes = trailerMeta.RawTrailerBytes;
            result.UnassignedTrailerBytes = trailerMeta.UnassignedTrailerBytes;
            result.HasUntrustedTrailerBoundary = trailerMeta.HasUntrustedTrailerBoundary;

            if (containerTruncated || containerHadSlotErrors || trailerMeta.UnsafeToOverwriteSource)
            {
                result.UnsafeToOverwriteSource = true;
                result.UnsafeOverwriteReason = BuildUnsafeReason(containerTruncated, containerHadSlotErrors, trailerMeta);
            }

            SlotResolutionFunc resolver = resolverOverride ?? ContextResolver.Resolve;
            for (int slotIndex = 0; slotIndex < rawSlots.Count; slotIndex++)
            {
                RawSlotData raw = rawSlots[slotIndex];
                SerializedIdentityEntry entry = entries != null && slotIndex < entries.Length ? entries[slotIndex] : null;
                DecodedSaveSlot decoded = DecodeOneSlot(raw, entry, index, dependencies, resolver, result.Warnings);
                result.Slots.Add(decoded);
            }

            return result;
        }

        public static MultiPageSaveDecodeResult DecodeMultiPageSave(
            byte[] payload,
            IdentityIndex index,
            IDependencyProvider dependencies = null,
            int expectedLegacyPageCount = 0)
        {
            return DecodeMultiPageSave(payload, index, dependencies, expectedLegacyPageCount, null);
        }

        internal static MultiPageSaveDecodeResult DecodeMultiPageSave(
            byte[] payload,
            IdentityIndex index,
            IDependencyProvider dependencies,
            int expectedLegacyPageCount,
            SlotResolutionFunc resolverOverride)
        {
            MultiPageSaveDecodeResult result = new MultiPageSaveDecodeResult();
            if (payload == null)
            {
                result.UnsafeToOverwriteSource = true;
                result.UnsafeOverwriteReason = "save payload is null";
                result.Warnings.Add("save payload is null");
                return result;
            }

            result.RawPayload = CopySlice(payload, 0, payload.Length);
            if (payload.Length < 1)
            {
                result.UnsafeToOverwriteSource = true;
                result.UnsafeOverwriteReason = "save payload is empty";
                result.Warnings.Add("save payload is empty");
                return result;
            }

            bool isExtended = payload.Length >= ExtendedContainerMagic.Length
                && MatchesMagic(payload, 0, ExtendedContainerMagic);
            result.IsExtendedContainer = isExtended;

            List<ParsedPageInfo> parsedPages;
            List<RawSlotData> rawSlots;
            List<byte[]> containerUnassignedChunks = null;
            HashSet<ushort> duplicatePageIndices = null;
            bool containerTruncated;
            bool containerHadSlotErrors = false;
            int trailerOffset;

            if (isExtended)
            {
                trailerOffset = ParseExtendedContainer(
                    payload,
                    result.Warnings,
                    out byte logicalVersion,
                    out parsedPages,
                    out rawSlots,
                    out containerUnassignedChunks,
                    out duplicatePageIndices,
                    out containerTruncated,
                    out containerHadSlotErrors);
                result.FormatVersion = logicalVersion;
            }
            else
            {
                trailerOffset = ParseVanillaMultiPagePrefix(
                    payload,
                    expectedLegacyPageCount,
                    result,
                    out parsedPages,
                    out rawSlots,
                    out containerTruncated);
            }

            if (rawSlots.Count == 0 && parsedPages.Count == 0 && result.Warnings.Count > 0 && trailerOffset <= 0)
            {
                result.UnsafeToOverwriteSource = true;
                result.UnsafeOverwriteReason = "unreadable multi-page save prefix";
                if (payload.Length > 0)
                {
                    result.UnassignedTrailerBytes = CopySlice(payload, 0, payload.Length);
                }
                return result;
            }

            TrailerParseMeta trailerMeta = new TrailerParseMeta();
            SerializedIdentityEntry[] entries = containerTruncated
                ? SetPrefixTruncatedTrailer(payload, trailerOffset, isExtended, containerUnassignedChunks, result.Warnings, trailerMeta)
                : ParseIdentityTrailer(payload, trailerOffset, rawSlots, duplicatePageIndices, containerHadSlotErrors, containerUnassignedChunks, result.Warnings, trailerMeta);

            result.HasIdentityTrailer = trailerMeta.HasIdentityTrailer;
            result.TrailerStatus = trailerMeta.TrailerStatus;
            result.RawTrailerBytes = trailerMeta.RawTrailerBytes;
            result.UnassignedTrailerBytes = trailerMeta.UnassignedTrailerBytes;
            result.HasUntrustedTrailerBoundary = trailerMeta.HasUntrustedTrailerBoundary;

            if (containerTruncated || containerHadSlotErrors || trailerMeta.UnsafeToOverwriteSource)
            {
                result.UnsafeToOverwriteSource = true;
                result.UnsafeOverwriteReason = BuildUnsafeReason(containerTruncated, containerHadSlotErrors, trailerMeta);
            }

            SlotResolutionFunc resolver = resolverOverride ?? ContextResolver.Resolve;

            int flatOffset = 0;
            for (int pageListIndex = 0; pageListIndex < parsedPages.Count; pageListIndex++)
            {
                ParsedPageInfo pageInfo = parsedPages[pageListIndex];
                DecodedSavePage decodedPage = new DecodedSavePage();
                decodedPage.PageIndex = pageInfo.PageIndex;
                decodedPage.Width = pageInfo.Width;
                decodedPage.Height = pageInfo.Height;
                decodedPage.Truncated = pageInfo.Truncated;
                decodedPage.HeaderDamaged = pageInfo.HeaderDamaged;
                decodedPage.RawDamagedPageFrame = pageInfo.RawDamagedPageFrame ?? EmptyBytes;
                decodedPage.PreservedPageTrailingBytes = pageInfo.PreservedPageTrailingBytes ?? EmptyBytes;

                for (int warnIndex = 0; warnIndex < pageInfo.Warnings.Count; warnIndex++)
                {
                    decodedPage.Warnings.Add(pageInfo.Warnings[warnIndex]);
                }

                for (int slotInPage = 0; slotInPage < pageInfo.SlotCount; slotInPage++)
                {
                    RawSlotData raw = rawSlots[flatOffset];
                    SerializedIdentityEntry entry = entries != null && flatOffset < entries.Length ? entries[flatOffset] : null;
                    DecodedSaveSlot decodedSlot = DecodeOneSlot(raw, entry, index, dependencies, resolver, result.Warnings);
                    decodedPage.Slots.Add(decodedSlot);
                    flatOffset++;
                }

                result.Pages.Add(decodedPage);
            }

            return result;
        }

        private static List<SaveItemSlot> CollectValidSlots(IList<SaveItemSlot> slots)
        {
            List<SaveItemSlot> valid = new List<SaveItemSlot>();
            if (slots == null)
            {
                return valid;
            }

            for (int index = 0; index < slots.Count; index++)
            {
                SaveItemSlot slot = slots[index];
                if (slot != null && slot.Item != null)
                {
                    valid.Add(slot);
                }
            }

            return valid;
        }

        private static List<SaveItemSlot> CollectSlotsAndCheckStamped(
            IList<DecodedSaveSlot> decodedSlots,
            bool preserveExplicitSlotIndices,
            out bool anyStructuredOrStamped)
        {
            anyStructuredOrStamped = false;
            List<SaveItemSlot> slots = new List<SaveItemSlot>(decodedSlots != null ? decodedSlots.Count : 0);
            if (decodedSlots == null)
            {
                return slots;
            }

            for (int index = 0; index < decodedSlots.Count; index++)
            {
                DecodedSaveSlot slot = decodedSlots[index];
                if (slot == null || slot.Item == null)
                {
                    continue;
                }

                SaveItemSlot saveSlot = new SaveItemSlot(slot.X, slot.Y, slot.Rot, slot.Item);
                if (preserveExplicitSlotIndices)
                {
                    saveSlot.ExplicitSlotIndex = slot.SlotIndex;
                }
                slots.Add(saveSlot);

                ItemIdentity current;
                if (ItemIdentityTable.TryGet(slot.Item, out current) && current != null
                    && (current.Stamped || HasStructuredFields(current)))
                {
                    anyStructuredOrStamped = true;
                }
            }

            return slots;
        }

        private static List<NormalizedSavePage> CollectNormalizedDecodedPages(
            IList<DecodedSavePage> decodedPages,
            out bool anyStructuredOrStamped,
            out bool anyPageDamageOrTrailing)
        {
            anyStructuredOrStamped = false;
            anyPageDamageOrTrailing = false;
            List<NormalizedSavePage> normalized = new List<NormalizedSavePage>(decodedPages != null ? decodedPages.Count : 0);
            if (decodedPages == null)
            {
                return normalized;
            }

            for (int pageIndex = 0; pageIndex < decodedPages.Count; pageIndex++)
            {
                DecodedSavePage decodedPage = decodedPages[pageIndex];
                if (decodedPage == null)
                {
                    continue;
                }

                bool hasPageTrailing = decodedPage.PreservedPageTrailingBytes != null && decodedPage.PreservedPageTrailingBytes.Length > 0;
                bool preserveExplicit = decodedPage.Truncated || hasPageTrailing;
                if (decodedPage.HeaderDamaged || hasPageTrailing)
                {
                    anyPageDamageOrTrailing = true;
                }

                bool pageStamped;
                List<SaveItemSlot> pageSlots = CollectSlotsAndCheckStamped(decodedPage.Slots, preserveExplicit, out pageStamped);
                if (pageStamped)
                {
                    anyStructuredOrStamped = true;
                }
                if (HasExplicitSlotIndices(pageSlots))
                {
                    anyPageDamageOrTrailing = true;
                }

                normalized.Add(new NormalizedSavePage(
                    decodedPage.PageIndex,
                    decodedPage.Width,
                    decodedPage.Height,
                    pageSlots,
                    decodedPage.HeaderDamaged,
                    decodedPage.RawDamagedPageFrame,
                    decodedPage.PreservedPageTrailingBytes));
            }

            return normalized;
        }

        private static bool HasExplicitSlotIndices(List<SaveItemSlot> slots)
        {
            for (int index = 0; index < slots.Count; index++)
            {
                if (slots[index].ExplicitSlotIndex.HasValue && slots[index].ExplicitSlotIndex.Value != (uint)index)
                {
                    return true;
                }
            }
            return false;
        }

        private static List<NormalizedSavePage> NormalizePages(IList<SavePage> pages)
        {
            List<NormalizedSavePage> normalized = new List<NormalizedSavePage>(pages != null ? pages.Count : 0);
            if (pages == null)
            {
                return normalized;
            }

            HashSet<ushort> seenPageIndices = new HashSet<ushort>();
            for (int index = 0; index < pages.Count; index++)
            {
                SavePage page = pages[index];
                if (page == null)
                {
                    continue;
                }

                if (!seenPageIndices.Add(page.PageIndex))
                {
                    throw new ArgumentException("Duplicate PageIndex " + page.PageIndex + " in multi-page save.", "pages");
                }

                normalized.Add(new NormalizedSavePage(
                    page.PageIndex,
                    page.Width,
                    page.Height,
                    CollectValidSlots(page.Slots)));
            }

            return normalized;
        }

        private static bool TryComputeVanillaPageByteLength(IList<SaveItemSlot> slots, out long pageByteLength)
        {
            pageByteLength = 3L; // width(1) + height(1) + slotCount(1)
            if (slots == null)
            {
                return true;
            }

            if (slots.Count > byte.MaxValue)
            {
                return false;
            }

            for (int index = 0; index < slots.Count; index++)
            {
                byte[] state = slots[index].Item.state;
                int stateLength = state != null ? state.Length : 0;
                if (stateLength > byte.MaxValue)
                {
                    return false;
                }

                // Per slot: X(1) + Y(1) + Rot(1) + Id(2) + Amount(1) + Quality(1) + StateLen(1) + State(N).
                pageByteLength += 8L + stateLength;
            }

            return true;
        }

        private static bool FitsVanillaPageLimits(List<SaveItemSlot> slots)
        {
            long pageBytes;
            if (!TryComputeVanillaPageByteLength(slots, out pageBytes))
            {
                return false;
            }

            // EncodeVanillaPrefix writes 1 version byte + 1 page.
            return 1L + pageBytes <= VanillaBlockBufferLimit;
        }

        private static bool AllPagesFitVanillaSequentialStream(List<NormalizedSavePage> pages)
        {
            long totalVanillaBytes = 1L; // EncodeVanillaMultiPagePrefix version byte
            for (int index = 0; index < pages.Count; index++)
            {
                NormalizedSavePage page = pages[index];
                if (page.HeaderDamaged
                    || page.PageIndex != (ushort)index
                    || (page.PreservedPageTrailingBytes != null && page.PreservedPageTrailingBytes.Length > 0)
                    || HasExplicitSlotIndices(page.Slots))
                {
                    return false;
                }

                long pageBytes;
                if (!TryComputeVanillaPageByteLength(page.Slots, out pageBytes))
                {
                    return false;
                }

                totalVanillaBytes += pageBytes;
                if (totalVanillaBytes > VanillaBlockBufferLimit)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool ShouldPreserveRawTrailer(
            bool hasUntrustedTrailerBoundary,
            bool unsafeToOverwriteSource,
            string trailerStatus,
            bool anyStructuredOrStamped,
            byte[] rawTrailerBytes)
        {
            if (rawTrailerBytes == null || rawTrailerBytes.Length == 0)
            {
                return false;
            }

            if (hasUntrustedTrailerBoundary)
            {
                return true;
            }

            if (anyStructuredOrStamped)
            {
                return false;
            }

            return IsOpaqueTrailerStatus(trailerStatus)
                || (unsafeToOverwriteSource && trailerStatus == "partial");
        }

        private static bool IsOpaqueTrailerStatus(string trailerStatus)
        {
            return trailerStatus == "unsupported-version"
                || trailerStatus == "bad-magic"
                || trailerStatus == "truncated-header";
        }

        private static byte[] EncodeVanillaPrefix(byte width, byte height, List<SaveItemSlot> slots)
        {
            lock (BlockSync)
            {
                Block block = new Block();
                block.writeByte(VanillaInventorySaveVersion);
                WriteVanillaPageToBlock(block, width, height, slots);

                int size;
                byte[] buffer = block.getBytes(out size);
                byte[] copy = new byte[size];
                Buffer.BlockCopy(buffer, 0, copy, 0, size);
                return copy;
            }
        }

        private static byte[] EncodeVanillaMultiPagePrefix(List<NormalizedSavePage> pages)
        {
            lock (BlockSync)
            {
                Block block = new Block();
                block.writeByte(VanillaInventorySaveVersion);
                for (int pageIndex = 0; pageIndex < pages.Count; pageIndex++)
                {
                    NormalizedSavePage page = pages[pageIndex];
                    WriteVanillaPageToBlock(block, page.Width, page.Height, page.Slots);
                }

                int size;
                byte[] buffer = block.getBytes(out size);
                byte[] copy = new byte[size];
                Buffer.BlockCopy(buffer, 0, copy, 0, size);
                return copy;
            }
        }

        private static void WriteVanillaPageToBlock(Block block, byte width, byte height, List<SaveItemSlot> slots)
        {
            block.writeByte(width);
            block.writeByte(height);
            block.writeByte((byte)slots.Count);

            for (int index = 0; index < slots.Count; index++)
            {
                SaveItemSlot slot = slots[index];
                byte[] state = slot.Item.state ?? EmptyBytes;
                block.writeByte(slot.X);
                block.writeByte(slot.Y);
                block.writeByte(slot.Rot);
                block.writeUInt16(slot.Item.id);
                block.writeByte(slot.Item.amount);
                block.writeByte(slot.Item.quality);
                block.writeByteArray(state);
            }
        }

        private static byte[] EncodeExtendedContainer(List<NormalizedSavePage> pages)
        {
            using (MemoryStream stream = new MemoryStream())
            {
                stream.Write(ExtendedContainerMagic, 0, ExtendedContainerMagic.Length);
                stream.WriteByte(ExtendedContainerVersion);
                stream.WriteByte(0); // container flags
                stream.WriteByte(VanillaInventorySaveVersion);
                stream.WriteByte(0); // reserved
                WriteUInt32LE(stream, (uint)pages.Count);

                for (int pageIdx = 0; pageIdx < pages.Count; pageIdx++)
                {
                    NormalizedSavePage page = pages[pageIdx];
                    if (page.HeaderDamaged && page.RawDamagedPageFrame != null && page.RawDamagedPageFrame.Length >= 4)
                    {
                        stream.Write(page.RawDamagedPageFrame, 0, page.RawDamagedPageFrame.Length);
                        continue;
                    }

                    byte[] pageBody = EncodeExtendedPageBody(page);
                    WriteUInt32LE(stream, (uint)pageBody.Length);
                    stream.Write(pageBody, 0, pageBody.Length);
                }

                return stream.ToArray();
            }
        }

        private static byte[] EncodeExtendedPageBody(NormalizedSavePage page)
        {
            using (MemoryStream pageStream = new MemoryStream())
            {
                WriteUInt16LE(pageStream, page.PageIndex);
                pageStream.WriteByte(page.Width);
                pageStream.WriteByte(page.Height);
                WriteUInt32LE(pageStream, (uint)page.Slots.Count);

                for (int slotIdx = 0; slotIdx < page.Slots.Count; slotIdx++)
                {
                    SaveItemSlot slot = page.Slots[slotIdx];
                    uint slotIndexValue = slot.ExplicitSlotIndex.HasValue ? slot.ExplicitSlotIndex.Value : (uint)slotIdx;
                    byte[] slotBody = EncodeExtendedSlotBody(slotIndexValue, slot);
                    WriteUInt32LE(pageStream, (uint)slotBody.Length);
                    pageStream.Write(slotBody, 0, slotBody.Length);
                }

                if (page.PreservedPageTrailingBytes != null && page.PreservedPageTrailingBytes.Length > 0)
                {
                    pageStream.Write(page.PreservedPageTrailingBytes, 0, page.PreservedPageTrailingBytes.Length);
                }

                return pageStream.ToArray();
            }
        }

        private static byte[] EncodeExtendedSlotBody(uint slotIndex, SaveItemSlot slot)
        {
            byte[] state = slot.Item.state ?? EmptyBytes;
            using (MemoryStream slotStream = new MemoryStream(20 + state.Length))
            {
                slotStream.WriteByte(0); // slot flags
                WriteUInt32LE(slotStream, slotIndex);
                slotStream.WriteByte(slot.X);
                slotStream.WriteByte(slot.Y);
                slotStream.WriteByte(slot.Rot);
                WriteUInt16LE(slotStream, slot.Item.id);
                slotStream.WriteByte(slot.Item.amount);
                slotStream.WriteByte(slot.Item.quality);
                WriteUInt32LE(slotStream, (uint)state.Length);
                if (state.Length > 0)
                {
                    slotStream.Write(state, 0, state.Length);
                }

                byte[] withoutCrc = slotStream.ToArray();
                uint crc32 = ComputeCrc32(withoutCrc, 0, withoutCrc.Length);
                WriteUInt32LE(slotStream, crc32);
                return slotStream.ToArray();
            }
        }

        private static bool TryBuildTrailerEntryBodies(
            List<NormalizedSavePage> pages,
            bool useV2Layout,
            out byte[][] entryBodies)
        {
            int totalSlots = 0;
            for (int pageIndex = 0; pageIndex < pages.Count; pageIndex++)
            {
                totalSlots += pages[pageIndex].Slots.Count;
            }

            entryBodies = new byte[totalSlots][];
            bool allFitUShortLength = true;
            int flatIndex = 0;

            for (int pageIndex = 0; pageIndex < pages.Count; pageIndex++)
            {
                NormalizedSavePage page = pages[pageIndex];
                for (int slotIndex = 0; slotIndex < page.Slots.Count; slotIndex++)
                {
                    SaveItemSlot slot = page.Slots[slotIndex];
                    Item item = slot.Item;
                    ItemIdentity identity;
                    bool hasSideTableEntry = ItemIdentityTable.TryGet(item, out identity);
                    if (!hasSideTableEntry || identity == null || (!identity.Stamped && !identity.HasPreservedDetails))
                    {
                        entryBodies[flatIndex++] = null;
                        continue;
                    }

                    byte[] body;
                    if (!identity.Stamped && identity.RawEntryBytes != null && identity.RawEntryBytes.Length > 0
                        && !HasStructuredFields(identity))
                    {
                        body = identity.RawEntryBytes;
                    }
                    else
                    {
                        uint slotIndexValue = slot.ExplicitSlotIndex.HasValue ? slot.ExplicitSlotIndex.Value : (uint)slotIndex;
                        body = EncodeIdentityEntryBody(useV2Layout, page.PageIndex, slotIndexValue, slot, identity);
                    }

                    if (body.Length > ushort.MaxValue)
                    {
                        allFitUShortLength = false;
                    }

                    entryBodies[flatIndex++] = body;
                }
            }

            return allFitUShortLength;
        }

        private static byte[] EncodeIdentityTrailerFromBodies(
            byte trailerVersion,
            byte[][] entryBodies,
            byte[] unassignedTrailerBytes)
        {
            using (MemoryStream stream = new MemoryStream())
            {
                stream.Write(TrailerMagic, 0, TrailerMagic.Length);
                stream.WriteByte(trailerVersion);
                stream.WriteByte(0); // reserved flags

                if (trailerVersion == TrailerVersion)
                {
                    WriteUInt16LE(stream, (ushort)entryBodies.Length);
                }
                else
                {
                    WriteUInt32LE(stream, (uint)entryBodies.Length);
                }

                for (int index = 0; index < entryBodies.Length; index++)
                {
                    byte[] body = entryBodies[index];
                    int bodyLength = body == null ? 0 : body.Length;

                    if (trailerVersion == TrailerVersion)
                    {
                        WriteUInt16LE(stream, (ushort)bodyLength);
                    }
                    else
                    {
                        WriteUInt32LE(stream, (uint)bodyLength);
                    }

                    if (bodyLength > 0)
                    {
                        stream.Write(body, 0, bodyLength);
                    }
                }

                if (unassignedTrailerBytes != null && unassignedTrailerBytes.Length > 0)
                {
                    stream.Write(unassignedTrailerBytes, 0, unassignedTrailerBytes.Length);
                }

                return stream.ToArray();
            }
        }

        private static bool HasStructuredFields(ItemIdentity identity)
        {
            if (identity == null)
            {
                return false;
            }

            return !string.IsNullOrEmpty(identity.SourceKey)
                || !string.IsNullOrEmpty(identity.RelativePath)
                || identity.Guid != Guid.Empty
                || !string.IsNullOrEmpty(identity.Name);
        }

        private static byte[] EncodeIdentityEntryBody(
            bool useV2Layout,
            ushort pageIndex,
            uint slotIndex,
            SaveItemSlot slot,
            ItemIdentity identity)
        {
            Item item = slot.Item;
            using (MemoryStream entryStream = new MemoryStream())
            {
                byte flags = EntryFlagHasIdentity | EntryFlagHasSlotBinding;
                if (identity.Stamped || identity.WasHistoricallyConfirmed)
                {
                    flags |= EntryFlagWasConfirmed;
                }

                EAssetType assetType = identity.Key.Type == EAssetType.NONE ? EAssetType.ITEM : identity.Key.Type;
                ushort legacyId = identity.Key.Id != 0 ? identity.Key.Id : item.id;
                byte[] guidBytes = identity.Guid.ToByteArray();

                entryStream.WriteByte(flags);
                if (useV2Layout)
                {
                    WriteUInt16LE(entryStream, pageIndex);
                    WriteUInt32LE(entryStream, slotIndex);
                }
                else
                {
                    WriteUInt16LE(entryStream, (ushort)slotIndex);
                }

                WriteInt32LE(entryStream, (int)assetType);
                WriteUInt16LE(entryStream, legacyId);
                entryStream.Write(guidBytes, 0, guidBytes.Length);
                WriteUtf8String(entryStream, identity.SourceKey);
                WriteUtf8String(entryStream, identity.RelativePath);
                WriteUtf8String(entryStream, identity.Name);

                uint slotBindingCrc = ComputeSlotBindingCrc32(
                    pageIndex,
                    slotIndex,
                    slot.X,
                    slot.Y,
                    slot.Rot,
                    item.id,
                    item.amount,
                    item.quality,
                    item.state);
                WriteUInt32LE(entryStream, slotBindingCrc);

                byte[] bodyWithoutCrc = entryStream.ToArray();
                uint crc32 = ComputeCrc32(bodyWithoutCrc, 0, bodyWithoutCrc.Length);
                WriteUInt32LE(entryStream, crc32);
                return entryStream.ToArray();
            }
        }

        private static int ParseVanillaPrefix(
            byte[] payload,
            SaveDecodeResult result,
            out List<RawSlotData> rawSlots,
            out bool vanillaTruncated)
        {
            rawSlots = new List<RawSlotData>();
            vanillaTruncated = false;
            Block block = new Block(payload);
            result.FormatVersion = block.readByte();

            if (result.FormatVersion < 4)
            {
                result.Width = block.readByte();
                result.Height = block.readByte();
                block.readByte();
                result.Warnings.Add("unsupported vanilla save version " + result.FormatVersion);
                return 0;
            }

            List<string> pageWarnings = new List<string>();
            bool pageTruncated;
            byte width;
            byte height;
            ParseVanillaPageFromBlock(
                payload,
                block,
                result.FormatVersion,
                0,
                rawSlots,
                pageWarnings,
                out width,
                out height,
                out pageTruncated);

            result.Width = width;
            result.Height = height;
            for (int index = 0; index < pageWarnings.Count; index++)
            {
                result.Warnings.Add(pageWarnings[index]);
            }

            vanillaTruncated = pageTruncated;
            return block.step;
        }

        private static int ParseVanillaMultiPagePrefix(
            byte[] payload,
            int expectedPageCount,
            MultiPageSaveDecodeResult result,
            out List<ParsedPageInfo> parsedPages,
            out List<RawSlotData> rawSlots,
            out bool vanillaTruncated)
        {
            parsedPages = new List<ParsedPageInfo>();
            rawSlots = new List<RawSlotData>();
            vanillaTruncated = false;

            Block block = new Block(payload);
            result.FormatVersion = block.readByte();

            if (result.FormatVersion < 4)
            {
                result.Warnings.Add("unsupported vanilla save version " + result.FormatVersion);
                return 0;
            }

            int pageNumber = 0;
            while (expectedPageCount > 0 ? pageNumber < expectedPageCount : block.step < payload.Length)
            {
                if (expectedPageCount <= 0
                    && block.step + TrailerMagic.Length <= payload.Length
                    && MatchesMagic(payload, block.step, TrailerMagic)
                    && ShouldTreatAsIdentityTrailer(payload, block.step, result.FormatVersion, rawSlots.Count))
                {
                    break;
                }

                if (block.step + 3 > payload.Length)
                {
                    vanillaTruncated = true;
                    string truncMsg = "vanilla multi-page payload truncated before page " + pageNumber;
                    result.Warnings.Add(truncMsg);
                    break;
                }

                ParsedPageInfo pageInfo = new ParsedPageInfo();
                pageInfo.PageIndex = (ushort)pageNumber;

                bool pageTruncated;
                byte width;
                byte height;
                int beforeCount = rawSlots.Count;

                ParseVanillaPageFromBlock(
                    payload,
                    block,
                    result.FormatVersion,
                    pageInfo.PageIndex,
                    rawSlots,
                    pageInfo.Warnings,
                    out width,
                    out height,
                    out pageTruncated);

                pageInfo.Width = width;
                pageInfo.Height = height;
                pageInfo.Truncated = pageTruncated;
                pageInfo.SlotCount = rawSlots.Count - beforeCount;

                for (int warnIndex = 0; warnIndex < pageInfo.Warnings.Count; warnIndex++)
                {
                    result.Warnings.Add(pageInfo.Warnings[warnIndex]);
                }

                parsedPages.Add(pageInfo);
                if (pageTruncated)
                {
                    vanillaTruncated = true;
                    break;
                }

                pageNumber++;
            }

            return block.step;
        }

        private static bool ShouldTreatAsIdentityTrailer(
            byte[] payload,
            int offset,
            byte formatVersion,
            int readSlotCount)
        {
            if (LooksLikeStrictValidUbidTrailer(payload, offset, readSlotCount))
            {
                return true;
            }

            if (CanParseCleanVanillaPagesToEofOrTrailer(payload, offset, formatVersion, readSlotCount))
            {
                return false;
            }

            return true;
        }

        private static bool LooksLikeStrictValidUbidTrailer(byte[] payload, int offset, int expectedSlotCount)
        {
            if (payload == null || offset < 0 || offset + 8 > payload.Length || !MatchesMagic(payload, offset, TrailerMagic))
            {
                return false;
            }

            int cursor = offset + TrailerMagic.Length;
            byte version = payload[cursor++];
            byte flags = payload[cursor++];
            if ((version != TrailerVersion && version != TrailerVersionV2) || flags != 0)
            {
                return false;
            }

            if (version == TrailerVersionV2 && offset + 10 > payload.Length)
            {
                return false;
            }

            uint entryCount = version == TrailerVersion
                ? ReadUInt16LE(payload, ref cursor)
                : ReadUInt32LE(payload, ref cursor);

            if (expectedSlotCount < 0 || entryCount != (uint)expectedSlotCount)
            {
                return false;
            }

            int lengthFieldSize = version == TrailerVersion ? 2 : 4;
            for (uint index = 0; index < entryCount; index++)
            {
                if (cursor + lengthFieldSize > payload.Length)
                {
                    return false;
                }

                uint entryLength = version == TrailerVersion
                    ? ReadUInt16LE(payload, ref cursor)
                    : ReadUInt32LE(payload, ref cursor);

                if (entryLength > int.MaxValue || (long)cursor + entryLength > payload.Length)
                {
                    return false;
                }

                if (entryLength > 0)
                {
                    int entryEnd = cursor + (int)entryLength;
                    byte[] rawBody = CopySlice(payload, cursor, (int)entryLength);
                    SerializedIdentityEntry parsed = ParseEntryBody(version, payload, cursor, entryEnd, rawBody);
                    if (parsed == null || parsed.IsCorrupted)
                    {
                        return false;
                    }
                    cursor = entryEnd;
                }
            }

            return cursor == payload.Length
                || (cursor + TrailerMagic.Length <= payload.Length && MatchesMagic(payload, cursor, TrailerMagic));
        }

        private static bool CanParseCleanVanillaPagesToEofOrTrailer(
            byte[] payload,
            int offset,
            byte formatVersion,
            int priorSlotCount)
        {
            if (payload == null || offset < 0 || offset >= payload.Length || formatVersion < 4)
            {
                return false;
            }

            bool hasRot = formatVersion > 4;
            int minFixedSlotBytes = hasRot ? 7 : 6;
            int cursor = offset;
            int totalSlots = priorSlotCount;
            int pagesParsed = 0;

            while (cursor < payload.Length)
            {
                if (pagesParsed > 0
                    && cursor + TrailerMagic.Length <= payload.Length
                    && MatchesMagic(payload, cursor, TrailerMagic)
                    && LooksLikeStrictValidUbidTrailer(payload, cursor, totalSlots))
                {
                    return true;
                }

                if (cursor + 3 > payload.Length)
                {
                    return false;
                }

                cursor += 2; // width, height
                byte count = payload[cursor++];

                for (int i = 0; i < count; i++)
                {
                    if (cursor + minFixedSlotBytes + 1 > payload.Length)
                    {
                        return false;
                    }

                    cursor += minFixedSlotBytes;
                    byte stateLen = payload[cursor++];
                    if (cursor + stateLen > payload.Length)
                    {
                        return false;
                    }
                    cursor += stateLen;
                    totalSlots++;
                }

                pagesParsed++;
            }

            return pagesParsed > 0 && cursor == payload.Length;
        }

        private static void ParseVanillaPageFromBlock(
            byte[] payload,
            Block block,
            byte formatVersion,
            ushort pageIndex,
            List<RawSlotData> rawSlots,
            List<string> warnings,
            out byte width,
            out byte height,
            out bool truncated)
        {
            truncated = false;
            width = block.readByte();
            height = block.readByte();
            byte count = block.readByte();

            bool hasRot = formatVersion > 4;
            int minFixedSlotBytes = hasRot ? 7 : 6;

            for (int index = 0; index < count; index++)
            {
                int slotStartStep = block.step;
                if (block.step + minFixedSlotBytes + 1 > payload.Length)
                {
                    truncated = true;
                    warnings.Add("vanilla payload truncated before slot " + index + " on page " + pageIndex);
                    break;
                }

                RawSlotData slot = new RawSlotData();
                slot.PageIndex = pageIndex;
                slot.SlotIndex = (uint)index;
                slot.X = block.readByte();
                slot.Y = block.readByte();
                slot.Rot = hasRot ? block.readByte() : (byte)0;
                slot.Id = block.readUInt16();
                slot.Amount = block.readByte();
                slot.Quality = block.readByte();

                byte stateLen = payload[block.step];
                if (block.step + 1 + stateLen > payload.Length)
                {
                    truncated = true;
                    block.step = slotStartStep;
                    warnings.Add("vanilla item state truncated at slot " + index + " on page " + pageIndex);
                    break;
                }

                slot.State = block.readByteArray() ?? EmptyBytes;
                rawSlots.Add(slot);
            }
        }

        private static int ParseExtendedContainer(
            byte[] payload,
            List<string> warnings,
            out byte logicalVersion,
            out List<ParsedPageInfo> parsedPages,
            out List<RawSlotData> rawSlots,
            out List<byte[]> unassignedChunks,
            out HashSet<ushort> duplicatePageIndices,
            out bool containerTruncated,
            out bool containerHadSlotErrors)
        {
            logicalVersion = VanillaInventorySaveVersion;
            parsedPages = new List<ParsedPageInfo>();
            rawSlots = new List<RawSlotData>();
            unassignedChunks = new List<byte[]>();
            duplicatePageIndices = new HashSet<ushort>();
            containerTruncated = false;
            containerHadSlotErrors = false;

            if (payload.Length < 12)
            {
                containerTruncated = true;
                warnings.Add("UBXS extended container shorter than 12-byte header");
                return 0;
            }

            int cursor = ExtendedContainerMagic.Length;
            byte containerVersion = payload[cursor++];
            byte containerFlags = payload[cursor++];
            logicalVersion = payload[cursor++];
            byte reserved = payload[cursor++];
            uint pageCount = ReadUInt32LE(payload, ref cursor);

            if (containerVersion != ExtendedContainerVersion || containerFlags != 0 || reserved != 0)
            {
                containerTruncated = true;
                warnings.Add("unsupported UBXS container header version=" + containerVersion + " flags=" + containerFlags + " reserved=" + reserved);
                return 0;
            }

            HashSet<ushort> seenPageIndices = new HashSet<ushort>();
            for (uint pageLoop = 0; pageLoop < pageCount; pageLoop++)
            {
                if (cursor >= payload.Length)
                {
                    containerTruncated = true;
                    warnings.Add("UBXS container ended early before page #" + pageLoop + " of " + pageCount);
                    break;
                }

                if (cursor + 4 > payload.Length)
                {
                    containerTruncated = true;
                    unassignedChunks.Add(CopySlice(payload, cursor, payload.Length - cursor));
                    warnings.Add("UBXS container truncated at page #" + pageLoop + " length");
                    cursor = payload.Length;
                    break;
                }

                int pageFrameStart = cursor;
                uint pageBodyLength = ReadUInt32LE(payload, ref cursor);
                long rawPageEnd = (long)cursor + pageBodyLength;
                bool pageOverrunsPayload = rawPageEnd > payload.Length;
                int pageEnd = pageOverrunsPayload ? payload.Length : (int)rawPageEnd;

                ParsedPageInfo pageInfo = new ParsedPageInfo();
                if (cursor + 8 > pageEnd)
                {
                    pageInfo.Truncated = true;
                    pageInfo.HeaderDamaged = true;
                    pageInfo.RawDamagedPageFrame = CopySlice(payload, pageFrameStart, pageEnd - pageFrameStart);
                    containerHadSlotErrors = true;
                    if (pageEnd > cursor)
                    {
                        unassignedChunks.Add(CopySlice(payload, cursor, pageEnd - cursor));
                    }
                    string headerWarn = "UBXS page #" + pageLoop + " header truncated inside page boundary";
                    pageInfo.Warnings.Add(headerWarn);
                    warnings.Add(headerWarn);
                    parsedPages.Add(pageInfo);
                    cursor = pageEnd;
                    if (pageOverrunsPayload)
                    {
                        containerTruncated = true;
                        break;
                    }
                    continue;
                }

                pageInfo.PageIndex = ReadUInt16LE(payload, ref cursor);
                pageInfo.Width = payload[cursor++];
                pageInfo.Height = payload[cursor++];
                uint slotCount = ReadUInt32LE(payload, ref cursor);

                if (!seenPageIndices.Add(pageInfo.PageIndex))
                {
                    duplicatePageIndices.Add(pageInfo.PageIndex);
                    containerHadSlotErrors = true;
                    string dupWarn = "UBXS duplicate PageIndex " + pageInfo.PageIndex + " encountered";
                    pageInfo.Warnings.Add(dupWarn);
                    warnings.Add(dupWarn);
                }

                List<byte[]> pageTrailingChunks = new List<byte[]>();
                int beforeSlotCount = rawSlots.Count;
                for (uint slotLoop = 0; slotLoop < slotCount; slotLoop++)
                {
                    if (cursor >= pageEnd)
                    {
                        pageInfo.Truncated = true;
                        containerHadSlotErrors = true;
                        string earlyMsg = "UBXS page " + pageInfo.PageIndex + " ended early at slot #" + slotLoop + " of " + slotCount;
                        pageInfo.Warnings.Add(earlyMsg);
                        warnings.Add(earlyMsg);
                        break;
                    }

                    if (cursor + 4 > pageEnd)
                    {
                        pageInfo.Truncated = true;
                        containerHadSlotErrors = true;
                        byte[] partialLenSlice = CopySlice(payload, cursor, pageEnd - cursor);
                        unassignedChunks.Add(partialLenSlice);
                        pageTrailingChunks.Add(partialLenSlice);
                        string lenMsg = "UBXS page " + pageInfo.PageIndex + " truncated at slot #" + slotLoop + " length";
                        pageInfo.Warnings.Add(lenMsg);
                        warnings.Add(lenMsg);
                        cursor = pageEnd;
                        break;
                    }

                    int frameStart = cursor;
                    uint recordLength = ReadUInt32LE(payload, ref cursor);
                    long rawRecEnd = (long)cursor + recordLength;
                    if (rawRecEnd > pageEnd)
                    {
                        pageInfo.Truncated = true;
                        containerHadSlotErrors = true;
                        byte[] partialSlotSlice = CopySlice(payload, frameStart, pageEnd - frameStart);
                        unassignedChunks.Add(partialSlotSlice);
                        pageTrailingChunks.Add(partialSlotSlice);
                        string bodyTruncMsg = "UBXS slot #" + slotLoop + " on page " + pageInfo.PageIndex + " truncated past page boundary";
                        pageInfo.Warnings.Add(bodyTruncMsg);
                        warnings.Add(bodyTruncMsg);
                        cursor = pageEnd;
                        break;
                    }

                    int recEnd = (int)rawRecEnd;
                    RawSlotData parsedSlot;
                    string slotError;
                    if (TryParseExtendedSlotBody(payload, cursor, recEnd, pageInfo.PageIndex, out parsedSlot, out slotError))
                    {
                        rawSlots.Add(parsedSlot);
                    }
                    else
                    {
                        containerHadSlotErrors = true;
                        byte[] badSlotFrame = CopySlice(payload, frameStart, recEnd - frameStart);
                        unassignedChunks.Add(badSlotFrame);
                        pageTrailingChunks.Add(badSlotFrame);
                        string corruptMsg = "UBXS slot #" + slotLoop + " on page " + pageInfo.PageIndex + " malformed: " + slotError;
                        pageInfo.Warnings.Add(corruptMsg);
                        warnings.Add(corruptMsg);
                    }

                    cursor = recEnd;
                }

                if (cursor < pageEnd)
                {
                    containerHadSlotErrors = true;
                    byte[] trailingPageSlice = CopySlice(payload, cursor, pageEnd - cursor);
                    unassignedChunks.Add(trailingPageSlice);
                    pageTrailingChunks.Add(trailingPageSlice);
                    string extraMsg = "UBXS page " + pageInfo.PageIndex + " had " + (pageEnd - cursor) + " trailing unparsed bytes";
                    pageInfo.Warnings.Add(extraMsg);
                    warnings.Add(extraMsg);
                    cursor = pageEnd;
                }

                pageInfo.PreservedPageTrailingBytes = CombineChunks(pageTrailingChunks);
                pageInfo.SlotCount = rawSlots.Count - beforeSlotCount;
                parsedPages.Add(pageInfo);

                if (pageOverrunsPayload)
                {
                    containerTruncated = true;
                    break;
                }
            }

            return cursor;
        }

        private static bool TryParseExtendedSlotBody(
            byte[] payload,
            int start,
            int end,
            ushort pageIndex,
            out RawSlotData slot,
            out string error)
        {
            slot = null;
            error = string.Empty;

            // Minimum: Flags(1) + SlotIndex(4) + X(1) + Y(1) + Rot(1) + LegacyId(2) + Amount(1) + Quality(1) + StateLen(4) + Crc32(4) = 20 bytes.
            if (start + 20 > end)
            {
                error = "slot record shorter than minimum 20 bytes";
                return false;
            }

            int cursor = start;
            byte slotFlags = payload[cursor++];
            if (slotFlags != 0)
            {
                error = "unsupported slot flags 0x" + slotFlags.ToString("X2");
                return false;
            }

            uint slotIndex = ReadUInt32LE(payload, ref cursor);
            byte x = payload[cursor++];
            byte y = payload[cursor++];
            byte rot = payload[cursor++];
            ushort legacyId = ReadUInt16LE(payload, ref cursor);
            byte amount = payload[cursor++];
            byte quality = payload[cursor++];
            uint stateLength = ReadUInt32LE(payload, ref cursor);

            long expectedEnd = (long)cursor + stateLength + 4;
            if (stateLength > int.MaxValue || expectedEnd != end)
            {
                error = "slot state length (" + stateLength + ") mismatches record boundary";
                return false;
            }

            uint expectedCrc = ComputeCrc32(payload, start, (end - 4) - start);
            int crcCursor = end - 4;
            uint actualCrc = ReadUInt32LE(payload, ref crcCursor);
            if (expectedCrc != actualCrc)
            {
                error = "slot CRC32 mismatch (expected 0x" + expectedCrc.ToString("X8") + ", got 0x" + actualCrc.ToString("X8") + ")";
                return false;
            }

            byte[] state = CopySlice(payload, cursor, (int)stateLength);
            slot = new RawSlotData();
            slot.PageIndex = pageIndex;
            slot.SlotIndex = slotIndex;
            slot.X = x;
            slot.Y = y;
            slot.Rot = rot;
            slot.Id = legacyId;
            slot.Amount = amount;
            slot.Quality = quality;
            slot.State = state;
            return true;
        }

        private static SerializedIdentityEntry[] SetPrefixTruncatedTrailer(
            byte[] payload,
            int trailerOffset,
            bool isExtendedContainer,
            List<byte[]> containerUnassignedChunks,
            List<string> warnings,
            TrailerParseMeta meta)
        {
            meta.HasIdentityTrailer = false;
            meta.UnsafeToOverwriteSource = true;
            meta.TrailerStatus = isExtendedContainer ? "container-truncated" : "vanilla-truncated";

            List<byte[]> combinedUnassigned = new List<byte[]>();
            if (containerUnassignedChunks != null && containerUnassignedChunks.Count > 0)
            {
                combinedUnassigned.AddRange(containerUnassignedChunks);
            }

            if (trailerOffset >= 0 && trailerOffset < payload.Length)
            {
                byte[] trailing = CopySlice(payload, trailerOffset, payload.Length - trailerOffset);
                meta.RawTrailerBytes = trailing;
                combinedUnassigned.Add(trailing);
            }
            else if (trailerOffset < 0 && warnings.Count > 0)
            {
                meta.RawTrailerBytes = EmptyBytes;
            }

            meta.UnassignedTrailerBytes = CombineChunks(combinedUnassigned);
            return null;
        }

        private static SerializedIdentityEntry[] ParseIdentityTrailer(
            byte[] payload,
            int offset,
            List<RawSlotData> rawSlots,
            HashSet<ushort> duplicatePageIndices,
            bool containerHadSlotErrors,
            List<byte[]> containerUnassignedChunks,
            List<string> warnings,
            TrailerParseMeta meta)
        {
            int slotCount = rawSlots.Count;
            if (offset >= payload.Length)
            {
                meta.HasIdentityTrailer = false;
                meta.TrailerStatus = "none";
                meta.UnassignedTrailerBytes = CombineChunks(containerUnassignedChunks);
                return null;
            }

            meta.RawTrailerBytes = CopySlice(payload, offset, payload.Length - offset);

            if (payload.Length - offset < 8)
            {
                meta.HasIdentityTrailer = false;
                meta.UnsafeToOverwriteSource = true;
                meta.HasUntrustedTrailerBoundary = true;
                meta.TrailerStatus = "truncated-header";
                meta.UnassignedTrailerBytes = CombineWithPrefix(containerUnassignedChunks, meta.RawTrailerBytes);
                warnings.Add("trailing bytes are shorter than the 8-byte UBID header; keeping raw items unstamped");
                return null;
            }

            if (!MatchesMagic(payload, offset, TrailerMagic))
            {
                meta.HasIdentityTrailer = false;
                meta.UnsafeToOverwriteSource = true;
                meta.HasUntrustedTrailerBoundary = true;
                meta.TrailerStatus = "bad-magic";
                meta.UnassignedTrailerBytes = CombineWithPrefix(containerUnassignedChunks, meta.RawTrailerBytes);
                warnings.Add("trailing bytes do not start with UBID magic; keeping raw items unstamped");
                return null;
            }

            meta.HasIdentityTrailer = true;
            int cursor = offset + TrailerMagic.Length;
            byte version = payload[cursor++];
            byte flags = payload[cursor++];

            if ((version != TrailerVersion && version != TrailerVersionV2) || flags != 0)
            {
                meta.UnsafeToOverwriteSource = true;
                meta.TrailerStatus = "unsupported-version";
                meta.UnassignedTrailerBytes = CombineWithPrefix(containerUnassignedChunks, meta.RawTrailerBytes);
                warnings.Add("unsupported UBID trailer version=" + version + " flags=" + flags + "; keeping raw items unstamped");
                return null;
            }

            if (version == TrailerVersionV2 && payload.Length - offset < 10)
            {
                meta.HasIdentityTrailer = false;
                meta.UnsafeToOverwriteSource = true;
                meta.HasUntrustedTrailerBoundary = true;
                meta.TrailerStatus = "truncated-header";
                meta.UnassignedTrailerBytes = CombineWithPrefix(containerUnassignedChunks, meta.RawTrailerBytes);
                warnings.Add("trailing bytes are shorter than the 10-byte UBID v2 header; keeping raw items unstamped");
                return null;
            }

            uint entryCount = version == TrailerVersion
                ? ReadUInt16LE(payload, ref cursor)
                : ReadUInt32LE(payload, ref cursor);

            bool hasDuplicateKeys;
            Dictionary<SlotKey, int> slotLookup = BuildSlotLookup(rawSlots, duplicatePageIndices, warnings, out hasDuplicateKeys);
            bool countMismatch = entryCount != (uint)slotCount || containerHadSlotErrors || hasDuplicateKeys;
            if (entryCount != (uint)slotCount)
            {
                warnings.Add("UBID trailer entry count (" + entryCount + ") differs from item slot count (" + slotCount + ")");
            }

            SerializedIdentityEntry[] entries = new SerializedIdentityEntry[slotCount];
            List<byte[]> unassignedChunks = new List<byte[]>();
            if (containerUnassignedChunks != null && containerUnassignedChunks.Count > 0)
            {
                unassignedChunks.AddRange(containerUnassignedChunks);
            }

            bool streamAligned = !countMismatch && !containerHadSlotErrors && !hasDuplicateKeys;
            int lastAssignedSlot = -1;
            bool truncated = false;
            bool hadEntryErrors = false;
            bool untrustedTrailerBoundary = false;
            int lengthFieldSize = version == TrailerVersion ? 2 : 4;

            for (uint loopIndex = 0; loopIndex < entryCount; loopIndex++)
            {
                if (cursor >= payload.Length)
                {
                    truncated = true;
                    untrustedTrailerBoundary = true;
                    warnings.Add("UBID trailer ended early at entry #" + loopIndex + " of " + entryCount);
                    break;
                }

                if (cursor + lengthFieldSize > payload.Length)
                {
                    truncated = true;
                    untrustedTrailerBoundary = true;
                    unassignedChunks.Add(CopySlice(payload, cursor, payload.Length - cursor));
                    warnings.Add("UBID trailer truncated at entry length #" + loopIndex);
                    cursor = payload.Length;
                    break;
                }

                int frameStart = cursor;
                uint entryLength = version == TrailerVersion
                    ? ReadUInt16LE(payload, ref cursor)
                    : ReadUInt32LE(payload, ref cursor);

                if (entryLength == 0)
                {
                    if (streamAligned && loopIndex < (uint)slotCount && entries[(int)loopIndex] == null)
                    {
                        entries[(int)loopIndex] = SerializedIdentityEntry.Empty();
                        lastAssignedSlot = (int)loopIndex;
                    }
                    else
                    {
                        // Zero-length markers carry no identity payload and are always regenerated from slots;
                        // do not append them into unassignedChunks (prevents +2/+4 byte per-round-trip growth).
                        hadEntryErrors = true;
                        warnings.Add("ignored unaligned zero-length entry #" + loopIndex + " without re-appending empty marker");
                    }
                    continue;
                }

                long rawEntryEnd = (long)cursor + entryLength;
                if (entryLength > int.MaxValue || rawEntryEnd > payload.Length)
                {
                    truncated = true;
                    untrustedTrailerBoundary = true;
                    byte[] partialBody = CopySlice(payload, cursor, payload.Length - cursor);
                    string truncError = "identity entry #" + loopIndex + " truncated past end of payload";
                    if (streamAligned && loopIndex < (uint)slotCount && entries[(int)loopIndex] == null)
                    {
                        entries[(int)loopIndex] = SerializedIdentityEntry.Corrupted(truncError, partialBody);
                        lastAssignedSlot = (int)loopIndex;
                    }
                    else
                    {
                        unassignedChunks.Add(CopySlice(payload, frameStart, payload.Length - frameStart));
                    }

                    warnings.Add(truncError);
                    cursor = payload.Length;
                    break;
                }

                int entryStart = cursor;
                int entryEnd = (int)rawEntryEnd;
                byte[] rawEntryBody = CopySlice(payload, entryStart, (int)entryLength);
                SerializedIdentityEntry parsed = ParseEntryBody(version, payload, entryStart, entryEnd, rawEntryBody);
                cursor = entryEnd;

                if (parsed.IsCorrupted)
                {
                    hadEntryErrors = true;
                    warnings.Add("identity entry #" + loopIndex + " malformed: " + parsed.Error);
                    if (streamAligned && loopIndex < (uint)slotCount && entries[(int)loopIndex] == null)
                    {
                        entries[(int)loopIndex] = parsed;
                        lastAssignedSlot = (int)loopIndex;
                    }
                    else
                    {
                        unassignedChunks.Add(CopySlice(payload, frameStart, entryEnd - frameStart));
                    }
                    streamAligned = false;
                    continue;
                }

                int targetSlot;
                bool foundTarget = slotLookup.TryGetValue(new SlotKey(parsed.PageIndex, parsed.SlotIndex), out targetSlot);
                bool validTarget = foundTarget
                    && targetSlot >= 0
                    && targetSlot < slotCount
                    && targetSlot > lastAssignedSlot
                    && entries[targetSlot] == null;

                bool slotBindingMatches = false;
                if (validTarget)
                {
                    RawSlotData targetRaw = rawSlots[targetSlot];
                    if (parsed.HasSlotBinding)
                    {
                        uint actualBindingCrc = ComputeSlotBindingCrc32(
                            targetRaw.PageIndex,
                            targetRaw.SlotIndex,
                            targetRaw.X,
                            targetRaw.Y,
                            targetRaw.Rot,
                            targetRaw.Id,
                            targetRaw.Amount,
                            targetRaw.Quality,
                            targetRaw.State);
                        slotBindingMatches = parsed.SlotBindingCrc32 == actualBindingCrc;
                    }
                    else
                    {
                        slotBindingMatches = !parsed.HasIdentity
                            || targetRaw.Id == 0
                            || parsed.LegacyId == targetRaw.Id;
                    }
                }

                if (!validTarget || !slotBindingMatches)
                {
                    hadEntryErrors = true;
                    streamAligned = false;
                    unassignedChunks.Add(CopySlice(payload, frameStart, entryEnd - frameStart));
                    warnings.Add("identity entry #" + loopIndex + " rejected for page " + parsed.PageIndex + " slot " + parsed.SlotIndex + " (slot/order/binding mismatch)");
                    continue;
                }

                if ((uint)targetSlot != loopIndex)
                {
                    streamAligned = false;
                    warnings.Add("identity entry #" + loopIndex + " bound to page " + parsed.PageIndex + " slot " + parsed.SlotIndex + " via explicit key after boundary shift");
                }

                entries[targetSlot] = parsed;
                lastAssignedSlot = targetSlot;
            }

            if (cursor < payload.Length)
            {
                hadEntryErrors = true;
                unassignedChunks.Add(CopySlice(payload, cursor, payload.Length - cursor));
                warnings.Add("preserved " + (payload.Length - cursor) + " trailing unparsed bytes after UBID entries");
            }

            meta.UnassignedTrailerBytes = CombineChunks(unassignedChunks);
            meta.HasUntrustedTrailerBoundary = untrustedTrailerBoundary;
            meta.UnsafeToOverwriteSource = truncated || hadEntryErrors || countMismatch || untrustedTrailerBoundary;

            if (truncated)
            {
                meta.TrailerStatus = "truncated";
            }
            else if (hadEntryErrors)
            {
                meta.TrailerStatus = "partial";
            }
            else if (countMismatch)
            {
                meta.TrailerStatus = "count-mismatch";
            }
            else
            {
                meta.TrailerStatus = "ok";
            }

            return entries;
        }

        private static Dictionary<SlotKey, int> BuildSlotLookup(
            List<RawSlotData> rawSlots,
            HashSet<ushort> duplicatePageIndices,
            List<string> warnings,
            out bool hasDuplicateKeys)
        {
            hasDuplicateKeys = duplicatePageIndices != null && duplicatePageIndices.Count > 0;
            Dictionary<SlotKey, int> lookup = new Dictionary<SlotKey, int>(rawSlots.Count);
            HashSet<SlotKey> poisonedKeys = new HashSet<SlotKey>();

            for (int flatIndex = 0; flatIndex < rawSlots.Count; flatIndex++)
            {
                RawSlotData raw = rawSlots[flatIndex];
                SlotKey key = new SlotKey(raw.PageIndex, raw.SlotIndex);

                if (duplicatePageIndices != null && duplicatePageIndices.Contains(raw.PageIndex))
                {
                    poisonedKeys.Add(key);
                    hasDuplicateKeys = true;
                    continue;
                }

                if (poisonedKeys.Contains(key))
                {
                    continue;
                }

                if (!lookup.ContainsKey(key))
                {
                    lookup[key] = flatIndex;
                }
                else
                {
                    lookup.Remove(key);
                    poisonedKeys.Add(key);
                    hasDuplicateKeys = true;
                    warnings.Add("duplicate slot key page=" + raw.PageIndex + " slot=" + raw.SlotIndex + " poisoned and excluded from trailer binding");
                }
            }

            return lookup;
        }

        private static SerializedIdentityEntry ParseEntryBody(
            byte trailerVersion,
            byte[] payload,
            int start,
            int end,
            byte[] rawEntryBody)
        {
            bool isV2 = trailerVersion == TrailerVersionV2;
            int minHeaderAndCrc = isV2 ? 11 : 7; // Flags(1) + [PageIndex(2)+SlotIndex(4) | SlotIndex(2)] + Crc32(4)

            int cursor = start;
            if (cursor + minHeaderAndCrc > end)
            {
                return SerializedIdentityEntry.Corrupted("identity entry shorter than minimum " + minHeaderAndCrc + " bytes", rawEntryBody);
            }

            byte entryFlags = payload[cursor++];
            if ((entryFlags & ~KnownEntryFlagsMask) != 0)
            {
                return SerializedIdentityEntry.Corrupted("unsupported entry flags 0x" + entryFlags.ToString("X2"), rawEntryBody);
            }

            ushort pageIndex = 0;
            uint slotIndex;
            if (isV2)
            {
                pageIndex = ReadUInt16LE(payload, ref cursor);
                slotIndex = ReadUInt32LE(payload, ref cursor);
            }
            else
            {
                slotIndex = ReadUInt16LE(payload, ref cursor);
            }

            bool hasIdentity = (entryFlags & EntryFlagHasIdentity) != 0;
            bool hasSlotBinding = (entryFlags & EntryFlagHasSlotBinding) != 0;
            int trailingMetadataBytes = hasSlotBinding ? 8 : 4; // SlotBindingCrc32(4) + EntryCrc32(4)

            EAssetType assetType = EAssetType.NONE;
            ushort legacyId = 0;
            Guid guid = Guid.Empty;
            string sourceKey = string.Empty;
            string relativePath = string.Empty;
            string name = string.Empty;
            uint slotBindingCrc32 = 0;

            if (hasIdentity)
            {
                // Minimum fixed payload after slot key: AssetType(4) + LegacyId(2) + Guid(16) + 3 string lens(6) + trailing(4 or 8)
                if (cursor + 28 + trailingMetadataBytes > end)
                {
                    return SerializedIdentityEntry.Corrupted("identity entry body shorter than minimum identity payload", rawEntryBody);
                }

                int rawType = ReadInt32LE(payload, ref cursor);
                if (!Enum.IsDefined(typeof(EAssetType), rawType) || rawType == (int)EAssetType.NONE)
                {
                    return SerializedIdentityEntry.Corrupted("invalid asset type " + rawType, rawEntryBody);
                }
                assetType = (EAssetType)rawType;

                legacyId = ReadUInt16LE(payload, ref cursor);

                byte[] guidBytes = new byte[16];
                Buffer.BlockCopy(payload, cursor, guidBytes, 0, 16);
                cursor += 16;
                guid = new Guid(guidBytes);

                string stringError = string.Empty;
                int stringsLimit = end - trailingMetadataBytes;
                if (stringsLimit < cursor
                    || !TryReadUtf8String(payload, stringsLimit, ref cursor, out sourceKey, out stringError)
                    || !TryReadUtf8String(payload, stringsLimit, ref cursor, out relativePath, out stringError)
                    || !TryReadUtf8String(payload, stringsLimit, ref cursor, out name, out stringError))
                {
                    return SerializedIdentityEntry.Corrupted(
                        stringError.Length > 0 ? stringError : "truncated string section before CRC32",
                        rawEntryBody);
                }
            }

            if (hasSlotBinding)
            {
                if (cursor + 8 > end)
                {
                    return SerializedIdentityEntry.Corrupted("truncated slot binding checksum before CRC32", rawEntryBody);
                }
                slotBindingCrc32 = ReadUInt32LE(payload, ref cursor);
            }

            if (cursor + 4 != end)
            {
                return SerializedIdentityEntry.Corrupted(
                    "entry length mismatch before CRC32: " + ((end - 4) - cursor) + " byte delta",
                    rawEntryBody);
            }

            uint expectedCrc = ComputeCrc32(payload, start, cursor - start);
            uint actualCrc = ReadUInt32LE(payload, ref cursor);
            if (expectedCrc != actualCrc)
            {
                return SerializedIdentityEntry.Corrupted(
                    "entry CRC32 mismatch (expected 0x" + expectedCrc.ToString("X8") + ", got 0x" + actualCrc.ToString("X8") + ")",
                    rawEntryBody);
            }

            SerializedIdentityEntry entry = new SerializedIdentityEntry();
            entry.HasIdentity = hasIdentity;
            entry.WasConfirmed = (entryFlags & EntryFlagWasConfirmed) != 0;
            entry.HasSlotBinding = hasSlotBinding;
            entry.SlotBindingCrc32 = slotBindingCrc32;
            entry.PageIndex = pageIndex;
            entry.SlotIndex = slotIndex;
            entry.AssetType = assetType;
            entry.LegacyId = legacyId;
            entry.Guid = guid;
            entry.SourceKey = sourceKey;
            entry.RelativePath = relativePath;
            entry.Name = name;
            entry.RawEntryBytes = rawEntryBody;
            return entry;
        }

        private static DecodedSaveSlot DecodeOneSlot(
            RawSlotData raw,
            SerializedIdentityEntry entry,
            IdentityIndex index,
            IDependencyProvider dependencies,
            SlotResolutionFunc resolver,
            List<string> warnings)
        {
            bool restored = false;
            string note;
            ItemIdentity resolved;
            try
            {
                resolved = ResolveSlotIdentity(raw.Id, entry, index, dependencies, resolver, out restored, out note);
            }
            catch (Exception exception)
            {
                restored = false;
                note = "page " + raw.PageIndex + " slot " + raw.SlotIndex + " resolution threw " + exception.GetType().Name + ": " + exception.Message;
                warnings.Add(note);
                resolved = BuildFaultFallbackIdentity(raw.Id, entry, note);
            }

            ushort effectiveId = (restored && resolved != null && resolved.Key.Id != 0)
                ? resolved.Key.Id
                : raw.Id;
            Item item = new Item(effectiveId, raw.Amount, raw.Quality, raw.State);
            ItemIdentity stored = ItemIdentityTable.Stamp(item, resolved);

            DecodedSaveSlot decoded = new DecodedSaveSlot();
            decoded.PageIndex = raw.PageIndex;
            decoded.SlotIndex = raw.SlotIndex;
            decoded.X = raw.X;
            decoded.Y = raw.Y;
            decoded.Rot = raw.Rot;
            decoded.Item = item;
            decoded.Identity = stored;
            decoded.HasIdentityBlock = entry != null && entry.HasIdentity;
            decoded.HistoricallyConfirmed = entry != null && entry.WasConfirmed;
            decoded.IdentityRestored = stored != null && stored.Stamped && restored;
            decoded.DecodeNote = note;
            return decoded;
        }

        private static ItemIdentity BuildFaultFallbackIdentity(ushort rawId, SerializedIdentityEntry entry, string note)
        {
            if (entry != null && entry.HasIdentity)
            {
                ushort preservedId = entry.LegacyId != 0 ? entry.LegacyId : rawId;
                return ItemIdentity.PreservedUnresolved(
                    entry.AssetType,
                    preservedId,
                    entry.SourceKey,
                    entry.RelativePath,
                    entry.Guid,
                    entry.Name,
                    entry.WasConfirmed,
                    "resolution-error",
                    note,
                    entry.RawEntryBytes);
            }

            if (entry != null && entry.RawEntryBytes != null && entry.RawEntryBytes.Length > 0)
            {
                return ItemIdentity.CorruptedPreserved(EAssetType.ITEM, rawId, entry.RawEntryBytes, "resolution-error", note);
            }

            return ItemIdentity.Unstamped(EAssetType.ITEM, rawId, "resolution-error", note);
        }

        private static ItemIdentity ResolveSlotIdentity(
            ushort rawId,
            SerializedIdentityEntry entry,
            IdentityIndex index,
            IDependencyProvider dependencies,
            SlotResolutionFunc resolver,
            out bool restored,
            out string note)
        {
            restored = false;

            if (entry != null && entry.IsCorrupted)
            {
                note = "corrupted identity block kept item unstamped: " + entry.Error;
                return ItemIdentity.CorruptedPreserved(
                    EAssetType.ITEM,
                    rawId,
                    entry.RawEntryBytes,
                    "corrupted-identity-block",
                    entry.Error);
            }

            if (entry == null || !entry.HasIdentity)
            {
                ResolutionResult legacyResolution = resolver(index, EAssetType.ITEM, rawId, null);
                string legacyReason = "no identity block in save payload; "
                    + (legacyResolution != null ? legacyResolution.Reason : "no resolution result");
                note = legacyReason;
                return ItemIdentity.Unstamped(EAssetType.ITEM, rawId, "legacy-no-identity", legacyReason);
            }

            ushort lookupId = entry.LegacyId != 0 ? entry.LegacyId : rawId;
            ResolveContext context = new ResolveContext();
            context.CallerSourceKey = entry.SourceKey;
            context.CallerIsMap = false;
            context.Dependencies = dependencies ?? NullDependencyProvider.Instance;

            ResolutionResult resolution = resolver(index, entry.AssetType, lookupId, context);

            IdentityRecord matched;
            string matchMethod;
            string matchReason;
            if (TryMatchCandidate(index, entry, resolution, out matched, out matchMethod, out matchReason))
            {
                restored = true;
                note = matchReason;
                bool inConflictGroup = index != null && index.IsCrossSourceConflict(new AssetIdKey(matched.Type, matched.Id));
                return ItemIdentity.FromRecord(matched, inConflictGroup, matchMethod, matchReason);
            }

            note = matchReason;
            return ItemIdentity.PreservedUnresolved(
                entry.AssetType,
                lookupId,
                entry.SourceKey,
                entry.RelativePath,
                entry.Guid,
                entry.Name,
                entry.WasConfirmed,
                "unresolved",
                matchReason,
                entry.RawEntryBytes);
        }

        private static bool TryMatchCandidate(
            IdentityIndex index,
            SerializedIdentityEntry entry,
            ResolutionResult resolution,
            out IdentityRecord matched,
            out string method,
            out string reason)
        {
            matched = null;
            method = string.Empty;
            reason = string.Empty;

            if (index == null)
            {
                reason = "no identity index is available to verify " + entry.SourceKey + " :: " + entry.RelativePath;
                return false;
            }

            if (string.IsNullOrEmpty(entry.SourceKey))
            {
                reason = "serialized identity block has an empty SourceKey; refusing to guess";
                return false;
            }

            List<IdentityRecord> sameSource = CollectSameSourceCandidates(resolution, entry.SourceKey);

            // 1. Primary key: (SourceKey, RelativePath) within the resolved (type, id) bucket.
            List<IdentityRecord> byPath = FilterByPath(sameSource, entry.RelativePath);
            if (byPath.Count == 1)
            {
                matched = byPath[0];
                method = resolution != null && resolution.Kind == ResolutionKind.SameSource
                    ? "context-same-source+path"
                    : "index-source+path";
                reason = "matched primary key " + matched.IdentityText + " via "
                    + (resolution != null ? resolution.Kind.ToString() : "Direct");
                return true;
            }

            if (byPath.Count > 1)
            {
                if (entry.Guid != Guid.Empty)
                {
                    List<IdentityRecord> byPathAndGuid = FilterByGuid(byPath, entry.Guid);
                    if (byPathAndGuid.Count == 1)
                    {
                        matched = byPathAndGuid[0];
                        method = "index-source+path+guid";
                        reason = "disambiguated intra-source duplicate path using GUID " + matched.Guid;
                        return true;
                    }
                }

                reason = "intra-source ambiguity: " + byPath.Count + " candidates share " + entry.SourceKey + " :: " + entry.RelativePath;
                return false;
            }

            // 2. Author moved/renamed the asset within the same source under the same legacy id: match (SourceKey, Guid).
            if (entry.Guid != Guid.Empty)
            {
                List<IdentityRecord> sameBucketGuid = FilterByGuid(sameSource, entry.Guid);
                if (sameBucketGuid.Count == 1)
                {
                    matched = sameBucketGuid[0];
                    method = "context-same-source+guid";
                    reason = "recovered moved asset within " + entry.SourceKey + " by GUID " + entry.Guid;
                    return true;
                }

                if (sameBucketGuid.Count > 1)
                {
                    reason = "intra-source GUID ambiguity (" + sameBucketGuid.Count + " matches) in " + entry.SourceKey;
                    return false;
                }

                // 3. Author moved the asset or changed its legacy id: filter by (Guid, SourceKey, Type) BEFORE capping.
                List<IdentityRecord> sameSourceGuid = index.FindByGuid(entry.Guid, entry.SourceKey, entry.AssetType, 2);
                if (sameSourceGuid.Count == 1)
                {
                    matched = sameSourceGuid[0];
                    method = "index-guid+source";
                    reason = "recovered asset by GUID " + entry.Guid + " inside " + entry.SourceKey;
                    return true;
                }

                if (sameSourceGuid.Count > 1)
                {
                    reason = "multiple records in " + entry.SourceKey + " share GUID " + entry.Guid;
                    return false;
                }
            }

            // Never fall back to a different SourceKey even if only one candidate shares the numeric id.
            reason = "source '" + entry.SourceKey + "' has no matching record for '" + entry.RelativePath + "' in the loaded index";
            return false;
        }

        private static List<IdentityRecord> CollectSameSourceCandidates(ResolutionResult resolution, string sourceKey)
        {
            List<IdentityRecord> matches = new List<IdentityRecord>();
            if (resolution == null || resolution.Candidates == null)
            {
                return matches;
            }

            for (int index = 0; index < resolution.Candidates.Count; index++)
            {
                IdentityRecord candidate = resolution.Candidates[index];
                if (candidate != null && string.Equals(candidate.SourceKey, sourceKey, StringComparison.Ordinal))
                {
                    matches.Add(candidate);
                }
            }

            return matches;
        }

        private static List<IdentityRecord> FilterByPath(List<IdentityRecord> candidates, string relativePath)
        {
            List<IdentityRecord> matches = new List<IdentityRecord>();
            for (int index = 0; index < candidates.Count; index++)
            {
                if (string.Equals(candidates[index].RelativePath, relativePath, StringComparison.Ordinal))
                {
                    matches.Add(candidates[index]);
                }
            }

            return matches;
        }

        private static List<IdentityRecord> FilterByGuid(List<IdentityRecord> candidates, Guid guid)
        {
            List<IdentityRecord> matches = new List<IdentityRecord>();
            if (guid == Guid.Empty)
            {
                return matches;
            }

            for (int index = 0; index < candidates.Count; index++)
            {
                if (candidates[index].Guid == guid)
                {
                    matches.Add(candidates[index]);
                }
            }

            return matches;
        }

        private static bool MatchesMagic(byte[] payload, int offset, byte[] magic)
        {
            if (payload == null || offset < 0 || offset + magic.Length > payload.Length)
            {
                return false;
            }

            for (int index = 0; index < magic.Length; index++)
            {
                if (payload[offset + index] != magic[index])
                {
                    return false;
                }
            }

            return true;
        }

        private static byte[] CombineTwo(byte[] first, byte[] second)
        {
            int firstLen = first != null ? first.Length : 0;
            int secondLen = second != null ? second.Length : 0;
            byte[] combined = new byte[firstLen + secondLen];
            if (firstLen > 0)
            {
                Buffer.BlockCopy(first, 0, combined, 0, firstLen);
            }
            if (secondLen > 0)
            {
                Buffer.BlockCopy(second, 0, combined, firstLen, secondLen);
            }
            return combined;
        }

        private static byte[] CombineWithPrefix(List<byte[]> prefixChunks, byte[] tail)
        {
            if (prefixChunks == null || prefixChunks.Count == 0)
            {
                return tail ?? EmptyBytes;
            }

            List<byte[]> all = new List<byte[]>(prefixChunks.Count + 1);
            all.AddRange(prefixChunks);
            if (tail != null && tail.Length > 0)
            {
                all.Add(tail);
            }
            return CombineChunks(all);
        }

        private static byte[] CopySlice(byte[] source, int offset, int length)
        {
            if (source == null || length <= 0)
            {
                return EmptyBytes;
            }

            byte[] copy = new byte[length];
            Buffer.BlockCopy(source, offset, copy, 0, length);
            return copy;
        }

        private static byte[] CombineChunks(List<byte[]> chunks)
        {
            if (chunks == null || chunks.Count == 0)
            {
                return EmptyBytes;
            }

            int total = 0;
            for (int index = 0; index < chunks.Count; index++)
            {
                if (chunks[index] != null)
                {
                    total += chunks[index].Length;
                }
            }

            if (total == 0)
            {
                return EmptyBytes;
            }

            byte[] combined = new byte[total];
            int offset = 0;
            for (int index = 0; index < chunks.Count; index++)
            {
                byte[] chunk = chunks[index];
                if (chunk == null || chunk.Length == 0)
                {
                    continue;
                }

                Buffer.BlockCopy(chunk, 0, combined, offset, chunk.Length);
                offset += chunk.Length;
            }

            return combined;
        }

        private static void WriteUInt16LE(Stream stream, ushort value)
        {
            stream.WriteByte((byte)(value & 0xFF));
            stream.WriteByte((byte)((value >> 8) & 0xFF));
        }

        private static void WriteInt32LE(Stream stream, int value)
        {
            stream.WriteByte((byte)(value & 0xFF));
            stream.WriteByte((byte)((value >> 8) & 0xFF));
            stream.WriteByte((byte)((value >> 16) & 0xFF));
            stream.WriteByte((byte)((value >> 24) & 0xFF));
        }

        private static void WriteUInt32LE(Stream stream, uint value)
        {
            stream.WriteByte((byte)(value & 0xFF));
            stream.WriteByte((byte)((value >> 8) & 0xFF));
            stream.WriteByte((byte)((value >> 16) & 0xFF));
            stream.WriteByte((byte)((value >> 24) & 0xFF));
        }

        private static void WriteUtf8String(Stream stream, string value)
        {
            byte[] bytes = string.IsNullOrEmpty(value) ? EmptyBytes : Encoding.UTF8.GetBytes(value);
            if (bytes.Length > ushort.MaxValue)
            {
                throw new ArgumentException("Serialized identity string exceeds 65535 UTF-8 bytes.");
            }

            WriteUInt16LE(stream, (ushort)bytes.Length);
            if (bytes.Length > 0)
            {
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        private static ushort ReadUInt16LE(byte[] buffer, ref int cursor)
        {
            ushort value = (ushort)(buffer[cursor] | (buffer[cursor + 1] << 8));
            cursor += 2;
            return value;
        }

        private static int ReadInt32LE(byte[] buffer, ref int cursor)
        {
            int value = buffer[cursor]
                | (buffer[cursor + 1] << 8)
                | (buffer[cursor + 2] << 16)
                | (buffer[cursor + 3] << 24);
            cursor += 4;
            return value;
        }

        private static uint ReadUInt32LE(byte[] buffer, ref int cursor)
        {
            uint value = (uint)(buffer[cursor]
                | (buffer[cursor + 1] << 8)
                | (buffer[cursor + 2] << 16)
                | (buffer[cursor + 3] << 24));
            cursor += 4;
            return value;
        }

        private static bool TryReadUtf8String(byte[] buffer, int end, ref int cursor, out string value, out string error)
        {
            value = string.Empty;
            error = string.Empty;

            if (cursor + 2 > end)
            {
                error = "truncated string length inside identity entry";
                return false;
            }

            ushort length = ReadUInt16LE(buffer, ref cursor);
            if (cursor + length > end)
            {
                error = "string payload (" + length + " bytes) exceeds identity entry boundary";
                return false;
            }

            value = length == 0 ? string.Empty : Encoding.UTF8.GetString(buffer, cursor, length);
            cursor += length;
            return true;
        }

        private static readonly uint[] Crc32Table = BuildCrc32Table();

        private static uint[] BuildCrc32Table()
        {
            uint[] table = new uint[256];
            for (uint index = 0; index < 256; index++)
            {
                uint value = index;
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((value & 1u) != 0u)
                    {
                        value = 0xEDB88320u ^ (value >> 1);
                    }
                    else
                    {
                        value >>= 1;
                    }
                }
                table[index] = value;
            }
            return table;
        }

        private static uint ComputeSlotBindingCrc32(
            ushort pageIndex,
            uint slotIndex,
            byte x,
            byte y,
            byte rot,
            ushort itemId,
            byte amount,
            byte quality,
            byte[] state)
        {
            byte[] safeState = state ?? EmptyBytes;
            byte[] buffer = new byte[17 + safeState.Length];
            buffer[0] = (byte)(pageIndex & 0xFF);
            buffer[1] = (byte)((pageIndex >> 8) & 0xFF);
            buffer[2] = (byte)(slotIndex & 0xFF);
            buffer[3] = (byte)((slotIndex >> 8) & 0xFF);
            buffer[4] = (byte)((slotIndex >> 16) & 0xFF);
            buffer[5] = (byte)((slotIndex >> 24) & 0xFF);
            buffer[6] = x;
            buffer[7] = y;
            buffer[8] = rot;
            buffer[9] = (byte)(itemId & 0xFF);
            buffer[10] = (byte)((itemId >> 8) & 0xFF);
            buffer[11] = amount;
            buffer[12] = quality;
            uint stateLen = (uint)safeState.Length;
            buffer[13] = (byte)(stateLen & 0xFF);
            buffer[14] = (byte)((stateLen >> 8) & 0xFF);
            buffer[15] = (byte)((stateLen >> 16) & 0xFF);
            buffer[16] = (byte)((stateLen >> 24) & 0xFF);
            if (safeState.Length > 0)
            {
                Buffer.BlockCopy(safeState, 0, buffer, 17, safeState.Length);
            }
            return ComputeCrc32(buffer, 0, buffer.Length);
        }

        private static string BuildUnsafeReason(
            bool containerTruncated,
            bool containerHadSlotErrors,
            TrailerParseMeta trailerMeta)
        {
            if (containerTruncated)
            {
                return "save prefix or UBXS container was truncated";
            }
            if (containerHadSlotErrors)
            {
                return "UBXS container had damaged page/slot frames or duplicate keys";
            }
            if (trailerMeta != null && !string.IsNullOrEmpty(trailerMeta.TrailerStatus) && trailerMeta.TrailerStatus != "ok" && trailerMeta.TrailerStatus != "none")
            {
                return "UBID trailer status is " + trailerMeta.TrailerStatus;
            }
            return "structural integrity issue detected during decode";
        }

        private static uint ComputeCrc32(byte[] buffer, int offset, int count)
        {
            uint crc = 0xFFFFFFFFu;
            int limit = offset + count;
            for (int index = offset; index < limit; index++)
            {
                crc = Crc32Table[(crc ^ buffer[index]) & 0xFFu] ^ (crc >> 8);
            }
            return crc ^ 0xFFFFFFFFu;
        }

        private struct SlotKey : IEquatable<SlotKey>
        {
            internal readonly ushort PageIndex;
            internal readonly uint SlotIndex;

            internal SlotKey(ushort pageIndex, uint slotIndex)
            {
                PageIndex = pageIndex;
                SlotIndex = slotIndex;
            }

            public bool Equals(SlotKey other)
            {
                return PageIndex == other.PageIndex && SlotIndex == other.SlotIndex;
            }

            public override bool Equals(object obj)
            {
                return obj is SlotKey && Equals((SlotKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return ((int)PageIndex * 397) ^ (int)SlotIndex;
                }
            }
        }

        private sealed class NormalizedSavePage
        {
            internal readonly ushort PageIndex;
            internal readonly byte Width;
            internal readonly byte Height;
            internal readonly List<SaveItemSlot> Slots;
            internal readonly bool HeaderDamaged;
            internal readonly byte[] RawDamagedPageFrame;
            internal readonly byte[] PreservedPageTrailingBytes;

            internal NormalizedSavePage(
                ushort pageIndex,
                byte width,
                byte height,
                List<SaveItemSlot> slots,
                bool headerDamaged = false,
                byte[] rawDamagedPageFrame = null,
                byte[] preservedPageTrailingBytes = null)
            {
                PageIndex = pageIndex;
                Width = width;
                Height = height;
                Slots = slots;
                HeaderDamaged = headerDamaged;
                RawDamagedPageFrame = rawDamagedPageFrame ?? EmptyBytes;
                PreservedPageTrailingBytes = preservedPageTrailingBytes ?? EmptyBytes;
            }
        }

        private sealed class ParsedPageInfo
        {
            internal ushort PageIndex;
            internal byte Width;
            internal byte Height;
            internal bool Truncated;
            internal bool HeaderDamaged;
            internal int SlotCount;
            internal byte[] RawDamagedPageFrame = EmptyBytes;
            internal byte[] PreservedPageTrailingBytes = EmptyBytes;
            internal readonly List<string> Warnings = new List<string>();
        }

        private sealed class TrailerParseMeta
        {
            internal bool HasIdentityTrailer;
            internal bool UnsafeToOverwriteSource;
            internal bool HasUntrustedTrailerBoundary;
            internal string TrailerStatus = "none";
            internal byte[] RawTrailerBytes = EmptyBytes;
            internal byte[] UnassignedTrailerBytes = EmptyBytes;
        }

        private sealed class RawSlotData
        {
            internal ushort PageIndex;
            internal uint SlotIndex;
            internal byte X;
            internal byte Y;
            internal byte Rot;
            internal ushort Id;
            internal byte Amount;
            internal byte Quality;
            internal byte[] State;
        }

        private sealed class SerializedIdentityEntry
        {
            internal bool HasIdentity;
            internal bool WasConfirmed;
            internal bool HasSlotBinding;
            internal bool IsCorrupted;
            internal uint SlotBindingCrc32;
            internal ushort PageIndex;
            internal uint SlotIndex;
            internal string Error = string.Empty;
            internal EAssetType AssetType;
            internal ushort LegacyId;
            internal Guid Guid;
            internal string SourceKey = string.Empty;
            internal string RelativePath = string.Empty;
            internal string Name = string.Empty;
            internal byte[] RawEntryBytes;

            internal static SerializedIdentityEntry Empty()
            {
                return new SerializedIdentityEntry();
            }

            internal static SerializedIdentityEntry Corrupted(string error, byte[] rawEntryBytes)
            {
                SerializedIdentityEntry entry = new SerializedIdentityEntry();
                entry.IsCorrupted = true;
                entry.Error = error ?? "corrupted identity entry";
                entry.RawEntryBytes = rawEntryBytes;
                return entry;
            }
        }
    }
}
