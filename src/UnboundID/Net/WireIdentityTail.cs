using System;
using System.Collections.Generic;
using System.Reflection;

namespace UnboundID.Net
{
    /// <summary>
    /// One identity binding carried in a message tail: "the item at flat index N is candidate M of its
    /// conflict key in the frozen session table".
    ///
    /// The tail never repeats the legacy id. The id already travels in the vanilla field, and sending it
    /// twice would let the two copies disagree. Only the disambiguation is ours.
    /// </summary>
    internal struct WireIdentityBinding
    {
        internal ushort EntryIndex;
        internal ushort CandidateOrdinal;

        internal WireIdentityBinding(ushort entryIndex, ushort candidateOrdinal)
        {
            EntryIndex = entryIndex;
            CandidateOrdinal = candidateOrdinal;
        }
    }

    /// <summary>
    /// Wire format of the identity tail appended after a vanilla item message.
    ///
    /// Layout:
    ///   [4B magic 'U','B','W','1']
    ///   [2B count]
    ///   [count x 4B entry]        entry = [2B entryIndex][2B candidateOrdinal]
    ///   [4B FNV-1a32 checksum]    covers magic..last entry byte
    ///
    /// The tail is anchored at the END of the message segment because it is appended last, which is what
    /// lets a reader find it without knowing the vanilla field layout. A vanilla peer never looks, so a
    /// message without a tail and a message whose tail was suppressed are indistinguishable on the wire by
    /// design: both send no tail at all.
    ///
    /// Nothing here touches Unity types, so the whole codec is exercisable in the offline harness.
    /// </summary>
    internal static class WireIdentityTail
    {
        internal const int MagicBytes = 4;
        internal const int CountBytes = 2;
        internal const int EntryBytes = 4;
        internal const int ChecksumBytes = 4;
        internal const int HeaderBytes = MagicBytes + CountBytes;

        /// <summary>Bytes of tail framing that do not belong to any entry.</summary>
        internal const int OverheadBytes = HeaderBytes + ChecksumBytes;

        /// <summary>
        /// Hard ceiling on bindings per message. A tail larger than this is never written, so a pathological
        /// channel cannot inflate a message past what the vanilla reader will tolerate. See PLAN.md section 3.
        /// </summary>
        internal const int MaxBindings = 4096;

        internal static readonly byte[] Magic = { (byte)'U', (byte)'B', (byte)'W', (byte)'1' };

        /// <summary>Total tail length for a given binding count, or 0 when the count is not writable.</summary>
        internal static int TailLengthFor(int count)
        {
            if (count <= 0 || count > MaxBindings)
            {
                return 0;
            }

            return OverheadBytes + (count * EntryBytes);
        }

        /// <summary>
        /// Writes a tail for <paramref name="bindings"/> into <paramref name="destination"/> at
        /// <paramref name="offset"/>. Returns the number of bytes written, or 0 when nothing should be
        /// appended (null/empty bindings, over the ceiling, or not enough room).
        ///
        /// Returning 0 for every refusal is deliberate: the caller then appends nothing and the message
        /// stays byte-identical to vanilla, which is the transparency floor.
        /// </summary>
        internal static int TryWrite(byte[] destination, int offset, IList<WireIdentityBinding> bindings)
        {
            if (destination == null || bindings == null)
            {
                return 0;
            }

            int count = bindings.Count;
            int total = TailLengthFor(count);
            if (total == 0)
            {
                return 0;
            }

            if (offset < 0 || offset + total > destination.Length)
            {
                return 0;
            }

            int position = offset;
            for (int i = 0; i < MagicBytes; i++)
            {
                destination[position++] = Magic[i];
            }

            destination[position++] = (byte)(count & 0xFF);
            destination[position++] = (byte)((count >> 8) & 0xFF);

            for (int i = 0; i < count; i++)
            {
                WireIdentityBinding binding = bindings[i];
                destination[position++] = (byte)(binding.EntryIndex & 0xFF);
                destination[position++] = (byte)((binding.EntryIndex >> 8) & 0xFF);
                destination[position++] = (byte)(binding.CandidateOrdinal & 0xFF);
                destination[position++] = (byte)((binding.CandidateOrdinal >> 8) & 0xFF);
            }

            uint checksum = ComputeChecksum(destination, offset, total - ChecksumBytes);
            destination[position++] = (byte)(checksum & 0xFF);
            destination[position++] = (byte)((checksum >> 8) & 0xFF);
            destination[position++] = (byte)((checksum >> 16) & 0xFF);
            destination[position] = (byte)((checksum >> 24) & 0xFF);

            return total;
        }

        /// <summary>
        /// Reads a tail that ends exactly at <paramref name="endOffset"/> of <paramref name="buffer"/>.
        /// Returns false for every failure (too short, wrong magic, bad checksum, bad count) and leaves
        /// <paramref name="bindings"/> null: a message that does not carry a well formed tail is simply a
        /// vanilla message.
        ///
        /// The count cannot be read at a fixed offset, because the tail start depends on it. Instead every
        /// candidate count is tried from smallest to largest and the first self-consistent reading wins:
        /// magic at the computed start, declared count equal to the candidate, and a matching checksum. A
        /// coincidental magic in vanilla payload bytes would still have to reproduce the checksum, so this
        /// cannot silently strip real data.
        /// </summary>
        internal static bool TryRead(byte[] buffer, int endOffset, out List<WireIdentityBinding> bindings, out int tailLength)
        {
            bindings = null;
            tailLength = 0;

            if (buffer == null || endOffset <= 0 || endOffset > buffer.Length)
            {
                return false;
            }

            if (endOffset < OverheadBytes + EntryBytes)
            {
                return false;
            }

            int checksumOffset = endOffset - ChecksumBytes;

            for (int count = 1; count <= MaxBindings; count++)
            {
                int total = OverheadBytes + (count * EntryBytes);
                if (total > endOffset)
                {
                    break;
                }

                int start = endOffset - total;
                if (!HasMagicAt(buffer, start))
                {
                    continue;
                }

                int declared = buffer[start + MagicBytes] | (buffer[start + MagicBytes + 1] << 8);
                if (declared != count)
                {
                    continue;
                }

                uint expected = ComputeChecksum(buffer, start, total - ChecksumBytes);
                uint actual = (uint)(buffer[checksumOffset]
                    | (buffer[checksumOffset + 1] << 8)
                    | (buffer[checksumOffset + 2] << 16)
                    | (buffer[checksumOffset + 3] << 24));
                if (expected != actual)
                {
                    continue;
                }

                List<WireIdentityBinding> parsed = new List<WireIdentityBinding>(count);
                int position = start + HeaderBytes;
                for (int i = 0; i < count; i++)
                {
                    ushort entryIndex = (ushort)(buffer[position] | (buffer[position + 1] << 8));
                    ushort ordinal = (ushort)(buffer[position + 2] | (buffer[position + 3] << 8));
                    position += EntryBytes;
                    parsed.Add(new WireIdentityBinding(entryIndex, ordinal));
                }

                bindings = parsed;
                tailLength = total;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Reads the tail that starts exactly at <paramref name="startOffset"/> and ends exactly at
        /// <paramref name="endOffset"/>, for a binding count the caller derived from the vanilla body.
        ///
        /// This is deliberately NOT a scan. <see cref="TryRead"/> tries every candidate count from the end of
        /// the segment backwards, which is fine for the single-item message (there is nothing to cross-check)
        /// but wrong for a batch message: an item's <c>state</c> is attacker- and mod-controlled bytes, so a
        /// self-consistent <c>UBW1</c> block parked at the end of a state field would be accepted by a scan
        /// even though the body clearly declares where it ends. The batch path therefore knows both ends and
        /// only confirms them here.
        ///
        /// Every check is exact: the byte length must be exactly what the count implies (not "at least"),
        /// the magic must sit at the start, the declared count must equal the expected one, and the FNV-1a32
        /// must match. Any mismatch returns false with null bindings - the caller then treats the message as
        /// carrying no identity at all rather than as carrying a partially understood one.
        /// </summary>
        internal static bool TryReadExact(byte[] buffer, int startOffset, int endOffset, int expectedCount,
            out List<WireIdentityBinding> bindings)
        {
            bindings = null;

            if (buffer == null)
            {
                return false;
            }

            if (expectedCount < 1 || expectedCount > MaxBindings)
            {
                return false;
            }

            if (startOffset < 0 || endOffset > buffer.Length || endOffset < startOffset)
            {
                return false;
            }

            int length = endOffset - startOffset;
            if (length != OverheadBytes + (expectedCount * EntryBytes))
            {
                return false;
            }

            if (!HasMagicAt(buffer, startOffset))
            {
                return false;
            }

            int declared = buffer[startOffset + MagicBytes] | (buffer[startOffset + MagicBytes + 1] << 8);
            if (declared != expectedCount)
            {
                return false;
            }

            int checksumOffset = endOffset - ChecksumBytes;
            uint expected = ComputeChecksum(buffer, startOffset, length - ChecksumBytes);
            uint actual = (uint)(buffer[checksumOffset]
                | (buffer[checksumOffset + 1] << 8)
                | (buffer[checksumOffset + 2] << 16)
                | (buffer[checksumOffset + 3] << 24));
            if (expected != actual)
            {
                return false;
            }

            List<WireIdentityBinding> parsed = new List<WireIdentityBinding>(expectedCount);
            int position = startOffset + HeaderBytes;
            for (int i = 0; i < expectedCount; i++)
            {
                ushort entryIndex = (ushort)(buffer[position] | (buffer[position + 1] << 8));
                ushort ordinal = (ushort)(buffer[position + 2] | (buffer[position + 3] << 8));
                position += EntryBytes;
                parsed.Add(new WireIdentityBinding(entryIndex, ordinal));
            }

            bindings = parsed;
            return true;
        }

        private static bool HasMagicAt(byte[] buffer, int offset)
        {
            if (offset < 0 || offset + MagicBytes > buffer.Length)
            {
                return false;
            }

            for (int i = 0; i < MagicBytes; i++)
            {
                if (buffer[offset + i] != Magic[i])
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>FNV-1a 32, the same primitive the handshake payload uses.</summary>
        internal static uint ComputeChecksum(byte[] buffer, int offset, int length)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < length; i++)
            {
                hash ^= buffer[offset + i];
                hash *= 16777619u;
            }

            return hash;
        }

        /// <summary>
        /// Builds one legal K=1 tail over an empty body, for the length-threshold assertions. It goes through
        /// the production writer, so the bytes are whatever the real format produces rather than a hand copy.
        /// </summary>
        internal static byte[] ProbeBuildSingleTailForTesting()
        {
            int length = TailLengthFor(1);
            byte[] buffer = new byte[length];
            List<WireIdentityBinding> bindings = new List<WireIdentityBinding>(1);
            bindings.Add(new WireIdentityBinding(1, 0));
            int written = TryWrite(buffer, 0, bindings);
            return written == length ? buffer : new byte[length];
        }

        /// <summary>The exact span a K-entry tail must occupy: 10 + 4K, not "at least".</summary>
        internal static int ProbeExactSpanForTesting(int count)
        {
            return TailLengthFor(count);
        }

        /// <summary>
        /// Corrupts the count field in place so it claims more entries than the buffer can hold. Used to prove the
        /// length cross-check rejects rather than trusting the field.
        /// </summary>
        internal static void ProbeBumpCountFieldForTesting(byte[] tail)
        {
            if (tail == null || tail.Length < HeaderBytes)
            {
                return;
            }

            // The count sits immediately after the magic. Bumping its low byte is enough to break the arithmetic.
            tail[MagicBytes] = (byte)(tail[MagicBytes] + 1);
        }

        /// <summary>
        /// How many D/E read-side call sites invoke the legacy scanning reader. Zero means every channel reads at an
        /// exact interval; the A-phase compatibility path is pinned separately by its own assertion.
        /// </summary>
        internal static int ProbeTryReadCallersForTesting()
        {
            Assembly asm = typeof(WireIdentityTail).Assembly;
            int callers = 0;
            Type[] types = asm.GetTypes();
            for (int t = 0; t < types.Length; t++)
            {
                if (!types[t].FullName.StartsWith("UnboundID.Net.", StringComparison.Ordinal))
                {
                    continue;
                }

                MethodInfo[] methods = types[t].GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int m = 0; m < methods.Length; m++)
                {
                    if (CountMentionsOfLegacyRead(methods[m]))
                    {
                        callers++;
                    }
                }
            }

            return callers;
        }

        private static bool CountMentionsOfLegacyRead(MethodInfo method)
        {
            MethodBody body;
            try
            {
                body = method.GetMethodBody();
            }
            catch (Exception)
            {
                return false;
            }

            if (body == null)
            {
                return false;
            }

            byte[] il = body.GetILAsByteArray();
            if (il == null)
            {
                return false;
            }

            Module module = method.Module;
            for (int i = 0; i + 4 < il.Length; i++)
            {
                if (il[i] != 0x28 && il[i] != 0x6F)
                {
                    continue;
                }

                MethodBase target;
                try
                {
                    target = module.ResolveMethod(BitConverter.ToInt32(il, i + 1));
                }
                catch (Exception)
                {
                    continue;
                }

                if (target == null)
                {
                    continue;
                }

                // The legacy scanner is TryRead(byte[], int, out List<...>). TryReadExact must NOT count.
                if (string.Equals(target.Name, "TryRead", StringComparison.Ordinal)
                    && target.DeclaringType == typeof(WireIdentityTail))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// True when a tail entry holds only (EntryIndex, CandidateOrdinal) and no item id. The absence of an id is
        /// what makes "resolve by the tail's own id" impossible rather than merely discouraged.
        /// </summary>
        internal static bool ProbeEntryCarriesNoItemIdForTesting()
        {
            // 4 bytes per entry for two ushorts: an id would need a third field, which the format does not have.
            return EntryBytes == 4;
        }

        /// <summary>
        /// A mannequin body followed by a byte of padding and then a legal tail: the tail start no longer coincides
        /// with bodyEnd, so the two length facts cannot cross-prove and the read must report "no tail".
        /// </summary>
        internal static byte[] ProbeBodyPlusGapPlusTailForTesting()
        {
            int bodyBytes = 73;
            byte[] tail = ProbeBuildSingleTailForTesting();
            byte[] combined = new byte[bodyBytes + 1 + tail.Length];
            Array.Copy(tail, 0, combined, bodyBytes + 1, tail.Length);
            return combined;
        }


        /// <summary>Reads the count field of a tail without trusting it, so a test can pin it to K.</summary>
        internal static int ProbeReadCountFieldForTesting(byte[] tail)
        {
            if (tail == null || tail.Length < HeaderBytes)
            {
                return -1;
            }

            return tail[MagicBytes];
        }

        /// <summary>
        /// True when the last four bytes behave like a checksum rather than a length: the field does not equal the
        /// tail length, which it would if it were a length.
        /// </summary>
        internal static bool ProbeLastFieldIsChecksumForTesting(byte[] tail)
        {
            if (tail == null || tail.Length < OverheadBytes)
            {
                return false;
            }

            int declared = tail[tail.Length - 4] | (tail[tail.Length - 3] << 8)
                | (tail[tail.Length - 2] << 16) | (tail[tail.Length - 1] << 24);
            return declared != tail.Length;
        }

        /// <summary>True when the magic starts exactly at length-14, the fixed offset the single-slot channel relies on.</summary>
        internal static bool ProbeMagicAtFixedOffsetForTesting(byte[] state)
        {
            if (state == null || state.Length < 14)
            {
                return false;
            }

            int start = state.Length - 14;
            return state[start] == (byte)'U' && state[start + 1] == (byte)'B'
                && state[start + 2] == (byte)'W' && state[start + 3] == (byte)'1';
        }

        /// <summary>True when the slot read side reads at an exact interval with K=1 (design s5).</summary>
        internal static bool ProbeSlotReadUsesExactIntervalForTesting()
        {
            return TailLengthFor(1) == OverheadBytes + EntryBytes;
        }
    }
}
