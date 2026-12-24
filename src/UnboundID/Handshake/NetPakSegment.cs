using System;
using System.Reflection;
using SDG.NetPak;

namespace UnboundID.Handshake
{
    /// <summary>
    /// Reads the raw bytes of the message a <see cref="NetPakReader"/> currently holds, without touching the
    /// reader at all.
    ///
    /// Everything we append to a packet goes at the very end of it, so every reader on our side locates its
    /// payload by anchoring on the segment length. The only thing missing was a way to get those bytes that
    /// is safe to call before vanilla has read its own fields - and the obvious way is not safe.
    ///
    /// Why the obvious way is not safe (measured on the shipped reader, not assumed):
    ///   1. <c>ReadBits</c> prefetches. Reading the one-byte message index with <c>ReadBits(3)</c> leaves
    ///      <c>readByteIndex = 4</c> and <c>scratchBitCount = 29</c>, i.e. four bytes are already pulled into
    ///      a private <c>scratch</c> word and three of them are still unread.
    ///   2. <c>ReadBytesPtr</c> zeroes that word on the way out (<c>NetPakReader.cs:317-321</c>) and there is
    ///      no public API to put the bits back. A probe that reads through the reader and then "restores the
    ///      position" therefore looks correct and silently corrupts whatever vanilla reads next. The wire
    ///      hook did exactly this and turned a following <c>32/64</c> read into <c>0/0</c>
    ///      (see <c>.dsh/artifacts/d13/probe/wiretail/PROBE-wiretail-shipped-fails.txt</c>).
    ///   3. <c>SaveState</c>/<c>LoadState</c> does not fix it either: <c>LoadState</c> resets
    ///      <c>readByteIndex</c> to 0 against a copy buffer, so <c>ReadBytesPtr</c>'s source offset becomes
    ///      negative (<c>readByteIndex - scratchBitCount / 8</c>) and reads out of bounds.
    ///
    /// So the segment is read out of band: <c>buffer</c> and <c>bufferLength</c> are private fields, and
    /// reading a field changes nothing. <c>readByteIndex</c>, <c>scratchBitCount</c>, <c>scratch</c> and
    /// <c>errors</c> are left exactly as found, so there is no restore step and therefore no way for a
    /// restore to be incomplete.
    ///
    /// One numeric correction worth recording: <c>RemainingSegmentLength</c> is
    /// <c>bufferLength - readByteIndex</c>, which UNDER-reports while bits sit in scratch, because those
    /// prefetched bits have not been consumed yet. The true remaining byte count is
    /// <c>((bufferLength - readByteIndex) * 8 + scratchBitCount) / 8</c>. Anchoring on <c>bufferLength</c>
    /// sidesteps the arithmetic entirely.
    /// </summary>
    internal static class NetPakSegment
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        // Resolved once. Both fields are private in the shipped assembly (verified by recon against the real
        // SDG.NetPak.Runtime.dll). If a future build renames either, resolution fails and every probe reports
        // ProbeUnavailable, which the callers turn into a refusal - never a silent admission.
        private static FieldInfo bufferField;
        private static FieldInfo bufferLengthField;
        private static bool fieldsResolved;
        private static bool forceFieldsMissing;

        /// <summary>
        /// Test-only switch that makes field resolution behave as if the fields had been renamed. Shared by
        /// every tail probe so one switch proves the fail-closed path for all of them.
        /// </summary>
        internal static void ForceFieldsMissingForTesting(bool missing)
        {
            forceFieldsMissing = missing;
            fieldsResolved = false;
            bufferField = null;
            bufferLengthField = null;
        }

        private static void EnsureFields()
        {
            if (fieldsResolved)
            {
                return;
            }

            fieldsResolved = true;
            if (forceFieldsMissing)
            {
                return;
            }

            bufferField = typeof(NetPakReader).GetField("buffer", PrivateInstance);
            bufferLengthField = typeof(NetPakReader).GetField("bufferLength", PrivateInstance);
        }

        /// <summary>True when the two private fields needed for a zero-touch read are available.</summary>
        internal static bool ProbeAvailable
        {
            get
            {
                EnsureFields();
                return bufferField != null && bufferLengthField != null
                    && bufferField.FieldType == typeof(byte[])
                    && bufferLengthField.FieldType == typeof(int);
            }
        }

        /// <summary>
        /// Hands out the segment currently loaded in <paramref name="reader"/> plus its length, without
        /// moving the reader. The buffer is the reader's own array, not a copy, so callers must treat it as
        /// read-only and must not hold it past the message.
        ///
        /// Returns false when the reader is unusable, already recorded an error, or the two fields could not
        /// be resolved - the last case meaning this installation cannot probe at all.
        /// </summary>
        internal static bool TryGetSegment(NetPakReader reader, out byte[] buffer, out int length,
            out bool probeUnavailable)
        {
            buffer = null;
            length = 0;
            probeUnavailable = false;

            if (reader == null)
            {
                return false;
            }

            // A reader that already recorded an error was misread by someone before us. Refusing to probe
            // keeps us from inventing a payload out of a half-consumed buffer.
            if (reader.errors != NetPakReader.EErrorFlags.None)
            {
                return false;
            }

            EnsureFields();
            if (bufferField == null || bufferLengthField == null)
            {
                probeUnavailable = true;
                return false;
            }

            try
            {
                buffer = bufferField.GetValue(reader) as byte[];
                length = (int)bufferLengthField.GetValue(reader);
            }
            catch (Exception)
            {
                buffer = null;
                length = 0;
                probeUnavailable = true;
                return false;
            }

            if (buffer == null || length <= 0 || length > buffer.Length)
            {
                buffer = null;
                length = 0;
                return false;
            }

            return true;
        }
    }
}
