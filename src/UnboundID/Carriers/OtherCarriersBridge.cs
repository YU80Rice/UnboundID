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
    /// Shared per-load carrier metadata tracked across load -> re-save cycles so damaged
    /// carrier trailers are never overwritten in-place.
    /// </summary>
    internal sealed class CarrierOverwriteState
    {
        public bool CanSafelyOverwriteOriginal = true;
        public string UnsafeReason = string.Empty;
        public byte[] PreservedRawEnvelope = new byte[0];
    }

    /// <summary>
    /// Session-scoped wire side-table (per C5 short-token rule in docs/04 §7) used when carrier
    /// wire channels enforce 1-byte (<=255) state lengths that cannot fit full GUID+SourceKey data.
    /// </summary>
    internal static class WireIdentitySideTable
    {
        private const int MaxRetainedTokens = 4096;

        private static readonly object Sync = new object();
        private static readonly Dictionary<uint, ItemIdentity[]> TokenIdentities = new Dictionary<uint, ItemIdentity[]>();
        private static readonly Queue<uint> TokenOrder = new Queue<uint>();
        private static readonly Dictionary<uint, ItemIdentity> DropInstanceIdentities = new Dictionary<uint, ItemIdentity>();
        private static readonly Queue<uint> DropInstanceOrder = new Queue<uint>();
        private static uint nextToken = 1;

        /// <summary>How many entries the side table holds, so a test can prove it starts empty.</summary>
        internal static int ProbeCountForTesting()
        {
            lock (Sync)
            {
                return TokenIdentities.Count + DropInstanceIdentities.Count;
            }
        }

        public static void Reset()
        {
            lock (Sync)
            {
                TokenIdentities.Clear();
                TokenOrder.Clear();
                DropInstanceIdentities.Clear();
                DropInstanceOrder.Clear();
                nextToken = 1;
            }
        }

        public static uint RegisterSingle(ItemIdentity identity)
        {
            if (identity == null || (!identity.Stamped && !identity.HasPreservedDetails))
            {
                return 0;
            }

            return RegisterBatch(new ItemIdentity[] { identity.Clone() });
        }

        public static uint RegisterBatch(IList<ItemIdentity> identities)
        {
            if (identities == null || identities.Count == 0)
            {
                return 0;
            }

            bool anyMeaningful = false;
            ItemIdentity[] snapshot = new ItemIdentity[identities.Count];
            for (int i = 0; i < identities.Count; i++)
            {
                ItemIdentity src = identities[i];
                if (src != null && (src.Stamped || src.HasPreservedDetails))
                {
                    snapshot[i] = src.Clone();
                    anyMeaningful = true;
                }
            }

            if (!anyMeaningful)
            {
                return 0;
            }

            lock (Sync)
            {
                uint token = nextToken++;
                if (nextToken == 0)
                {
                    nextToken = 1;
                }

                TokenIdentities[token] = snapshot;
                TokenOrder.Enqueue(token);
                while (TokenOrder.Count > MaxRetainedTokens)
                {
                    uint oldest = TokenOrder.Dequeue();
                    TokenIdentities.Remove(oldest);
                }

                return token;
            }
        }

        public static bool TryGetSingle(uint token, out ItemIdentity identity)
        {
            identity = null;
            ItemIdentity[] batch;
            if (!TryGetBatch(token, out batch) || batch == null || batch.Length == 0 || batch[0] == null)
            {
                return false;
            }

            identity = batch[0].Clone();
            return true;
        }

        public static bool TryGetBatch(uint token, out ItemIdentity[] identities)
        {
            identities = null;
            if (token == 0)
            {
                return false;
            }

            lock (Sync)
            {
                ItemIdentity[] stored;
                if (!TokenIdentities.TryGetValue(token, out stored) || stored == null)
                {
                    return false;
                }

                identities = new ItemIdentity[stored.Length];
                for (int i = 0; i < stored.Length; i++)
                {
                    identities[i] = stored[i] != null ? stored[i].Clone() : null;
                }
                return true;
            }
        }

        /// <summary>
        /// True when <paramref name="token"/> could have been issued by this process: tokens are handed out
        /// monotonically from 1, so anything at or above the next token never came from us. This is what lets
        /// the decode path tell a real trailer from a coincidental magic match, and it keeps that answer
        /// correct for tokens the retention window has already dropped (an evicted token is still below
        /// the counter, a coincidence is not).
        /// </summary>
        internal static bool IsIssuedToken(uint token)
        {
            if (token == 0)
            {
                return false;
            }

            lock (Sync)
            {
                return token < nextToken;
            }
        }

        public static void RegisterDroppedInstance(uint instanceId, ItemIdentity identity)
        {
            if (instanceId == 0 || identity == null || (!identity.Stamped && !identity.HasPreservedDetails))
            {
                return;
            }

            lock (Sync)
            {
                if (!DropInstanceIdentities.ContainsKey(instanceId))
                {
                    DropInstanceOrder.Enqueue(instanceId);
                }
                DropInstanceIdentities[instanceId] = identity.Clone();

                while (DropInstanceOrder.Count > MaxRetainedTokens)
                {
                    uint oldest = DropInstanceOrder.Dequeue();
                    DropInstanceIdentities.Remove(oldest);
                }
            }
        }

        public static bool TryGetDroppedInstance(uint instanceId, out ItemIdentity identity)
        {
            identity = null;
            if (instanceId == 0)
            {
                return false;
            }

            lock (Sync)
            {
                ItemIdentity found;
                if (!DropInstanceIdentities.TryGetValue(instanceId, out found) || found == null)
                {
                    return false;
                }

                identity = found.Clone();
                return true;
            }
        }
    }

    /// <summary>
    /// Shared wire-token suffix helpers + UBCR container-envelope framing + alias fallback helpers
    /// reused uniformly across all B2 carriers without modifying ItemSaveCodec frame formats.
    /// </summary>
    internal static class OtherCarriersBridge
    {
        public const int WireTokenTrailerLength = 8; // 4-byte Magic + 4-byte UInt32LE Token
        public const int WireMaxBytePrefix = 255;

        private static readonly byte[] EnvelopeMagic = new byte[] { (byte)'U', (byte)'B', (byte)'C', (byte)'R' };

        // Vanilla states longer than the one-byte NetPak length prefix can express. Counted here so a
        // truncated projection is never silent; zero while every caller stays inside the cap.
        private static long totalOversizedVanillaStates;
        private static readonly byte[] EmptyBytes = new byte[0];
        private static readonly uint[] Crc32Table = BuildCrc32Table();

        internal static long TotalOversizedVanillaStates
        {
            get { return totalOversizedVanillaStates; }
        }

        internal static void ResetOversizedStatsForTesting()
        {
            totalOversizedVanillaStates = 0;
        }

        public static bool TryAppendWireTokenTrailer(
            byte[] sourceState,
            byte[] magic4,
            uint token,
            int maxAllowedTotalBytes,
            out byte[] wireState)
        {
            byte[] clean = sourceState ?? EmptyBytes;
            if (token == 0 || magic4 == null || magic4.Length != 4)
            {
                wireState = CopyBytes(clean);
                return false;
            }

            int effectiveCap = Math.Min(maxAllowedTotalBytes, WireMaxBytePrefix);
            if (clean.Length > effectiveCap)
            {
                // The vanilla frame cannot express this state either: NetPak writes the length with a
                // one-byte conv.u1 prefix but emits every byte, so an oversized state desynchronises
                // the whole message and takes every following field with it. Identity is only ever an
                // addition, so it yields first: keep the leading bytes the reader can still trust and
                // let the caller's counter make the loss visible. Zero-identity callers never reach
                // this branch, which keeps their bytes exactly vanilla.
                totalOversizedVanillaStates++;
                wireState = CopySlice(clean, 0, effectiveCap);
                return false;
            }

            if (clean.Length + WireTokenTrailerLength > effectiveCap)
            {
                wireState = CopyBytes(clean);
                return false;
            }

            wireState = new byte[clean.Length + WireTokenTrailerLength];
            if (clean.Length > 0)
            {
                Buffer.BlockCopy(clean, 0, wireState, 0, clean.Length);
            }

            int offset = clean.Length;
            wireState[offset + 0] = magic4[0];
            wireState[offset + 1] = magic4[1];
            wireState[offset + 2] = magic4[2];
            wireState[offset + 3] = magic4[3];
            WriteUInt32LE(wireState, offset + 4, token);
            return true;
        }

        public static bool TryExtractWireTokenTrailer(
            byte[] wireState,
            byte[] magic4,
            out uint token,
            out byte[] cleanState)
        {
            token = 0;
            if (wireState == null)
            {
                cleanState = EmptyBytes;
                return false;
            }

            if (magic4 == null || magic4.Length != 4 || wireState.Length < WireTokenTrailerLength)
            {
                cleanState = CopyBytes(wireState);
                return false;
            }

            int trailerOffset = wireState.Length - WireTokenTrailerLength;
            for (int i = 0; i < 4; i++)
            {
                if (wireState[trailerOffset + i] != magic4[i])
                {
                    cleanState = CopyBytes(wireState);
                    return false;
                }
            }

            int tokenOffset = trailerOffset + 4;
            uint candidate = ReadUInt32LE(wireState, ref tokenOffset);
            if (candidate == 0 || !WireIdentitySideTable.IsIssuedToken(candidate))
            {
                // The magic matched but the token was never issued in this process, so these eight bytes are
                // part of the payload and not our trailer: a vanilla state that happens to end with the magic
                // (or a stale trailer from another session) must come back byte-identical instead of being
                // silently shortened.
                cleanState = CopyBytes(wireState);
                return false;
            }

            token = candidate;
            cleanState = CopySlice(wireState, 0, trailerOffset);
            return true;
        }

        public static byte[] WrapUbcrEnvelope(byte[] innerPayload)
        {
            byte[] inner = innerPayload ?? EmptyBytes;
            byte[] output = new byte[14 + inner.Length];
            output[0] = EnvelopeMagic[0];
            output[1] = EnvelopeMagic[1];
            output[2] = EnvelopeMagic[2];
            output[3] = EnvelopeMagic[3];
            output[4] = 1; // version
            output[5] = 0; // reserved flags
            WriteUInt32LE(output, 6, (uint)inner.Length);
            if (inner.Length > 0)
            {
                Buffer.BlockCopy(inner, 0, output, 10, inner.Length);
            }

            uint crc = ComputeCrc32(output, 0, 10 + inner.Length);
            WriteUInt32LE(output, 10 + inner.Length, crc);
            return output;
        }

        public static void ParseUbcrEnvelope(
            byte[] buffer,
            int offset,
            out bool hasEnvelope,
            out bool isValid,
            out byte[] innerPayload,
            out byte[] rawEnvelopeBytes,
            out string error)
        {
            hasEnvelope = false;
            isValid = false;
            innerPayload = EmptyBytes;
            rawEnvelopeBytes = EmptyBytes;
            error = string.Empty;

            if (buffer == null || offset < 0 || offset >= buffer.Length)
            {
                return;
            }

            hasEnvelope = true;
            rawEnvelopeBytes = CopySlice(buffer, offset, buffer.Length - offset);
            int remaining = buffer.Length - offset;
            if (remaining < 14)
            {
                error = "carrier UBCR envelope shorter than minimum 14 bytes (" + remaining + ")";
                return;
            }

            for (int i = 0; i < EnvelopeMagic.Length; i++)
            {
                if (buffer[offset + i] != EnvelopeMagic[i])
                {
                    error = "trailing bytes do not match UBCR magic";
                    return;
                }
            }

            byte version = buffer[offset + 4];
            byte flags = buffer[offset + 5];
            if (version != 1 || flags != 0)
            {
                error = "unsupported UBCR envelope version=" + version + " flags=" + flags;
                return;
            }

            int cursor = offset + 6;
            uint innerLen = ReadUInt32LE(buffer, ref cursor);
            long expectedTotal = 14L + innerLen;
            if (innerLen > int.MaxValue || expectedTotal != remaining)
            {
                error = "UBCR inner length (" + innerLen + ") mismatches remaining bytes (" + remaining + ")";
                return;
            }

            uint expectedCrc = ComputeCrc32(buffer, offset, 10 + (int)innerLen);
            int crcOffset = offset + 10 + (int)innerLen;
            uint actualCrc = ReadUInt32LE(buffer, ref crcOffset);
            if (expectedCrc != actualCrc)
            {
                error = "UBCR CRC32 mismatch (expected 0x" + expectedCrc.ToString("X8")
                    + ", got 0x" + actualCrc.ToString("X8") + ")";
                return;
            }

            innerPayload = CopySlice(buffer, offset + 10, (int)innerLen);
            isValid = true;
        }

        public static void ApplyAliasFallback(
            MultiPageSaveDecodeResult decode,
            IdentityIndex index,
            SourceAliasTable aliasTable,
            out int aliasResolvedCount,
            out int missingPreservedCount)
        {
            aliasResolvedCount = 0;
            missingPreservedCount = 0;
            if (decode == null)
            {
                return;
            }

            for (int p = 0; p < decode.Pages.Count; p++)
            {
                DecodedSavePage page = decode.Pages[p];
                if (page == null)
                {
                    continue;
                }

                for (int s = 0; s < page.Slots.Count; s++)
                {
                    DecodedSaveSlot slot = page.Slots[s];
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

                            Item rebound = new Item(
                                liveRecord.Id,
                                slot.Item.amount,
                                slot.Item.quality,
                                CopyBytes(slot.Item.state));
                            ItemIdentityTable.Stamp(rebound, aliasIdentity);

                            slot.Item = rebound;
                            slot.Identity = aliasIdentity;
                            slot.IdentityRestored = true;
                            slot.DecodeNote = aliasIdentity.Reason;
                            aliasResolvedCount++;
                            continue;
                        }
                    }

                    if (!slot.Identity.Stamped)
                    {
                        missingPreservedCount++;
                    }
                }
            }
        }

        /// <summary>
        /// True only when the identity actually carries information worth writing to disk. A null entry,
        /// an unstamped identity with no preserved details, and a stamp that names no source all count as
        /// absent: writing a trailer or an envelope for them grows the byte stream without changing what
        /// any reader can learn, which breaks byte-level transparency against a vanilla install.
        /// </summary>
        internal static bool CarriesIdentity(ItemIdentity identity)
        {
            return identity != null && (identity.Stamped || identity.HasPreservedDetails);
        }

        internal static byte[] CombineTwo(byte[] first, byte[] second)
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

        internal static byte[] CopyBytes(byte[] source)
        {
            if (source == null || source.Length == 0)
            {
                return EmptyBytes;
            }
            byte[] copy = new byte[source.Length];
            Buffer.BlockCopy(source, 0, copy, 0, source.Length);
            return copy;
        }

        internal static byte[] CopySlice(byte[] source, int offset, int length)
        {
            if (source == null || length <= 0 || offset < 0 || offset + length > source.Length)
            {
                return EmptyBytes;
            }
            byte[] copy = new byte[length];
            Buffer.BlockCopy(source, offset, copy, 0, length);
            return copy;
        }

        internal static void WriteUInt32LE(byte[] dest, int offset, uint value)
        {
            dest[offset + 0] = (byte)(value & 0xFF);
            dest[offset + 1] = (byte)((value >> 8) & 0xFF);
            dest[offset + 2] = (byte)((value >> 16) & 0xFF);
            dest[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        internal static uint ReadUInt32LE(byte[] src, ref int cursor)
        {
            uint value = (uint)src[cursor]
                | ((uint)src[cursor + 1] << 8)
                | ((uint)src[cursor + 2] << 16)
                | ((uint)src[cursor + 3] << 24);
            cursor += 4;
            return value;
        }

        internal static uint ComputeCrc32(byte[] data, int offset, int length)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < length; i++)
            {
                crc = Crc32Table[(crc ^ data[offset + i]) & 0xFFu] ^ (crc >> 8);
            }
            return crc ^ 0xFFFFFFFFu;
        }

        private static uint[] BuildCrc32Table()
        {
            uint[] table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int b = 0; b < 8; b++)
                {
                    c = (c & 1u) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                }
                table[i] = c;
            }
            return table;
        }
    }

    // =========================================================================
    // 1. Container (InteractableStorage + Display storage on disk)
    // =========================================================================

    internal sealed class StorageSnapshot
    {
        public ulong OwnerSteamId;
        public ulong GroupSteamId;
        public byte Width;
        public byte Height;
        public readonly List<InventorySlotData> Slots = new List<InventorySlotData>();
        public bool IsDisplay = false;
        public Item DisplayItem = null;
        public ushort DisplaySkin = 0;
        public ushort DisplayMythic = 0;
        public string DisplayTags = string.Empty;
        public string DisplayDynamicProps = string.Empty;
        public byte RotComp = 0;
    }

    internal sealed class StorageDecodeResult
    {
        public bool CanSafelyOverwriteOriginal = true;
        public string UnsafeReason = string.Empty;
        public bool HasIdentityEnvelope;
        public byte[] PreservedRawEnvelope = new byte[0];
        public int AliasResolvedCount;
        public int MissingPreservedCount;
        public ulong OwnerSteamId;
        public ulong GroupSteamId;
        public readonly List<InventorySlotData> Slots = new List<InventorySlotData>();
        public Item DisplayItem;
        public ushort DisplaySkin;
        public ushort DisplayMythic;
        public string DisplayTags = string.Empty;
        public string DisplayDynamicProps = string.Empty;
        public byte RotComp;
    }

    internal static class StorageCarrierCodec
    {
        private const int VanillaBufferLimit = 65535;
        private static readonly ConditionalWeakTable<object, CarrierOverwriteState> States =
            new ConditionalWeakTable<object, CarrierOverwriteState>();
        private static readonly object BlockSync = new object();

        public static bool TryGetOverwriteState(object key, out CarrierOverwriteState state)
        {
            if (key == null)
            {
                state = null;
                return false;
            }
            return States.TryGetValue(key, out state);
        }

        public static byte[] Encode(StorageSnapshot snapshot, object stateKey = null)
        {
            if (snapshot == null)
            {
                return new byte[0];
            }

            CarrierOverwriteState priorState;
            if (TryGetOverwriteState(stateKey, out priorState)
                && !priorState.CanSafelyOverwriteOriginal
                && priorState.PreservedRawEnvelope != null
                && priorState.PreservedRawEnvelope.Length > 0)
            {
                byte[] safePrefix = BuildVanillaStoragePrefix(snapshot, omitOverflowingSlots: true);
                return OtherCarriersBridge.CombineTwo(safePrefix, priorState.PreservedRawEnvelope);
            }

            bool fitsVanilla = DoesStorageFitVanillaPrefix(snapshot);
            byte[] prefix = BuildVanillaStoragePrefix(snapshot, omitOverflowingSlots: !fitsVanilla);

            // Byte-level transparency: when nothing in this container needs the codec, the file must be
            // exactly what vanilla would have written. Wrapping an identity-free payload in a UBCR
            // envelope used to grow every such container by the envelope header for no gain.
            if (!NeedsIdentityEnvelope(snapshot, fitsVanilla))
            {
                return prefix;
            }

            List<SavePage> pages = new List<SavePage>(2);
            List<SaveItemSlot> containerSlots = new List<SaveItemSlot>(snapshot.Slots.Count);
            for (int i = 0; i < snapshot.Slots.Count; i++)
            {
                InventorySlotData slot = snapshot.Slots[i];
                if (slot != null && slot.Item != null)
                {
                    containerSlots.Add(new SaveItemSlot(slot.X, slot.Y, slot.Rot, slot.Item));
                }
            }
            pages.Add(new SavePage(0, snapshot.Width, snapshot.Height, containerSlots));

            if (snapshot.IsDisplay && snapshot.DisplayItem != null)
            {
                pages.Add(new SavePage(1, 1, 1, new List<SaveItemSlot>
                {
                    new SaveItemSlot(0, 0, 0, snapshot.DisplayItem)
                }));
            }

            byte[] codecPayload = ItemSaveCodec.EncodeMultiPageSave(pages, includeIdentityTrailer: true);
            byte[] envelope = OtherCarriersBridge.WrapUbcrEnvelope(codecPayload);
            return OtherCarriersBridge.CombineTwo(prefix, envelope);
        }

        public static StorageDecodeResult Decode(
            byte[] stateBytes,
            bool isDisplay,
            IdentityIndex index,
            SourceAliasTable aliasTable,
            object stateKey = null)
        {
            StorageDecodeResult result = new StorageDecodeResult();
            if (stateBytes == null || stateBytes.Length < 17)
            {
                RecordState(stateKey, true, string.Empty, new byte[0]);
                return result;
            }

            int afterVanillaOffset = 0;
            List<InventorySlotData> vanillaSlots = new List<InventorySlotData>();
            bool vanillaTruncated = false;

            try
            {
                Block block = new Block(stateBytes);
                result.OwnerSteamId = block.readUInt64();
                result.GroupSteamId = block.readUInt64();
                byte count = block.readByte();

                for (int i = 0; i < count; i++)
                {
                    if (block.step + 8 > stateBytes.Length)
                    {
                        vanillaTruncated = true;
                        break;
                    }

                    byte x = block.readByte();
                    byte y = block.readByte();
                    byte rot = block.readByte();
                    ushort id = block.readUInt16();
                    byte amount = block.readByte();
                    byte quality = block.readByte();
                    byte stateLen = stateBytes[block.step];
                    if (block.step + 1 + stateLen > stateBytes.Length)
                    {
                        vanillaTruncated = true;
                        break;
                    }
                    byte[] itemState = block.readByteArray() ?? new byte[0];
                    vanillaSlots.Add(new InventorySlotData(x, y, rot, new Item(id, amount, quality, itemState)));
                }

                if (!vanillaTruncated && isDisplay && block.step + 4 <= stateBytes.Length)
                {
                    result.DisplaySkin = block.readUInt16();
                    result.DisplayMythic = block.readUInt16();
                    if (block.step < stateBytes.Length)
                    {
                        result.DisplayTags = block.readString() ?? string.Empty;
                    }
                    if (block.step < stateBytes.Length)
                    {
                        result.DisplayDynamicProps = block.readString() ?? string.Empty;
                    }
                    if (block.step < stateBytes.Length)
                    {
                        result.RotComp = block.readByte();
                    }
                }

                afterVanillaOffset = block.step;
            }
            catch (Exception ex)
            {
                vanillaTruncated = true;
                result.CanSafelyOverwriteOriginal = false;
                result.UnsafeReason = "vanilla storage header read error: " + ex.Message;
            }

            if (vanillaTruncated)
            {
                result.CanSafelyOverwriteOriginal = false;
                if (string.IsNullOrEmpty(result.UnsafeReason))
                {
                    result.UnsafeReason = "vanilla storage prefix truncated";
                }
                result.Slots.AddRange(vanillaSlots);
                byte[] tail = OtherCarriersBridge.CopySlice(stateBytes, afterVanillaOffset, stateBytes.Length - afterVanillaOffset);
                result.PreservedRawEnvelope = tail;
                RecordState(stateKey, false, result.UnsafeReason, tail);
                return result;
            }

            bool hasEnvelope;
            bool envelopeValid;
            byte[] innerPayload;
            byte[] rawEnvelope;
            string envError;
            OtherCarriersBridge.ParseUbcrEnvelope(
                stateBytes,
                afterVanillaOffset,
                out hasEnvelope,
                out envelopeValid,
                out innerPayload,
                out rawEnvelope,
                out envError);

            result.HasIdentityEnvelope = hasEnvelope;
            result.PreservedRawEnvelope = rawEnvelope;

            if (!hasEnvelope)
            {
                result.Slots.AddRange(vanillaSlots);
                RecordState(stateKey, true, string.Empty, new byte[0]);
                return result;
            }

            if (!envelopeValid)
            {
                result.CanSafelyOverwriteOriginal = false;
                result.UnsafeReason = envError;
                result.Slots.AddRange(vanillaSlots);
                RecordState(stateKey, false, envError, rawEnvelope);
                return result;
            }

            MultiPageSaveDecodeResult multi = ItemSaveCodec.DecodeMultiPageSave(innerPayload, index, null, 0);
            int aliasCount;
            int missingCount;
            OtherCarriersBridge.ApplyAliasFallback(multi, index, aliasTable, out aliasCount, out missingCount);
            result.AliasResolvedCount = aliasCount;
            result.MissingPreservedCount = missingCount;

            if (!multi.CanSafelyOverwriteOriginal)
            {
                result.CanSafelyOverwriteOriginal = false;
                result.UnsafeReason = multi.UnsafeOverwriteReason;
                RecordState(stateKey, false, result.UnsafeReason, rawEnvelope);
            }
            else
            {
                RecordState(stateKey, true, string.Empty, new byte[0]);
            }

            for (int p = 0; p < multi.Pages.Count; p++)
            {
                DecodedSavePage page = multi.Pages[p];
                if (page.PageIndex == 0)
                {
                    for (int s = 0; s < page.Slots.Count; s++)
                    {
                        DecodedSaveSlot slot = page.Slots[s];
                        if (slot != null && slot.Item != null)
                        {
                            result.Slots.Add(new InventorySlotData(slot.X, slot.Y, slot.Rot, slot.Item));
                        }
                    }
                }
                else if (page.PageIndex == 1 && page.Slots.Count > 0 && page.Slots[0] != null)
                {
                    result.DisplayItem = page.Slots[0].Item;
                }
            }

            return result;
        }

        /// <summary>
        /// Decides whether the codec payload has to be emitted at all. Three things can only live in the
        /// envelope: slot states the vanilla prefix has to drop, the display item (vanilla storage has no
        /// slot for it), and any item whose identity survived into this process. When none of them apply,
        /// the vanilla prefix is a complete and lossless representation and must be written alone.
        /// </summary>
        private static bool NeedsIdentityEnvelope(StorageSnapshot snapshot, bool fitsVanilla)
        {
            if (!fitsVanilla)
            {
                return true;
            }

            if (snapshot.IsDisplay && snapshot.DisplayItem != null)
            {
                return true;
            }

            for (int i = 0; i < snapshot.Slots.Count; i++)
            {
                InventorySlotData slot = snapshot.Slots[i];
                if (slot == null || slot.Item == null)
                {
                    continue;
                }

                ItemIdentity identity;
                if (ItemIdentityTable.TryGet(slot.Item, out identity) && OtherCarriersBridge.CarriesIdentity(identity))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool DoesStorageFitVanillaPrefix(StorageSnapshot snapshot)
        {
            if (snapshot.Slots.Count > byte.MaxValue)
            {
                return false;
            }

            long bytes = 17L; // owner(8) + group(8) + count(1)
            for (int i = 0; i < snapshot.Slots.Count; i++)
            {
                InventorySlotData slot = snapshot.Slots[i];
                if (slot == null || slot.Item == null) continue;
                int stLen = slot.Item.state != null ? slot.Item.state.Length : 0;
                if (stLen > byte.MaxValue) return false;
                bytes += 8L + stLen;
                if (bytes > VanillaBufferLimit - 256) return false;
            }

            return true;
        }

        private static byte[] BuildVanillaStoragePrefix(StorageSnapshot snapshot, bool omitOverflowingSlots)
        {
            lock (BlockSync)
            {
                Block block = new Block();
                block.writeUInt64(snapshot.OwnerSteamId);
                block.writeUInt64(snapshot.GroupSteamId);

                if (omitOverflowingSlots)
                {
                    block.writeByte(0);
                }
                else
                {
                    int validCount = 0;
                    for (int i = 0; i < snapshot.Slots.Count; i++)
                    {
                        if (snapshot.Slots[i] != null && snapshot.Slots[i].Item != null) validCount++;
                    }
                    block.writeByte((byte)validCount);

                    for (int i = 0; i < snapshot.Slots.Count; i++)
                    {
                        InventorySlotData slot = snapshot.Slots[i];
                        if (slot == null || slot.Item == null) continue;
                        block.writeByte(slot.X);
                        block.writeByte(slot.Y);
                        block.writeByte(slot.Rot);
                        block.writeUInt16(slot.Item.id);
                        block.writeByte(slot.Item.amount);
                        block.writeByte(slot.Item.quality);
                        block.writeByteArray(slot.Item.state ?? new byte[0]);
                    }
                }

                if (snapshot.IsDisplay)
                {
                    block.writeUInt16(snapshot.DisplaySkin);
                    block.writeUInt16(snapshot.DisplayMythic);
                    block.writeString(snapshot.DisplayTags ?? string.Empty);
                    block.writeString(snapshot.DisplayDynamicProps ?? string.Empty);
                    block.writeByte(snapshot.RotComp);
                }

                int size;
                byte[] raw = block.getBytes(out size);
                return OtherCarriersBridge.CopySlice(raw, 0, size);
            }
        }

        private static void RecordState(object stateKey, bool safe, string reason, byte[] rawEnvelope)
        {
            if (stateKey == null)
            {
                return;
            }

            CarrierOverwriteState state = States.GetOrCreateValue(stateKey);
            state.CanSafelyOverwriteOriginal = safe;
            state.UnsafeReason = reason ?? string.Empty;
            state.PreservedRawEnvelope = rawEnvelope ?? new byte[0];
        }
    }

    // =========================================================================
    // 2. Vehicle Trunk (InteractableVehicle.trunkItems / VehicleManager archive)
    // =========================================================================

    internal sealed class VehicleTrunkSnapshot
    {
        public uint VehicleInstanceId;
        public byte Width;
        public byte Height;
        public readonly List<InventorySlotData> Slots = new List<InventorySlotData>();
    }

    internal sealed class VehicleTrunkDecodeEntry
    {
        public uint VehicleInstanceId;
        public byte Width;
        public byte Height;
        public bool Corrupted;
        public string Error = string.Empty;
        public byte[] PreservedRawEntryFrame = new byte[0];
        public readonly List<InventorySlotData> Slots = new List<InventorySlotData>();
        public int AliasResolvedCount;
        public int MissingPreservedCount;
    }

    internal sealed class VehicleTrunkArchiveDecodeResult
    {
        public bool CanSafelyOverwriteOriginal = true;
        public string UnsafeReason = string.Empty;
        public readonly Dictionary<uint, VehicleTrunkDecodeEntry> EntriesByInstanceId =
            new Dictionary<uint, VehicleTrunkDecodeEntry>();
        public byte[] PreservedTrailingBytes = new byte[0];
        public int AliasResolvedCount;
        public int MissingPreservedCount;
    }

    internal static class VehicleTrunkArchiveCodec
    {
        public const string CompanionFileName = "Vehicles.unboundid.dat";
        private static readonly byte[] ArchiveMagic = new byte[] { (byte)'U', (byte)'B', (byte)'V', (byte)'T' };

        public static string GetCompanionPathFromVehiclesSave(string vehiclesDatPath)
        {
            if (string.IsNullOrWhiteSpace(vehiclesDatPath))
            {
                return CompanionFileName;
            }

            try
            {
                string dir = Path.GetDirectoryName(vehiclesDatPath);
                return string.IsNullOrEmpty(dir) ? CompanionFileName : Path.Combine(dir, CompanionFileName);
            }
            catch (Exception)
            {
                return CompanionFileName;
            }
        }

        public static byte[] EncodeArchive(
            IList<VehicleTrunkSnapshot> vehicles,
            VehicleTrunkArchiveDecodeResult priorUnsafeState = null)
        {
            if (priorUnsafeState != null
                && !priorUnsafeState.CanSafelyOverwriteOriginal
                && priorUnsafeState.EntriesByInstanceId.Count == 0
                && priorUnsafeState.PreservedTrailingBytes != null
                && priorUnsafeState.PreservedTrailingBytes.Length > 0)
            {
                return OtherCarriersBridge.CopyBytes(priorUnsafeState.PreservedTrailingBytes);
            }

            List<byte[]> recordFrames = new List<byte[]>();
            if (vehicles != null)
            {
                for (int i = 0; i < vehicles.Count; i++)
                {
                    VehicleTrunkSnapshot trunk = vehicles[i];
                    if (trunk == null)
                    {
                        continue;
                    }

                    VehicleTrunkDecodeEntry priorEntry;
                    if (priorUnsafeState != null
                        && priorUnsafeState.EntriesByInstanceId.TryGetValue(trunk.VehicleInstanceId, out priorEntry)
                        && priorEntry != null
                        && priorEntry.Corrupted
                        && priorEntry.PreservedRawEntryFrame != null
                        && priorEntry.PreservedRawEntryFrame.Length > 0)
                    {
                        recordFrames.Add(priorEntry.PreservedRawEntryFrame);
                        continue;
                    }

                    List<SaveItemSlot> saveSlots = new List<SaveItemSlot>(trunk.Slots.Count);
                    for (int s = 0; s < trunk.Slots.Count; s++)
                    {
                        InventorySlotData slot = trunk.Slots[s];
                        if (slot != null && slot.Item != null)
                        {
                            saveSlots.Add(new SaveItemSlot(slot.X, slot.Y, slot.Rot, slot.Item));
                        }
                    }

                    byte[] inner = ItemSaveCodec.EncodeMultiPageSave(new List<SavePage>
                    {
                        new SavePage(0, trunk.Width, trunk.Height, saveSlots)
                    }, includeIdentityTrailer: true);

                    byte[] frame = new byte[12 + inner.Length];
                    OtherCarriersBridge.WriteUInt32LE(frame, 0, trunk.VehicleInstanceId);
                    OtherCarriersBridge.WriteUInt32LE(frame, 4, (uint)inner.Length);
                    if (inner.Length > 0)
                    {
                        Buffer.BlockCopy(inner, 0, frame, 8, inner.Length);
                    }
                    uint crc = OtherCarriersBridge.ComputeCrc32(frame, 0, 8 + inner.Length);
                    OtherCarriersBridge.WriteUInt32LE(frame, 8 + inner.Length, crc);
                    recordFrames.Add(frame);
                }
            }

            using (MemoryStream stream = new MemoryStream())
            {
                stream.Write(ArchiveMagic, 0, ArchiveMagic.Length);
                stream.WriteByte(1); // version
                stream.WriteByte(0); // flags
                byte[] countBytes = new byte[4];
                OtherCarriersBridge.WriteUInt32LE(countBytes, 0, (uint)recordFrames.Count);
                stream.Write(countBytes, 0, 4);

                for (int i = 0; i < recordFrames.Count; i++)
                {
                    byte[] frame = recordFrames[i];
                    stream.Write(frame, 0, frame.Length);
                }

                if (priorUnsafeState != null
                    && priorUnsafeState.PreservedTrailingBytes != null
                    && priorUnsafeState.PreservedTrailingBytes.Length > 0)
                {
                    stream.Write(priorUnsafeState.PreservedTrailingBytes, 0, priorUnsafeState.PreservedTrailingBytes.Length);
                }

                return stream.ToArray();
            }
        }

        public static VehicleTrunkArchiveDecodeResult DecodeArchive(
            byte[] archiveBytes,
            IdentityIndex index,
            SourceAliasTable aliasTable)
        {
            VehicleTrunkArchiveDecodeResult result = new VehicleTrunkArchiveDecodeResult();
            if (archiveBytes == null || archiveBytes.Length == 0)
            {
                return result;
            }

            if (archiveBytes.Length < 10
                || archiveBytes[0] != ArchiveMagic[0]
                || archiveBytes[1] != ArchiveMagic[1]
                || archiveBytes[2] != ArchiveMagic[2]
                || archiveBytes[3] != ArchiveMagic[3]
                || archiveBytes[4] != 1
                || archiveBytes[5] != 0)
            {
                result.CanSafelyOverwriteOriginal = false;
                result.UnsafeReason = "invalid or unsupported UBVT vehicle trunk archive header";
                result.PreservedTrailingBytes = OtherCarriersBridge.CopyBytes(archiveBytes);
                return result;
            }

            int cursor = 6;
            uint count = OtherCarriersBridge.ReadUInt32LE(archiveBytes, ref cursor);

            for (uint entryIdx = 0; entryIdx < count; entryIdx++)
            {
                if (cursor + 12 > archiveBytes.Length)
                {
                    result.CanSafelyOverwriteOriginal = false;
                    result.UnsafeReason = "truncated vehicle trunk frame header at index " + entryIdx;
                    result.PreservedTrailingBytes = OtherCarriersBridge.CopySlice(archiveBytes, cursor, archiveBytes.Length - cursor);
                    break;
                }

                int frameStart = cursor;
                uint instanceId = OtherCarriersBridge.ReadUInt32LE(archiveBytes, ref cursor);
                uint innerLen = OtherCarriersBridge.ReadUInt32LE(archiveBytes, ref cursor);
                long frameEnd = (long)frameStart + 12L + innerLen;

                if (innerLen > int.MaxValue || frameEnd > archiveBytes.Length)
                {
                    result.CanSafelyOverwriteOriginal = false;
                    result.UnsafeReason = "truncated vehicle trunk frame body for instanceID=" + instanceId;
                    result.PreservedTrailingBytes = OtherCarriersBridge.CopySlice(archiveBytes, frameStart, archiveBytes.Length - frameStart);
                    break;
                }

                VehicleTrunkDecodeEntry entry = new VehicleTrunkDecodeEntry();
                entry.VehicleInstanceId = instanceId;
                int intLen = (int)innerLen;
                entry.PreservedRawEntryFrame = OtherCarriersBridge.CopySlice(archiveBytes, frameStart, 12 + intLen);

                uint expectedCrc = OtherCarriersBridge.ComputeCrc32(archiveBytes, frameStart, 8 + intLen);
                int crcCursor = frameStart + 8 + intLen;
                uint actualCrc = OtherCarriersBridge.ReadUInt32LE(archiveBytes, ref crcCursor);

                if (expectedCrc != actualCrc)
                {
                    entry.Corrupted = true;
                    entry.Error = "vehicle trunk CRC32 mismatch for instanceID=" + instanceId;
                    result.CanSafelyOverwriteOriginal = false;
                    result.UnsafeReason = entry.Error;
                    result.EntriesByInstanceId[instanceId] = entry;
                    cursor = (int)frameEnd;
                    continue;
                }

                byte[] innerPayload = OtherCarriersBridge.CopySlice(archiveBytes, frameStart + 8, intLen);
                MultiPageSaveDecodeResult decoded = ItemSaveCodec.DecodeMultiPageSave(innerPayload, index, null, 1);
                int aliasCount;
                int missingCount;
                OtherCarriersBridge.ApplyAliasFallback(decoded, index, aliasTable, out aliasCount, out missingCount);
                entry.AliasResolvedCount = aliasCount;
                entry.MissingPreservedCount = missingCount;
                result.AliasResolvedCount += aliasCount;
                result.MissingPreservedCount += missingCount;

                if (!decoded.CanSafelyOverwriteOriginal)
                {
                    entry.Corrupted = true;
                    entry.Error = decoded.UnsafeOverwriteReason;
                    result.CanSafelyOverwriteOriginal = false;
                    result.UnsafeReason = decoded.UnsafeOverwriteReason;
                }

                if (decoded.Pages.Count > 0 && decoded.Pages[0] != null)
                {
                    DecodedSavePage p0 = decoded.Pages[0];
                    entry.Width = p0.Width;
                    entry.Height = p0.Height;
                    for (int s = 0; s < p0.Slots.Count; s++)
                    {
                        DecodedSaveSlot slot = p0.Slots[s];
                        if (slot != null && slot.Item != null)
                        {
                            entry.Slots.Add(new InventorySlotData(slot.X, slot.Y, slot.Rot, slot.Item));
                        }
                    }
                }

                result.EntriesByInstanceId[instanceId] = entry;
                cursor = (int)frameEnd;
            }

            if (cursor < archiveBytes.Length && result.PreservedTrailingBytes.Length == 0)
            {
                result.CanSafelyOverwriteOriginal = false;
                result.UnsafeReason = "unparsed trailing bytes in UBVT archive";
                result.PreservedTrailingBytes = OtherCarriersBridge.CopySlice(archiveBytes, cursor, archiveBytes.Length - cursor);
            }

            return result;
        }
    }

    // =========================================================================
    // 3. Mannequin (7 fixed slots persistence + <=255B ReceiveUpdate wire cap)
    // =========================================================================

    internal sealed class MannequinSnapshot
    {
        public const int FixedSlotCount = 7;

        public ulong OwnerSteamId;
        public ulong GroupSteamId;
        public readonly int[] VisualIds = new int[FixedSlotCount];
        public readonly Item[] SlotItems = new Item[FixedSlotCount];
        public byte PoseComp;
    }

    internal sealed class MannequinDecodeResult
    {
        public bool CanSafelyOverwriteOriginal = true;
        public string UnsafeReason = string.Empty;
        public bool HasIdentityEnvelope;
        public byte[] PreservedRawEnvelope = new byte[0];
        public ulong OwnerSteamId;
        public ulong GroupSteamId;
        public readonly int[] VisualIds = new int[MannequinSnapshot.FixedSlotCount];
        public readonly Item[] SlotItems = new Item[MannequinSnapshot.FixedSlotCount];
        public byte PoseComp;
        public int AliasResolvedCount;
        public int MissingPreservedCount;
    }

    internal static class MannequinCarrierCodec
    {
        private static readonly byte[] WireMagic = new byte[] { (byte)'U', (byte)'B', (byte)'M', (byte)'K' };
        private static readonly ConditionalWeakTable<object, CarrierOverwriteState> States =
            new ConditionalWeakTable<object, CarrierOverwriteState>();
        private static readonly object BlockSync = new object();

        public static byte[] EncodePersistentState(MannequinSnapshot snapshot, object stateKey = null)
        {
            if (snapshot == null)
            {
                return new byte[0];
            }

            byte[] vanillaPrefix = BuildVanillaMannequinPrefix(snapshot);

            CarrierOverwriteState priorState;
            if (States.TryGetValue(stateKey ?? new object(), out priorState)
                && !priorState.CanSafelyOverwriteOriginal
                && priorState.PreservedRawEnvelope != null
                && priorState.PreservedRawEnvelope.Length > 0)
            {
                return OtherCarriersBridge.CombineTwo(vanillaPrefix, priorState.PreservedRawEnvelope);
            }

            // Byte-level transparency: an all-empty mannequin has nothing the codec could add, so the
            // vanilla state alone is the complete representation.
            if (!NeedsIdentityEnvelope(snapshot))
            {
                return vanillaPrefix;
            }

            List<SaveItemSlot> saveSlots = new List<SaveItemSlot>(MannequinSnapshot.FixedSlotCount);
            for (int slotIdx = 0; slotIdx < MannequinSnapshot.FixedSlotCount; slotIdx++)
            {
                Item slotItem = snapshot.SlotItems[slotIdx];
                Item encodedItem = slotItem ?? new Item(0, 1, 100, new byte[0]);
                SaveItemSlot saveSlot = new SaveItemSlot((byte)slotIdx, 0, 0, encodedItem);
                saveSlot.ExplicitSlotIndex = (uint)slotIdx;
                saveSlots.Add(saveSlot);
            }

            byte[] codecPayload = ItemSaveCodec.EncodeMultiPageSave(new List<SavePage>
            {
                new SavePage(0, 7, 1, saveSlots)
            }, includeIdentityTrailer: true);

            byte[] envelope = OtherCarriersBridge.WrapUbcrEnvelope(codecPayload);
            return OtherCarriersBridge.CombineTwo(vanillaPrefix, envelope);
        }

        public static MannequinDecodeResult DecodePersistentState(
            byte[] stateBytes,
            IdentityIndex index,
            SourceAliasTable aliasTable,
            object stateKey = null)
        {
            MannequinDecodeResult result = new MannequinDecodeResult();
            if (stateBytes == null || stateBytes.Length == 0)
            {
                return result;
            }

            int afterVanillaOffset = 0;
            bool vanillaTruncated = false;
            ushort[] rawIds = new ushort[MannequinSnapshot.FixedSlotCount];
            byte[] rawQualities = new byte[MannequinSnapshot.FixedSlotCount];
            byte[][] rawStates = new byte[MannequinSnapshot.FixedSlotCount][];

            try
            {
                Block block = new Block(stateBytes);
                result.OwnerSteamId = block.readUInt64();
                result.GroupSteamId = block.readUInt64();

                for (int i = 0; i < MannequinSnapshot.FixedSlotCount; i++)
                {
                    result.VisualIds[i] = block.readInt32();
                }

                for (int i = 0; i < MannequinSnapshot.FixedSlotCount; i++)
                {
                    rawIds[i] = block.readUInt16();
                    rawQualities[i] = block.readByte();
                }

                for (int i = 0; i < MannequinSnapshot.FixedSlotCount; i++)
                {
                    rawStates[i] = block.readByteArray() ?? new byte[0];
                }

                result.PoseComp = block.readByte();
                afterVanillaOffset = block.step;

                for (int i = 0; i < MannequinSnapshot.FixedSlotCount; i++)
                {
                    if (rawIds[i] != 0 || (rawStates[i] != null && rawStates[i].Length > 0))
                    {
                        result.SlotItems[i] = new Item(rawIds[i], 1, rawQualities[i], rawStates[i]);
                    }
                }
            }
            catch (Exception ex)
            {
                vanillaTruncated = true;
                result.CanSafelyOverwriteOriginal = false;
                result.UnsafeReason = "vanilla mannequin state read error: " + ex.Message;
            }

            if (vanillaTruncated)
            {
                if (stateKey != null)
                {
                    CarrierOverwriteState st = States.GetOrCreateValue(stateKey);
                    st.CanSafelyOverwriteOriginal = false;
                    st.UnsafeReason = result.UnsafeReason;
                }
                return result;
            }

            bool hasEnvelope;
            bool isValid;
            byte[] innerPayload;
            byte[] rawEnvelope;
            string envErr;
            OtherCarriersBridge.ParseUbcrEnvelope(
                stateBytes,
                afterVanillaOffset,
                out hasEnvelope,
                out isValid,
                out innerPayload,
                out rawEnvelope,
                out envErr);

            result.HasIdentityEnvelope = hasEnvelope;
            result.PreservedRawEnvelope = rawEnvelope;

            if (!hasEnvelope)
            {
                RecordState(stateKey, true, string.Empty, new byte[0]);
                return result;
            }

            if (!isValid)
            {
                result.CanSafelyOverwriteOriginal = false;
                result.UnsafeReason = envErr;
                RecordState(stateKey, false, envErr, rawEnvelope);
                return result;
            }

            MultiPageSaveDecodeResult decoded = ItemSaveCodec.DecodeMultiPageSave(innerPayload, index, null, 1);
            int aliasCount;
            int missingCount;
            OtherCarriersBridge.ApplyAliasFallback(decoded, index, aliasTable, out aliasCount, out missingCount);
            result.AliasResolvedCount = aliasCount;
            result.MissingPreservedCount = missingCount;

            if (!decoded.CanSafelyOverwriteOriginal)
            {
                result.CanSafelyOverwriteOriginal = false;
                result.UnsafeReason = decoded.UnsafeOverwriteReason;
                RecordState(stateKey, false, decoded.UnsafeOverwriteReason, rawEnvelope);
            }
            else
            {
                RecordState(stateKey, true, string.Empty, new byte[0]);
            }

            if (decoded.Pages.Count > 0 && decoded.Pages[0] != null)
            {
                DecodedSavePage p0 = decoded.Pages[0];
                for (int i = 0; i < p0.Slots.Count && i < MannequinSnapshot.FixedSlotCount; i++)
                {
                    DecodedSaveSlot slot = p0.Slots[i];
                    if (slot == null || slot.Item == null) continue;
                    int slotIndex = slot.SlotIndex < MannequinSnapshot.FixedSlotCount ? (int)slot.SlotIndex : i;
                    if (slot.Item.id == 0 && (slot.Item.state == null || slot.Item.state.Length == 0))
                    {
                        result.SlotItems[slotIndex] = null;
                    }
                    else
                    {
                        result.SlotItems[slotIndex] = slot.Item;
                    }
                }
            }

            return result;
        }

        public static byte[] EncodeWireState(byte[] persistentOrVanillaBytes, IList<Item> sevenSlotItems)
        {
            byte[] vanillaOnly = StripUbcrTailIfPresent(persistentOrVanillaBytes);
            ItemIdentity[] ids = new ItemIdentity[MannequinSnapshot.FixedSlotCount];
            if (sevenSlotItems != null)
            {
                int count = Math.Min(sevenSlotItems.Count, MannequinSnapshot.FixedSlotCount);
                for (int i = 0; i < count; i++)
                {
                    ItemIdentity id;
                    if (sevenSlotItems[i] != null && ItemIdentityTable.TryGet(sevenSlotItems[i], out id))
                    {
                        ids[i] = id;
                    }
                }
            }

            uint token = WireIdentitySideTable.RegisterBatch(ids);
            byte[] wireBytes;
            OtherCarriersBridge.TryAppendWireTokenTrailer(
                vanillaOnly,
                WireMagic,
                token,
                OtherCarriersBridge.WireMaxBytePrefix,
                out wireBytes);
            return wireBytes;
        }

        public static byte[] DecodeWireState(byte[] wireBytes, out ItemIdentity[] resolvedIdentities)
        {
            resolvedIdentities = null;
            uint token;
            byte[] cleanState;
            if (OtherCarriersBridge.TryExtractWireTokenTrailer(wireBytes, WireMagic, out token, out cleanState))
            {
                WireIdentitySideTable.TryGetBatch(token, out resolvedIdentities);
            }
            return cleanState;
        }

        /// <summary>
        /// The vanilla mannequin state can only carry slot states up to 255 bytes and has no place for a
        /// surviving identity, so those cases must keep the envelope. Everything else is fully described
        /// by <see cref="BuildVanillaMannequinPrefix"/> and must be written without one.
        /// </summary>
        private static bool NeedsIdentityEnvelope(MannequinSnapshot snapshot)
        {
            for (int i = 0; i < MannequinSnapshot.FixedSlotCount; i++)
            {
                Item item = snapshot.SlotItems[i];
                if (item == null)
                {
                    continue;
                }

                if (item.state != null && item.state.Length > byte.MaxValue)
                {
                    return true;
                }

                ItemIdentity identity;
                if (ItemIdentityTable.TryGet(item, out identity) && OtherCarriersBridge.CarriesIdentity(identity))
                {
                    return true;
                }
            }

            return false;
        }

        private static byte[] BuildVanillaMannequinPrefix(MannequinSnapshot snapshot)
        {
            lock (BlockSync)
            {
                Block block = new Block();
                block.writeUInt64(snapshot.OwnerSteamId);
                block.writeUInt64(snapshot.GroupSteamId);
                for (int i = 0; i < MannequinSnapshot.FixedSlotCount; i++)
                {
                    block.writeInt32(snapshot.VisualIds[i]);
                }

                for (int i = 0; i < MannequinSnapshot.FixedSlotCount; i++)
                {
                    Item item = snapshot.SlotItems[i];
                    block.writeUInt16(item != null ? item.id : (ushort)0);
                    block.writeByte(item != null ? item.quality : (byte)100);
                }

                for (int i = 0; i < MannequinSnapshot.FixedSlotCount; i++)
                {
                    Item item = snapshot.SlotItems[i];
                    byte[] rawState = item != null && item.state != null ? item.state : new byte[0];
                    // Vanilla Block.writeByteArray uses 1-byte conv.u1 prefix; emit safe empty array if oversized
                    // (full state + identity lives in the appended UBCR envelope).
                    block.writeByteArray(rawState.Length <= byte.MaxValue ? rawState : new byte[0]);
                }

                block.writeByte(snapshot.PoseComp);

                int size;
                byte[] buf = block.getBytes(out size);
                return OtherCarriersBridge.CopySlice(buf, 0, size);
            }
        }

        private static byte[] StripUbcrTailIfPresent(byte[] stateBytes)
        {
            if (stateBytes == null || stateBytes.Length < 14)
            {
                return OtherCarriersBridge.CopyBytes(stateBytes);
            }

            // Scan from vanilla read offset to remove trailing UBCR before 255-byte network check.
            try
            {
                Block block = new Block(stateBytes);
                block.readUInt64();
                block.readUInt64();
                for (int i = 0; i < MannequinSnapshot.FixedSlotCount; i++) block.readInt32();
                for (int i = 0; i < MannequinSnapshot.FixedSlotCount; i++) { block.readUInt16(); block.readByte(); }
                for (int i = 0; i < MannequinSnapshot.FixedSlotCount; i++) block.readByteArray();
                block.readByte();
                if (block.step < stateBytes.Length
                    && block.step + 4 <= stateBytes.Length
                    && stateBytes[block.step] == (byte)'U'
                    && stateBytes[block.step + 1] == (byte)'B'
                    && stateBytes[block.step + 2] == (byte)'C'
                    && stateBytes[block.step + 3] == (byte)'R')
                {
                    return OtherCarriersBridge.CopySlice(stateBytes, 0, block.step);
                }
            }
            catch (Exception)
            {
            }

            return OtherCarriersBridge.CopyBytes(stateBytes);
        }

        private static void RecordState(object stateKey, bool safe, string reason, byte[] rawEnvelope)
        {
            if (stateKey == null) return;
            CarrierOverwriteState st = States.GetOrCreateValue(stateKey);
            st.CanSafelyOverwriteOriginal = safe;
            st.UnsafeReason = reason ?? string.Empty;
            st.PreservedRawEnvelope = rawEnvelope ?? new byte[0];
        }
    }

    // =========================================================================
    // 4. Display Barricade Network Wire Adapter (<=255B dual cap per docs/04 §7.2)
    // =========================================================================

    internal static class DisplayWireCodec
    {
        private const int SendMultipleDisplayFixedBytes = 27; // 16 + 2 + 1 + 1 + 4 + 1 + 1 + 1 (carrier-map.md §8)
        private static readonly byte[] WireMagic = new byte[] { (byte)'U', (byte)'B', (byte)'D', (byte)'K' };

        public static byte[] EncodeWireItemState(
            Item displayItem,
            int tagsByteLength,
            int propsByteLength,
            bool forSendMultipleBarricades)
        {
            if (displayItem == null)
            {
                return new byte[0];
            }

            byte[] rawState = displayItem.state ?? new byte[0];
            ItemIdentity identity;
            if (!ItemIdentityTable.TryGet(displayItem, out identity))
            {
                return OtherCarriersBridge.CopyBytes(rawState);
            }

            uint token = WireIdentitySideTable.RegisterSingle(identity);
            int maxAllowedItemState = forSendMultipleBarricades
                ? Math.Max(0, OtherCarriersBridge.WireMaxBytePrefix - SendMultipleDisplayFixedBytes - Math.Max(0, tagsByteLength) - Math.Max(0, propsByteLength))
                : OtherCarriersBridge.WireMaxBytePrefix;

            byte[] wireState;
            OtherCarriersBridge.TryAppendWireTokenTrailer(
                rawState,
                WireMagic,
                token,
                maxAllowedItemState,
                out wireState);
            return wireState;
        }

        public static Item RestoreWireDisplayItem(
            ushort itemId,
            byte quality,
            byte[] wireState,
            out ItemIdentity resolvedIdentity)
        {
            resolvedIdentity = null;
            uint token;
            byte[] cleanState;
            bool hasToken = OtherCarriersBridge.TryExtractWireTokenTrailer(wireState, WireMagic, out token, out cleanState);

            Item item = new Item(itemId, 0, quality, cleanState);
            if (hasToken && WireIdentitySideTable.TryGetSingle(token, out resolvedIdentity) && resolvedIdentity != null)
            {
                resolvedIdentity = ItemIdentityTable.Stamp(item, resolvedIdentity);
            }
            else
            {
                resolvedIdentity = null;
            }

            return item;
        }
    }

    // =========================================================================
    // 5. Dropped Item Wire + InstanceID Bridge (<=255B NetPak cap)
    // =========================================================================

    internal static class DroppedItemCarrierBridge
    {
        private static readonly byte[] WireMagic = new byte[] { (byte)'U', (byte)'B', (byte)'D', (byte)'I' };

        public static byte[] EncodeDropWireState(uint instanceId, Item item)
        {
            if (item == null)
            {
                return new byte[0];
            }

            byte[] rawState = item.state ?? new byte[0];
            ItemIdentity identity;
            if (!ItemIdentityTable.TryGet(item, out identity)
                || identity == null
                || (!identity.Stamped && !identity.HasPreservedDetails))
            {
                return OtherCarriersBridge.CopyBytes(rawState);
            }

            WireIdentitySideTable.RegisterDroppedInstance(instanceId, identity);
            uint token = WireIdentitySideTable.RegisterSingle(identity);

            byte[] wireState;
            OtherCarriersBridge.TryAppendWireTokenTrailer(
                rawState,
                WireMagic,
                token,
                OtherCarriersBridge.WireMaxBytePrefix,
                out wireState);
            return wireState;
        }

        public static Item RestoreReceivedDroppedItem(
            uint instanceId,
            ushort itemId,
            byte amount,
            byte quality,
            byte[] wireState,
            out ItemIdentity resolvedIdentity)
        {
            resolvedIdentity = null;
            uint token;
            byte[] cleanState;
            bool hasToken = OtherCarriersBridge.TryExtractWireTokenTrailer(wireState, WireMagic, out token, out cleanState);

            Item item = new Item(itemId, amount, quality, cleanState);

            ItemIdentity found = null;
            if (hasToken)
            {
                WireIdentitySideTable.TryGetSingle(token, out found);
            }
            if (found == null && instanceId != 0)
            {
                WireIdentitySideTable.TryGetDroppedInstance(instanceId, out found);
            }

            if (found != null)
            {
                resolvedIdentity = ItemIdentityTable.Stamp(item, found);
            }

            return item;
        }
    }
}
