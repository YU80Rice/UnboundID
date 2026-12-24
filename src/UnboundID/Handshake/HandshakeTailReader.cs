using System;
using SDG.NetPak;

namespace UnboundID.Handshake
{
    /// <summary>
    /// Reads our fixed payload from the END of a received message, without touching the reader.
    ///
    /// Why the tail and not "read whatever is left after vanilla finished": the vanilla handlers can return
    /// before reading a single field (ALREADY_PENDING / ALREADY_CONNECTED guards run before any Read), so at
    /// our Prefix the reader may be positioned either at 0 or at the end. Anchoring on the tail makes the two
    /// cases identical, which is the only way one implementation serves both.
    ///
    /// Why the reader is never touched: see <see cref="NetPakSegment"/>, which owns the measurement and the
    /// explanation. This type only turns "the segment bytes" into "our payload, or a reason it is not there".
    /// The two tail probes we have (this one and the identity tail on the sync channels) share that accessor,
    /// so a defect in how the bytes are fetched cannot exist in one and not the other.
    /// </summary>
    internal static class HandshakeTailReader
    {
        /// <summary>
        /// Result of one tail read attempt. <see cref="HasPayload"/> is false both when there was no tail
        /// at all and when the tail did not validate; <see cref="Failure"/> distinguishes the two so the
        /// verdict layer can tell "peer is not running the plugin" from "peer sent something we cannot read",
        /// and <see cref="HandshakePayloadFailure.ProbeUnavailable"/> from both when it is our own fault.
        /// </summary>
        internal struct TailReadResult
        {
            internal bool HasPayload;
            internal HandshakePayloadContents Contents;
            internal HandshakePayloadFailure Failure;

            /// <summary>Bytes examined from the end of the message, for diagnostics.</summary>
            internal int TailBytesAvailable;
        }

        /// <summary>
        /// Test-only switch that makes field resolution behave as if the fields had been renamed. Delegates to
        /// the shared accessor so one switch covers every tail probe.
        /// </summary>
        internal static void ForceFieldsMissingForTesting(bool missing)
        {
            NetPakSegment.ForceFieldsMissingForTesting(missing);
        }

        /// <summary>True when the two private fields needed for a zero-touch probe are available.</summary>
        internal static bool ProbeAvailable
        {
            get { return NetPakSegment.ProbeAvailable; }
        }

        /// <summary>
        /// Attempts to read the payload anchored at the end of the segment currently loaded in
        /// <paramref name="reader"/>. Never throws, and never moves the reader.
        /// </summary>
        internal static TailReadResult TryReadTail(NetPakReader reader)
        {
            TailReadResult result = new TailReadResult();
            result.Failure = HandshakePayloadFailure.None;

            if (reader == null)
            {
                // "No message at all" is not a local defect: a vanilla Verify carries nothing, and the caller
                // distinguishes that from a peer that simply sent no payload.
                result.Failure = HandshakePayloadFailure.TooShort;
                return result;
            }

            byte[] buffer;
            int length;
            bool probeUnavailable;
            bool ok = NetPakSegment.TryGetSegment(reader, out buffer, out length, out probeUnavailable);

            if (probeUnavailable)
            {
                // We could not even look. Reporting TooShort here would be indistinguishable from "the peer
                // sent nothing", which the verdict layer turns into "install UnboundID" - blaming the player
                // for our own reflection failing.
                result.Failure = HandshakePayloadFailure.ProbeUnavailable;
                return result;
            }

            if (!ok)
            {
                result.Failure = HandshakePayloadFailure.TooShort;
                return result;
            }

            // length, not buffer.Length: the writer reuses the shared 64 KB Block buffer, so the array is
            // always bigger than the message. bufferLength is the segment length SetBufferSegment recorded.
            result.TailBytesAvailable = length;

            // The message always starts with the one-byte message index, so a message that cannot hold
            // index + payload cannot hold a payload at all.
            const int IndexBytes = 1;
            if (length < IndexBytes + HandshakePayload.TotalBytes)
            {
                result.Failure = HandshakePayloadFailure.TooShort;
                return result;
            }

            HandshakePayloadContents contents;
            bool parsed = HandshakePayloadCodec.TryRead(buffer, length, out contents);
            result.HasPayload = parsed;
            result.Contents = contents;
            result.Failure = parsed ? HandshakePayloadFailure.None : contents.Failure;
            return result;
        }
    }
}
