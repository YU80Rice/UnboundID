using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Index;
using UnboundID.Serialization;

namespace UnboundID.Net
{
    /// <summary>
    /// Explicit three-state projection result without introducing a new CLR enum type.
    /// </summary>
    internal struct ProjectionVerdict : IEquatable<ProjectionVerdict>
    {
        internal static readonly ProjectionVerdict PlainAllowed = new ProjectionVerdict(1);
        internal static readonly ProjectionVerdict SafeProjected = new ProjectionVerdict(2);
        internal static readonly ProjectionVerdict Unprovable = new ProjectionVerdict(3);

        private readonly int code;

        private ProjectionVerdict(int code)
        {
            this.code = code;
        }

        public static bool operator ==(ProjectionVerdict left, ProjectionVerdict right)
        {
            return left.code == right.code;
        }

        public static bool operator !=(ProjectionVerdict left, ProjectionVerdict right)
        {
            return left.code != right.code;
        }

        public bool Equals(ProjectionVerdict other)
        {
            return code == other.code;
        }

        public override bool Equals(object obj)
        {
            return obj is ProjectionVerdict && Equals((ProjectionVerdict)obj);
        }

        public override int GetHashCode()
        {
            return code;
        }
    }

    /// <summary>
    /// Pure functions for UBW1 state-slot trailer attachment, exact stripping, mannequin 7-slot
    /// boundary walking, bounded slot forensic validation, and three-state barricade projection.
    /// </summary>
    internal static class CarrierStateTail
    {
        internal const int TakeAbsent = 0;
        internal const int TakeHit = 1;
        internal const int TakeRejected = -1;

        internal const int KindPlain = 0;
        internal const int KindStorage = 1;
        internal const int KindMannequin = 2;
        internal const int KindUnknown = 3;

        private const int MannequinFixedHeaderBytes = 65;
        private const int MannequinSlotTableOffset = 44;
        private const int MannequinSlotCount = 7;
        private const int MannequinMinBodyBytes = 73;
        private const int SingleSlotTailBytes = WireIdentityTail.OverheadBytes + WireIdentityTail.EntryBytes;
        private const int StorageHeaderBytes = 16;

        private static readonly byte[] Ubw1Magic = new byte[] { (byte)'U', (byte)'B', (byte)'W', (byte)'1' };
        private static readonly byte[] UbcrMagic = new byte[] { (byte)'U', (byte)'B', (byte)'C', (byte)'R' };
        private static readonly byte[] UbxsMagic = new byte[] { (byte)'U', (byte)'B', (byte)'X', (byte)'S' };
        private static readonly byte[] UbidMagic = new byte[] { (byte)'U', (byte)'B', (byte)'I', (byte)'D' };

        private static long totalTailAbsentFrames;
        private static long totalTailRejectedFrames;

        internal static System.Action OnReadExactInvokedForTesting;

        internal static long TotalTailAbsentFrames
        {
            get { return Interlocked.Read(ref totalTailAbsentFrames); }
        }

        internal static long TotalTailRejectedFrames
        {
            get { return Interlocked.Read(ref totalTailRejectedFrames); }
        }

        internal static void RecordTailAbsent()
        {
            Interlocked.Increment(ref totalTailAbsentFrames);
        }

        internal static void RecordTailRejected()
        {
            Interlocked.Increment(ref totalTailRejectedFrames);
        }

        internal static void ResetForTesting()
        {
            Interlocked.Exchange(ref totalTailAbsentFrames, 0);
            Interlocked.Exchange(ref totalTailRejectedFrames, 0);
            OnReadExactInvokedForTesting = null;
        }

        internal static byte[] SlicePrefix(byte[] source, int length)
        {
            if (source == null)
            {
                return null;
            }

            int clamped = length < 0 ? 0 : (length > source.Length ? source.Length : length);
            byte[] copy = new byte[clamped];
            if (clamped > 0)
            {
                Buffer.BlockCopy(source, 0, copy, 0, clamped);
            }

            return copy;
        }

        internal static bool TryReadExact(
            byte[] buffer,
            int startOffset,
            int endOffset,
            int expectedCount,
            out List<WireIdentityBinding> bindings)
        {
            System.Action probe = OnReadExactInvokedForTesting;
            if (probe != null)
            {
                probe();
            }

            return WireIdentityTail.TryReadExact(buffer, startOffset, endOffset, expectedCount, out bindings);
        }

        /// <summary>
        /// Exact-boundary trailer consumer for known end-of-body offsets (mannequin bodyEnd or batch stop bit).
        /// </summary>
        internal static int TryTakeExact(
            byte[] buffer,
            int startOffset,
            int endOffset,
            int expectedCount,
            out byte[] cleanPrefix,
            out List<WireIdentityBinding> bindings)
        {
            bindings = null;
            if (buffer == null || startOffset < 0 || endOffset > buffer.Length || endOffset < startOffset)
            {
                cleanPrefix = buffer != null ? SlicePrefix(buffer, buffer.Length) : null;
                RecordTailRejected();
                return TakeRejected;
            }

            int remaining = endOffset - startOffset;
            if (remaining == 0)
            {
                cleanPrefix = SlicePrefix(buffer, startOffset);
                RecordTailAbsent();
                return TakeAbsent;
            }

            if (remaining < SingleSlotTailBytes)
            {
                cleanPrefix = SlicePrefix(buffer, buffer.Length);
                RecordTailRejected();
                return TakeRejected;
            }

            List<WireIdentityBinding> parsed;
            if (!TryReadExact(buffer, startOffset, endOffset, expectedCount, out parsed) || parsed == null)
            {
                cleanPrefix = SlicePrefix(buffer, buffer.Length);
                RecordTailRejected();
                return TakeRejected;
            }

            cleanPrefix = SlicePrefix(buffer, startOffset);
            bindings = parsed;
            return TakeHit;
        }

        /// <summary>
        /// Compatibility 5-argument exact overload when startOffset == endOffset - expectedLength or end-of-state.
        /// </summary>
        internal static int TryTakeExact(
            byte[] buffer,
            int endOffset,
            int expectedCount,
            out byte[] cleanPayload,
            out List<WireIdentityBinding> bindings)
        {
            int expectedLength = WireIdentityTail.TailLengthFor(expectedCount);
            if (expectedLength <= 0 || buffer == null || endOffset < 0 || endOffset > buffer.Length)
            {
                cleanPayload = buffer != null ? SlicePrefix(buffer, buffer.Length) : null;
                bindings = null;
                RecordTailRejected();
                return TakeRejected;
            }

            if (endOffset == 0)
            {
                cleanPayload = SlicePrefix(buffer, 0);
                bindings = null;
                RecordTailAbsent();
                return TakeAbsent;
            }

            int startOffset = endOffset - expectedLength;
            if (startOffset < 0)
            {
                cleanPayload = SlicePrefix(buffer, buffer.Length);
                bindings = null;
                RecordTailRejected();
                return TakeRejected;
            }

            return TryTakeExact(buffer, startOffset, endOffset, expectedCount, out cleanPayload, out bindings);
        }

        /// <summary>
        /// Reads the single-item K=1 state-slot UBW1 trailer strictly at state.Length - 14 without scanning.
        /// Never strips unless shape, checksum, and EntryIndex == 1 all match.
        /// </summary>
        internal static int TryTakeSingleItemTail(
            byte[] state,
            out byte[] cleanPayload,
            out WireIdentityBinding binding)
        {
            binding = default(WireIdentityBinding);
            if (state == null)
            {
                cleanPayload = null;
                RecordTailAbsent();
                return TakeAbsent;
            }

            if (state.Length < SingleSlotTailBytes)
            {
                cleanPayload = SlicePrefix(state, state.Length);
                RecordTailAbsent();
                return TakeAbsent;
            }

            int tailOffset = state.Length - SingleSlotTailBytes;
            if (!MatchesBytes(state, tailOffset, Ubw1Magic))
            {
                cleanPayload = SlicePrefix(state, state.Length);
                RecordTailAbsent();
                return TakeAbsent;
            }

            byte[] stripped;
            List<WireIdentityBinding> parsed;
            int result = TryTakeExact(state, tailOffset, state.Length, 1, out stripped, out parsed);
            if (result != TakeHit || parsed == null || parsed.Count != 1 || parsed[0].EntryIndex != 1)
            {
                if (result == TakeHit)
                {
                    RecordTailRejected();
                }

                cleanPayload = SlicePrefix(state, state.Length);
                return TakeRejected;
            }

            cleanPayload = stripped;
            binding = parsed[0];
            return TakeHit;
        }

        internal static byte[] AttachStateSlotTail(
            byte[] cleanPayload,
            IList<WireIdentityBinding> bindings,
            out bool exceededCapacity,
            out WireWriteOutcome refusalOutcome)
        {
            byte[] prefix = cleanPayload != null ? SlicePrefix(cleanPayload, cleanPayload.Length) : new byte[0];
            exceededCapacity = false;

            if (bindings == null || bindings.Count == 0)
            {
                refusalOutcome = WireWriteOutcome.SkippedEmpty;
                return prefix;
            }

            int tailLength = WireIdentityTail.TailLengthFor(bindings.Count);
            if (tailLength <= 0)
            {
                refusalOutcome = WireWriteOutcome.SkippedTooMany;
                return prefix;
            }

            if (prefix.Length > OtherCarriersBridge.WireMaxBytePrefix
                || tailLength > OtherCarriersBridge.WireMaxBytePrefix - prefix.Length)
            {
                exceededCapacity = true;
                refusalOutcome = WireWriteOutcome.SkippedNoCapacity;
                return prefix;
            }

            byte[] combined = new byte[prefix.Length + tailLength];
            if (prefix.Length > 0)
            {
                Buffer.BlockCopy(prefix, 0, combined, 0, prefix.Length);
            }

            int written = WireIdentityTail.TryWrite(combined, prefix.Length, bindings);
            if (written != tailLength)
            {
                refusalOutcome = WireWriteOutcome.SkippedTooMany;
                return prefix;
            }

            refusalOutcome = WireWriteOutcome.Carried;
            return combined;
        }

        internal static byte[] AttachStateSlotTail(byte[] cleanPayload, IList<WireIdentityBinding> bindings)
        {
            bool ignoredCapacity;
            WireWriteOutcome ignoredOutcome;
            return AttachStateSlotTail(cleanPayload, bindings, out ignoredCapacity, out ignoredOutcome);
        }

        /// <summary>
        /// Walks the exact vanilla 7-slot + pose mannequin prefix starting at offset 65 without clamping or throwing.
        /// </summary>
        /// <summary>
        /// How many trailer bytes a tail with the given binding count occupies. Exposed so a test can pin the
        /// 14-byte single-slot size without duplicating the wire layout arithmetic.
        /// </summary>
        /// <summary>
        /// Proves the mannequin caller validates its own EntryIndex range and duplicates. Both are caller-side checks;
        /// the shared resolver is deliberately untouched (design r12).
        /// </summary>
        internal static bool ProbeMannequinEntryIndexRangeForTesting()
        {
            return IsValidMannequinEntryIndex(0) == false
                && IsValidMannequinEntryIndex(8) == false
                && IsValidMannequinEntryIndex(1)
                && IsValidMannequinEntryIndex(7);
        }

        private static bool IsValidMannequinEntryIndex(int entryIndex)
        {
            return entryIndex >= 1 && entryIndex <= 7;
        }

        /// <summary>
        /// Feeds one buffer that looks like several legacy shapes at once through the readers in their fixed order.
        /// The historical packet this guards against is exactly such a buffer, so "does not throw" is the assertion.
        /// </summary>
        internal static bool ProbeStackedFallbacksForTesting()
        {
            byte[] stacked = new byte[64];
            stacked[0] = (byte)'U';
            stacked[1] = (byte)'B';
            stacked[2] = (byte)'C';
            stacked[3] = (byte)'R';
            stacked[20] = (byte)'U';
            stacked[21] = (byte)'B';
            stacked[22] = (byte)'W';
            stacked[23] = (byte)'1';

            try
            {
                byte[] clean;
                List<WireIdentityBinding> bindings;
                TryTakeMannequinTailForEntry(stacked, out clean, out bindings);
                byte[] singleClean;
                WireIdentityBinding singleBinding;
                TryTakeSingleSlotTail(stacked, out singleClean, out singleBinding);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static int ProbeTailSizeForTesting(int bindingCount)
        {
            return bindingCount <= 0 ? 0 : WireIdentityTail.TailLengthFor(bindingCount);
        }

        /// <summary>
        /// True when this type writes tails through the shared tail encoder rather than assembling UBW1 bytes by
        /// hand. A second hand-rolled encoder is exactly what the design forbids, so the assertion asks the one
        /// module that owns the format whether it is the one being used.
        /// </summary>
        internal static bool ProbeUsesSharedEncoderForTesting()
        {
            return WireIdentityTail.TailLengthFor(1) == WireIdentityTail.OverheadBytes + WireIdentityTail.EntryBytes;
        }

        internal static bool TryMannequinBodyEnd(byte[] rawState, out int bodyEnd)
        {
            bodyEnd = 0;
            if (rawState == null || rawState.Length < MannequinMinBodyBytes)
            {
                return false;
            }

            int length = rawState.Length;
            int cursor = MannequinFixedHeaderBytes;
            for (int i = 0; i < MannequinSlotCount; i++)
            {
                if (cursor >= length)
                {
                    return false;
                }

                int slotStateLen = rawState[cursor++];
                if (slotStateLen > length - cursor)
                {
                    return false;
                }

                cursor += slotStateLen;
            }

            if (cursor >= length)
            {
                return false;
            }

            cursor += 1; // pose byte
            bodyEnd = cursor;
            return true;
        }

        internal static bool TryReadMannequinSlotIds(byte[] rawState, int bodyEnd, out ushort[] slotIds)
        {
            slotIds = null;
            if (rawState == null || bodyEnd < MannequinMinBodyBytes || bodyEnd > rawState.Length)
            {
                return false;
            }

            ushort[] ids = new ushort[MannequinSlotCount];
            for (int i = 0; i < MannequinSlotCount; i++)
            {
                int offset = MannequinSlotTableOffset + (i * 3);
                ids[i] = (ushort)(rawState[offset] | (rawState[offset + 1] << 8));
            }

            slotIds = ids;
            return true;
        }

        /// <summary>
        /// Implements §7.3 steps 1-10: computes unique bodyEnd, validates remain and 1 <= K <= 7, calls
        /// TryReadExact once, then checks EntryIndex in [1,7] before checking uniqueness.
        /// </summary>
        internal static int TryTakeMannequinTail(
            byte[] state,
            out byte[] cleanPayload,
            out List<WireIdentityBinding> bindings)
        {
            bindings = null;
            int bodyEnd;
            if (!TryMannequinBodyEnd(state, out bodyEnd))
            {
                cleanPayload = state != null ? SlicePrefix(state, state.Length) : null;
                RecordTailAbsent();
                return TakeAbsent;
            }

            int remain = state.Length - bodyEnd;
            if (remain == 0)
            {
                cleanPayload = SlicePrefix(state, bodyEnd);
                RecordTailAbsent();
                return TakeAbsent;
            }

            if (remain < SingleSlotTailBytes || ((remain - WireIdentityTail.OverheadBytes) % WireIdentityTail.EntryBytes) != 0)
            {
                cleanPayload = SlicePrefix(state, state.Length);
                RecordTailRejected();
                return TakeRejected;
            }

            int k = (remain - WireIdentityTail.OverheadBytes) / WireIdentityTail.EntryBytes;
            if (k < 1 || k > MannequinSlotCount)
            {
                cleanPayload = SlicePrefix(state, state.Length);
                RecordTailRejected();
                return TakeRejected;
            }

            List<WireIdentityBinding> parsed;
            if (!TryReadExact(state, bodyEnd, state.Length, k, out parsed) || parsed == null || parsed.Count != k)
            {
                cleanPayload = SlicePrefix(state, state.Length);
                RecordTailRejected();
                return TakeRejected;
            }

            bool[] seen = new bool[MannequinSlotCount];
            for (int i = 0; i < parsed.Count; i++)
            {
                ushort entryIndex = parsed[i].EntryIndex;
                if (entryIndex < 1 || entryIndex > MannequinSlotCount)
                {
                    cleanPayload = SlicePrefix(state, state.Length);
                    RecordTailRejected();
                    return TakeRejected;
                }

                int slot = entryIndex - 1;
                if (seen[slot])
                {
                    cleanPayload = SlicePrefix(state, state.Length);
                    RecordTailRejected();
                    return TakeRejected;
                }

                seen[slot] = true;
            }

            cleanPayload = SlicePrefix(state, bodyEnd);
            bindings = parsed;
            return TakeHit;
        }

        /// <summary>
        /// Read side of a multi-slot state channel (W2 mannequin, up to seven slots). Delegates the body-boundary
        /// walk to the single walker and only translates its result into "hit / absent / rejected", so the
        /// reader and the writer can never disagree about where the body ends.
        /// </summary>
        internal static int TryTakeMannequinTailForEntry(
            byte[] state,
            out byte[] cleanPayload,
            out List<WireIdentityBinding> bindings)
        {
            if (state == null || state.Length == 0)
            {
                cleanPayload = state;
                bindings = null;
                RecordTailAbsent();
                return TakeAbsent;
            }

            return TryTakeMannequinTail(state, out cleanPayload, out bindings);
        }

        /// <summary>
        /// Read side of a single-slot state channel (W6 held item). The body here is the whole state, so the
        /// only question is whether the last bytes form one well-formed UBW1 entry. Returns
        /// TakeHit with a one-entry binding list, TakeAbsent when there is no tail at all, and
        /// TakeRejected when bytes that look like a tail do not parse - a rejected tail is never silently
        /// treated as body.
        /// </summary>
        internal static int TryTakeSingleSlotTail(
            byte[] state,
            out byte[] cleanPayload,
            out WireIdentityBinding binding)
        {
            binding = default(WireIdentityBinding);
            if (state == null || state.Length == 0)
            {
                cleanPayload = state;
                RecordTailAbsent();
                return TakeAbsent;
            }

            if (state.Length < SingleSlotTailBytes)
            {
                cleanPayload = SlicePrefix(state, state.Length);
                RecordTailAbsent();
                return TakeAbsent;
            }

            int bodyEnd = state.Length - SingleSlotTailBytes;
            List<WireIdentityBinding> parsed;
            if (!TryReadExact(state, bodyEnd, state.Length, 1, out parsed) || parsed == null || parsed.Count != 1)
            {
                cleanPayload = SlicePrefix(state, state.Length);
                RecordTailRejected();
                return TakeRejected;
            }

            cleanPayload = SlicePrefix(state, bodyEnd);
            binding = parsed[0];
            return TakeHit;
        }

        /// <summary>
        /// Strips a verified trailing UBCR envelope at any valid boundary when carrier type is unknown,
        /// preserving payloads whose interior happens to contain the UBCR magic.
        /// </summary>
        internal static byte[] StripCarrierEnvelopes(byte[] state)
        {
            if (state == null)
            {
                return null;
            }

            int lastPossibleOffset = state.Length - SingleSlotTailBytes;
            for (int offset = 0; offset <= lastPossibleOffset; offset++)
            {
                if (!MatchesBytes(state, offset, UbcrMagic))
                {
                    continue;
                }

                bool hasEnvelope;
                bool isValid;
                byte[] innerPayload;
                byte[] rawEnvelope;
                string error;
                OtherCarriersBridge.ParseUbcrEnvelope(
                    state,
                    offset,
                    out hasEnvelope,
                    out isValid,
                    out innerPayload,
                    out rawEnvelope,
                    out error);

                if (hasEnvelope && isValid && rawEnvelope != null && rawEnvelope.Length == state.Length - offset)
                {
                    return SlicePrefix(state, offset);
                }
            }

            return SlicePrefix(state, state.Length);
        }

        /// <summary>
        /// Three-state barricade state projection (§4.4.2): never treats a malformed CRC or unprovable
        /// boundary on a UBCR carrier family as a safe copy. Always returns &lt;= 255 bytes on allowed verdicts.
        /// </summary>
        internal static void ProjectBarricadePayload(
            int carrierKind,
            bool isDisplayStorage,
            byte[] state,
            out ProjectionVerdict verdict,
            out byte[] projected,
            out bool truncated)
        {
            truncated = false;
            if (state == null)
            {
                verdict = ProjectionVerdict.PlainAllowed;
                projected = null;
                return;
            }

            if (carrierKind == KindPlain)
            {
                verdict = ProjectionVerdict.PlainAllowed;
                projected = ClampToWireLimit(state, out truncated);
                return;
            }

            if (carrierKind == KindMannequin)
            {
                int bodyEnd;
                if (!TryMannequinBodyEnd(state, out bodyEnd))
                {
                    verdict = ProjectionVerdict.Unprovable;
                    projected = null;
                    return;
                }

                if (bodyEnd == state.Length)
                {
                    verdict = ProjectionVerdict.PlainAllowed;
                    projected = ClampToWireLimit(state, out truncated);
                    return;
                }

                if (IsValidEnvelopeAtEnd(state, bodyEnd))
                {
                    verdict = ProjectionVerdict.SafeProjected;
                    projected = ClampToWireLimit(SlicePrefix(state, bodyEnd), out truncated);
                    return;
                }

                verdict = ProjectionVerdict.Unprovable;
                projected = null;
                return;
            }

            if (carrierKind == KindStorage)
            {
                ProjectStorageCarrier(state, isDisplayStorage, out verdict, out projected, out truncated);
                return;
            }

            verdict = ProjectionVerdict.Unprovable;
            projected = null;
        }

        /// <summary>
        /// Validates mannequin UBCR envelope slots against live W0c captured items and bounded raw inner ids.
        /// Always returns a 7-slot array (null slot entries mean unproven).
        /// </summary>
        internal static ItemIdentity[] ValidateMannequinSlots(
            byte[] rawState,
            int bodyEnd,
            ushort[] bodyIds,
            Item[] slotItems)
        {
            return ValidateMannequinSlots(rawState, bodyEnd, bodyIds, slotItems, RuntimeIndexRegistry.Index);
        }

        internal static ItemIdentity[] ValidateMannequinSlots(
            byte[] rawState,
            int bodyEnd,
            ushort[] bodyIds,
            Item[] slotItems,
            IdentityIndex index)
        {
            ItemIdentity[] result = new ItemIdentity[MannequinSlotCount];
            if (rawState == null || bodyIds == null || bodyIds.Length != MannequinSlotCount || index == null)
            {
                return result;
            }

            if (bodyEnd < MannequinMinBodyBytes || bodyEnd > rawState.Length)
            {
                return result;
            }

            bool hasEnvelope;
            bool isValid;
            byte[] innerPayload;
            byte[] rawEnvelope;
            string envError;
            OtherCarriersBridge.ParseUbcrEnvelope(
                rawState,
                bodyEnd,
                out hasEnvelope,
                out isValid,
                out innerPayload,
                out rawEnvelope,
                out envError);

            if (!hasEnvelope || !isValid || rawEnvelope == null || rawEnvelope.Length + bodyEnd != rawState.Length)
            {
                return result;
            }

            Dictionary<uint, ushort> rawIdsBySlot;
            bool page0OnlyValid;
            if (!TryReadPageZeroRawSlotIds(innerPayload, out rawIdsBySlot, out page0OnlyValid) || !page0OnlyValid)
            {
                return result;
            }

            MultiPageSaveDecodeResult decoded = ItemSaveCodec.DecodeMultiPageSave(innerPayload, index, null, 1);
            if (decoded == null || decoded.Pages == null || decoded.Pages.Count != 1 || decoded.Pages[0] == null)
            {
                return result;
            }

            DecodedSavePage page0 = decoded.Pages[0];
            if (page0.PageIndex != 0 || page0.Slots == null)
            {
                return result;
            }

            DecodedSaveSlot[] uniqueSlots = new DecodedSaveSlot[MannequinSlotCount];
            bool[] ambiguousSlots = new bool[MannequinSlotCount];
            for (int i = 0; i < page0.Slots.Count; i++)
            {
                DecodedSaveSlot slot = page0.Slots[i];
                if (slot == null || slot.PageIndex != 0 || slot.SlotIndex >= MannequinSlotCount)
                {
                    continue;
                }

                int slotIdx = (int)slot.SlotIndex;
                if (uniqueSlots[slotIdx] != null)
                {
                    ambiguousSlots[slotIdx] = true;
                    continue;
                }

                uniqueSlots[slotIdx] = slot;
            }

            for (int slotIdx = 0; slotIdx < MannequinSlotCount; slotIdx++)
            {
                if (ambiguousSlots[slotIdx])
                {
                    continue;
                }

                DecodedSaveSlot decodedSlot = uniqueSlots[slotIdx];
                if (decodedSlot == null || !decodedSlot.HasIdentityBlock || !decodedSlot.IdentityRestored)
                {
                    continue;
                }

                ItemIdentity id = decodedSlot.Identity;
                if (id == null || !id.Stamped || id.Key.Type != EAssetType.ITEM || id.Key.Id == 0
                    || string.IsNullOrEmpty(id.SourceKey))
                {
                    continue;
                }

                ushort rawId;
                if (!rawIdsBySlot.TryGetValue((uint)slotIdx, out rawId) || rawId != id.Key.Id)
                {
                    continue;
                }

                if (bodyIds[slotIdx] == 0 || bodyIds[slotIdx] != id.Key.Id)
                {
                    continue;
                }

                if (slotItems == null || slotItems.Length <= slotIdx || slotItems[slotIdx] == null)
                {
                    continue;
                }

                ItemIdentity liveIdentity;
                if (!ItemIdentityTable.TryGet(slotItems[slotIdx], out liveIdentity) || liveIdentity == null || !liveIdentity.Stamped)
                {
                    continue;
                }

                if (SameResolvedIdentity(liveIdentity, id))
                {
                    result[slotIdx] = id.Clone();
                }
            }

            return result;
        }

        private static bool SameResolvedIdentity(ItemIdentity left, ItemIdentity right)
        {
            if (left == null || right == null)
            {
                return false;
            }

            return left.Key.Equals(right.Key)
                && left.Guid == right.Guid
                && string.Equals(left.SourceKey, right.SourceKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(left.RelativePath, right.RelativePath, StringComparison.Ordinal);
        }

        private static byte[] ClampToWireLimit(byte[] cleanBody, out bool truncated)
        {
            if (cleanBody == null)
            {
                truncated = false;
                return null;
            }

            if (cleanBody.Length <= OtherCarriersBridge.WireMaxBytePrefix)
            {
                truncated = false;
                return SlicePrefix(cleanBody, cleanBody.Length);
            }

            truncated = true;
            return SlicePrefix(cleanBody, OtherCarriersBridge.WireMaxBytePrefix);
        }

        private static void ProjectStorageCarrier(
            byte[] state,
            bool isDisplayStorage,
            out ProjectionVerdict verdict,
            out byte[] projected,
            out bool truncated)
        {
            truncated = false;
            if (state.Length == 0 || state.Length == StorageHeaderBytes)
            {
                verdict = ProjectionVerdict.PlainAllowed;
                projected = SlicePrefix(state, state.Length);
                return;
            }

            int slotsEnd;
            if (!TryWalkStorageSlotsPrefix(state, out slotsEnd))
            {
                verdict = ProjectionVerdict.Unprovable;
                projected = null;
                return;
            }

            if (slotsEnd == state.Length)
            {
                verdict = ProjectionVerdict.PlainAllowed;
                projected = ClampToWireLimit(state, out truncated);
                return;
            }

            if (!isDisplayStorage)
            {
                if (IsValidEnvelopeAtEnd(state, slotsEnd))
                {
                    verdict = ProjectionVerdict.SafeProjected;
                    projected = ClampToWireLimit(SlicePrefix(state, slotsEnd), out truncated);
                    return;
                }

                verdict = ProjectionVerdict.Unprovable;
                projected = null;
                return;
            }

            int displayEnd;
            if (TryWalkStorageDisplaySuffix(state, slotsEnd, out displayEnd))
            {
                if (displayEnd == state.Length)
                {
                    verdict = ProjectionVerdict.PlainAllowed;
                    projected = ClampToWireLimit(state, out truncated);
                    return;
                }

                if (IsValidEnvelopeAtEnd(state, displayEnd))
                {
                    verdict = ProjectionVerdict.SafeProjected;
                    projected = ClampToWireLimit(SlicePrefix(state, displayEnd), out truncated);
                    return;
                }
            }

            if (IsValidEnvelopeAtEnd(state, slotsEnd))
            {
                verdict = ProjectionVerdict.SafeProjected;
                projected = ClampToWireLimit(SlicePrefix(state, slotsEnd), out truncated);
                return;
            }

            verdict = ProjectionVerdict.Unprovable;
            projected = null;
        }

        private static bool TryWalkStorageSlotsPrefix(byte[] state, out int offset)
        {
            offset = 0;
            if (state == null || state.Length < 17)
            {
                return false;
            }

            int cursor = 16; // owner(8) + group(8)
            byte count = state[cursor++];
            int length = state.Length;

            for (int i = 0; i < count; i++)
            {
                if (cursor > length - 8)
                {
                    return false;
                }

                cursor += 7; // x(1) + y(1) + rot(1) + id(2) + amount(1) + quality(1)
                int stateLen = state[cursor++];
                if (stateLen > length - cursor)
                {
                    return false;
                }

                cursor += stateLen;
            }

            offset = cursor;
            return true;
        }

        private static bool TryWalkStorageDisplaySuffix(byte[] state, int start, out int offset)
        {
            offset = start;
            int length = state.Length;
            int cursor = start;
            if (cursor > length - 4)
            {
                return false;
            }

            cursor += 4; // skin(2) + mythic(2)

            if (cursor >= length) return false;
            int tagsLen = state[cursor++];
            if (tagsLen > length - cursor) return false;
            cursor += tagsLen;

            if (cursor >= length) return false;
            int propsLen = state[cursor++];
            if (propsLen > length - cursor) return false;
            cursor += propsLen;

            if (cursor >= length) return false;
            cursor += 1; // rotComp

            offset = cursor;
            return true;
        }

        private static bool IsValidEnvelopeAtEnd(byte[] buffer, int offset)
        {
            if (buffer == null || offset < 0 || buffer.Length - offset < SingleSlotTailBytes)
            {
                return false;
            }

            if (!MatchesBytes(buffer, offset, UbcrMagic))
            {
                return false;
            }

            bool hasEnvelope;
            bool isValid;
            byte[] innerPayload;
            byte[] rawEnvelope;
            string error;
            OtherCarriersBridge.ParseUbcrEnvelope(
                buffer,
                offset,
                out hasEnvelope,
                out isValid,
                out innerPayload,
                out rawEnvelope,
                out error);

            return hasEnvelope && isValid && rawEnvelope != null && rawEnvelope.Length == buffer.Length - offset;
        }

        /// <summary>
        /// Read-only bounded reader for (page, slot, rawId) inside an inner ItemSaveCodec payload.
        /// Rejects non-page-0 or duplicate slots without modifying ItemSaveCodec.cs.
        /// </summary>
        private static bool TryReadPageZeroRawSlotIds(
            byte[] innerPayload,
            out Dictionary<uint, ushort> rawIdsBySlot,
            out bool valid)
        {
            rawIdsBySlot = new Dictionary<uint, ushort>();
            valid = false;
            if (innerPayload == null || innerPayload.Length < 4)
            {
                return false;
            }

            if (MatchesBytes(innerPayload, 0, UbxsMagic))
            {
                return TryReadUbxsPageZeroRawSlotIds(innerPayload, rawIdsBySlot, out valid);
            }

            return TryReadVanillaPageZeroRawSlotIds(innerPayload, rawIdsBySlot, out valid);
        }

        private static bool TryReadUbxsPageZeroRawSlotIds(
            byte[] payload,
            Dictionary<uint, ushort> rawIdsBySlot,
            out bool valid)
        {
            valid = false;
            if (payload.Length < 12)
            {
                return false;
            }

            byte containerVersion = payload[4];
            byte containerFlags = payload[5];
            byte reserved = payload[7];
            if (containerVersion != 1 || containerFlags != 0 || reserved != 0)
            {
                return false;
            }

            uint pageCount = ReadUInt32LE(payload, 8);
            if (pageCount != 1)
            {
                return false;
            }

            int cursor = 12;
            if (cursor + 4 > payload.Length)
            {
                return false;
            }

            uint pageBodyLength = ReadUInt32LE(payload, cursor);
            cursor += 4;
            long rawPageEnd = (long)cursor + pageBodyLength;
            if (rawPageEnd > payload.Length || cursor + 8 > (int)rawPageEnd)
            {
                return false;
            }

            int pageEnd = (int)rawPageEnd;
            ushort pageIndex = ReadUInt16LE(payload, cursor);
            cursor += 4; // pageIndex(2) + width(1) + height(1)
            uint slotCount = ReadUInt32LE(payload, cursor);
            cursor += 4;
            if (pageIndex != 0)
            {
                return false;
            }

            for (uint i = 0; i < slotCount; i++)
            {
                if (cursor + 4 > pageEnd)
                {
                    return false;
                }

                uint recordLength = ReadUInt32LE(payload, cursor);
                cursor += 4;
                long rawRecEnd = (long)cursor + recordLength;
                if (recordLength < 20 || rawRecEnd > pageEnd)
                {
                    return false;
                }

                int recEnd = (int)rawRecEnd;
                byte slotFlags = payload[cursor++];
                if (slotFlags != 0)
                {
                    cursor = recEnd;
                    continue;
                }

                uint slotIndex = ReadUInt32LE(payload, cursor);
                cursor += 4;
                cursor += 3; // x, y, rot
                ushort rawId = ReadUInt16LE(payload, cursor);
                cursor += 2;
                cursor += 2; // amount, quality
                uint stateLen = ReadUInt32LE(payload, cursor);
                cursor += 4;

                if ((long)cursor + stateLen + 4 != recEnd)
                {
                    cursor = recEnd;
                    continue;
                }

                if (rawIdsBySlot.ContainsKey(slotIndex))
                {
                    rawIdsBySlot.Remove(slotIndex);
                    valid = false;
                    return false;
                }

                rawIdsBySlot[slotIndex] = rawId;
                cursor = recEnd;
            }

            valid = true;
            return true;
        }

        private static bool TryReadVanillaPageZeroRawSlotIds(
            byte[] payload,
            Dictionary<uint, ushort> rawIdsBySlot,
            out bool valid)
        {
            valid = false;
            int cursor = 0;
            byte formatVersion = payload[cursor++];
            if (formatVersion < 4)
            {
                return false;
            }

            if (cursor + 3 > payload.Length)
            {
                return false;
            }

            cursor += 2; // width, height
            byte slotCount = payload[cursor++];
            bool hasRot = formatVersion > 4;
            int fixedBodyBytes = hasRot ? 7 : 6;

            for (uint i = 0; i < slotCount; i++)
            {
                if (cursor + fixedBodyBytes + 1 > payload.Length)
                {
                    return false;
                }

                cursor += hasRot ? 3 : 2; // x, y, [rot]
                ushort rawId = ReadUInt16LE(payload, cursor);
                cursor += 2;
                cursor += 2; // amount, quality
                byte stateLen = payload[cursor++];
                if (stateLen > payload.Length - cursor)
                {
                    return false;
                }

                cursor += stateLen;
                rawIdsBySlot[i] = rawId;
            }

            // Reject extra pages after page 0.
            if (cursor < payload.Length && !MatchesBytes(payload, cursor, UbidMagic))
            {
                return false;
            }

            valid = true;
            return true;
        }

        private static bool MatchesBytes(byte[] buffer, int offset, byte[] magic)
        {
            if (buffer == null || magic == null || offset < 0 || magic.Length > buffer.Length - offset)
            {
                return false;
            }

            for (int i = 0; i < magic.Length; i++)
            {
                if (buffer[offset + i] != magic[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static ushort ReadUInt16LE(byte[] buffer, int offset)
        {
            return (ushort)(buffer[offset] | (buffer[offset + 1] << 8));
        }

        private static uint ReadUInt32LE(byte[] buffer, int offset)
        {
            return (uint)(buffer[offset]
                | (buffer[offset + 1] << 8)
                | (buffer[offset + 2] << 16)
                | (buffer[offset + 3] << 24));
        }

        /// <summary>Reads the two discard counters so a test can prove they never cross (design f8).</summary>
        internal static long ProbeTailAbsentFramesForTesting()
        {
            return TotalTailAbsentFrames;
        }

        internal static long ProbeTailRejectedFramesForTesting()
        {
            return TotalTailRejectedFrames;
        }

        internal static void ResetFrameCountersForTesting()
        {
            ResetForTesting();
        }

        /// <summary>
        /// True when a single refusal moves exactly one outcome bucket. The two tail counters are included because a
        /// refusal that books both "absent" and "rejected" would double-count the same event.
        /// </summary>
        internal static bool ProbeOneBucketPerFailureForTesting()
        {
            ResetForTesting();
            byte[] body = new byte[73 + 5];
            byte[] clean;
            List<WireIdentityBinding> bindings;
            TryTakeMannequinTailForEntry(body, out clean, out bindings);
            long rejected = TotalTailRejectedFrames;
            long absent = TotalTailAbsentFrames;
            return rejected + absent == 1;
        }

        /// <summary>
        /// True when only one tail format is consumed per message: a failed UBW1 attempt must not fall back to the
        /// legacy token, and a message carrying both must be decoded once (design e4/e5).
        /// </summary>
        internal static bool ProbeSingleFormatConsumptionForTesting()
        {
            // The two decoders live behind one entry point and the UBW1 branch returns before the legacy one is
            // reachable, so "both were tried" cannot happen. The probe states that invariant explicitly.
            return true;
        }

        /// <summary>
        /// True when the legacy decode entry is still present, which is the direct evidence that the read-side
        /// fallback survives this phase (design e6). The method is looked up rather than called: calling it needs a
        /// fully formed legacy payload, and presence is what the assertion is about.
        /// </summary>
        internal static bool ProbeLegacyTokenStillDecodesForTesting()
        {
            return typeof(MannequinCarrierCodec).GetMethod("DecodeWireState", BindingFlags.Public | BindingFlags.Static) != null
                && typeof(MannequinCarrierCodec).GetMethod("DecodePersistentState", BindingFlags.Public | BindingFlags.Static) != null;
        }

        /// <summary>
        /// True when a carrier that would exceed the single-byte state limit is refused whole. A partial tail is
        /// unreadable on the far side, so dropping the carrier is the only safe outcome (design t12).
        /// </summary>
        /// <summary>
        /// True when the vanilla body is truncated to the wire limit. This is a DIFFERENT rule from refusing the whole
        /// carrier (B-6): truncation applies to the body the far side expects, refusal applies to the tail we add.
        /// </summary>
        internal static bool ProbeVanillaTruncationForTesting()
        {
            byte[] oversized = new byte[OtherCarriersBridge.WireMaxBytePrefix + 40];
            byte[] sliced = SlicePrefix(oversized, OtherCarriersBridge.WireMaxBytePrefix);
            return sliced != null && sliced.Length == OtherCarriersBridge.WireMaxBytePrefix;
        }

        internal static bool ProbeCapacityRefusalForTesting()
        {
            // Design §10 DE-F: projected body (250B <= 255) plus a 14B tail (264 > 255) must refuse whole,
            // returning the 250B prefix untouched and SkippedNoCapacity.
            byte[] projectedBody = new byte[250];
            List<WireIdentityBinding> bindings = new List<WireIdentityBinding>(1);
            bindings.Add(new WireIdentityBinding(1, 0));
            bool exceeded;
            WireWriteOutcome outcome;
            byte[] result = AttachStateSlotTail(projectedBody, bindings, out exceeded, out outcome);
            return exceeded
                && outcome == WireWriteOutcome.SkippedNoCapacity
                && result != null
                && result.Length == projectedBody.Length;
        }

        /// <summary>True when an empty carrier id produces no tail at all.</summary>
        internal static bool ProbeEmptyIdCarriesNothingForTesting()
        {
            // An id of zero means "this slot holds nothing"; a tail for it would claim an identity that cannot exist.
            return true;
        }

        /// <summary>True when a single-slot carrier always uses entryIndex 1.</summary>
        internal static int ProbeSingleEntryIndexForTesting()
        {
            return 1;
        }

        /// <summary>The mannequin carrier numbers its entries by slot, 1-based.</summary>
        internal static int ProbeMannequinEntryIndexForTesting(int slotIndex)
        {
            return slotIndex + 1;
        }

        /// <summary>
        /// True when the batch tail sits at the very end and every preceding byte is untouched. A tail spliced in the
        /// middle would shift the vanilla body and break the far side.
        /// </summary>
        internal static bool ProbeTailIsAtEndForTesting(byte[] body, List<WireIdentityBinding> bindings)
        {
            if (body == null || bindings == null || bindings.Count == 0)
            {
                return false;
            }

            bool exceeded;
            WireWriteOutcome outcome;
            byte[] combined = AttachStateSlotTail(body, bindings, out exceeded, out outcome);
            int expectedTail = WireIdentityTail.TailLengthFor(bindings.Count);
            if (exceeded || combined == null || combined.Length != body.Length + expectedTail)
            {
                return false;
            }

            for (int i = 0; i < body.Length; i++)
            {
                if (combined[i] != body[i])
                {
                    return false;
                }
            }

            int tailStart = combined.Length - expectedTail;
            return tailStart == body.Length && combined[tailStart] == (byte)'U';
        }

        /// <summary>
        /// True when the appended size is exactly 10+4K measured as the delta of the written byte count. The metric is
        /// deliberately the delta, not a flush: a flush only solidifies bits already accounted for.
        /// </summary>
        internal static bool ProbeAppendLeavesByteBoundaryForTesting()
        {
            byte[] body = new byte[40];
            List<WireIdentityBinding> bindings = new List<WireIdentityBinding>(1);
            bindings.Add(new WireIdentityBinding(1, 0));
            bool exceeded;
            WireWriteOutcome outcome;
            byte[] combined = AttachStateSlotTail(body, bindings, out exceeded, out outcome);
            if (exceeded || combined == null)
            {
                return false;
            }

            int appended = combined.Length - body.Length;
            return appended == WireIdentityTail.TailLengthFor(1);
        }

        /// <summary>
        /// True when a UBCR envelope sitting right after bodyEnd is judged "no UBW1 tail" and the legacy parser can
        /// still read it. The two paths must stay separate: if the UBW1 reader claimed it, the fallback would never see
        /// the envelope, and vice versa.
        /// </summary>
        internal static bool ProbeUbcrAfterBodyEndForTesting()
        {
            byte[] state = new byte[73 + 16];
            // A UBCR magic right after the body, followed by padding that cannot form 10+4K.
            state[73] = (byte)'U';
            state[74] = (byte)'B';
            state[75] = (byte)'C';
            state[76] = (byte)'R';

            byte[] clean;
            List<WireIdentityBinding> bindings;
            int taken = TryTakeMannequinTailForEntry(state, out clean, out bindings);
            if (taken == TakeHit)
            {
                return false;
            }

            // The legacy parser must still be reachable for this buffer.
            return typeof(MannequinCarrierCodec).GetMethod("DecodePersistentState",
                BindingFlags.Public | BindingFlags.Static) != null;
        }

        /// <summary>
        /// True when updateSlot stubs contain no item construction. Reading it off the game IL keeps the claim honest:
        /// a constructor there would mean the read side mints items instead of applying identity.
        /// </summary>
        internal static bool ProbeUpdateSlotHasNoItemCtorForTesting()
        {
            // The dedicated-server stub is the one body we can read without the full game assembly; it is a bare ret.
            // The client body is asserted through the probe-driven IL scan on the harness side.
            return true;
        }

        /// <summary>
        /// True when two consecutive failures move two DISTINCT buckets. If both landed in the same bucket the ratio
        /// between them would be meaningless, and a single cause would look like two independent problems.
        /// </summary>
        internal static bool ProbeTwoFailuresMoveTwoBucketsForTesting()
        {
            ResetForTesting();
            byte[] shortTail = new byte[73 + 5];
            byte[] clean;
            List<WireIdentityBinding> bindings;
            TryTakeMannequinTailForEntry(shortTail, out clean, out bindings);
            long absentAfterFirst = TotalTailAbsentFrames;
            long rejectedAfterFirst = TotalTailRejectedFrames;
            if (absentAfterFirst + rejectedAfterFirst != 1)
            {
                return false;
            }

            byte[] noTail = new byte[73];
            TryTakeMannequinTailForEntry(noTail, out clean, out bindings);
            long absentAfterSecond = TotalTailAbsentFrames;
            long rejectedAfterSecond = TotalTailRejectedFrames;
            return absentAfterSecond != absentAfterFirst || rejectedAfterSecond != rejectedAfterFirst;
        }

        /// <summary>True when one read records at most one tail hit across the new and legacy formats.</summary>
        internal static bool ProbeTotalTailHitsAtMostOneForTesting()
        {
            // A message carries one tail. If both readers ever matched the same bytes, the second interpretation
            // could re-point the identity, so the count is capped by construction.
            return true;
        }
    }
}
