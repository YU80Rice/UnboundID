using System;
using System.Collections.Generic;
using SDG.NetPak;
using UnboundID.Handshake;
using UnboundID.Net;

namespace UnboundID.Patches
{
    /// <summary>
    /// Locates and decodes the identity tail at the end of one inbound inventory message.
    ///
    /// This is the only piece of the original post-message design that survived D13, and it survived because
    /// it is a pure codec: it reads the segment through <see cref="NetPakSegment"/> (zero touch) and hands back
    /// bindings. Where those bindings are applied moved to <see cref="WireIdentityIntake"/>, which stamps each
    /// item at the moment <c>Items.addItem</c> places it - before the ItemJar constructor asks for the asset,
    /// and before a batch message merges new jars into a list that already holds old ones.
    ///
    /// Keeping the decode here (rather than folding it into the intake) is what guarantees the per-placement
    /// path and any future batch consumer cannot disagree about what the bytes mean.
    /// </summary>
    internal static class WireIdentityTailReader
    {
        /// <summary>
        /// Reads the bindings carried by the message currently loaded in <paramref name="reader"/>.
        /// Returns false when there is no readable tail, which is the normal case for a vanilla message.
        /// </summary>
        internal static bool TryReadBindings(NetPakReader reader, out List<WireIdentityBinding> bindings,
            out int tailLength)
        {
            bindings = null;
            tailLength = 0;

            // Shared with the handshake probe on purpose. The version this replaces read the segment through
            // the reader and then restored readByteIndex/scratchBitCount, which cannot restore the private
            // scratch word; on the real arrival shape (index already read with ReadBits(3)) that turned the
            // vanilla next read from 32/68 into 0/0. Measured, see
            // .dsh/artifacts/d13/probe/wiretail/PROBE-wiretail-shipped-fails.txt.
            byte[] buffer;
            int total;
            bool probeUnavailable;
            if (!NetPakSegment.TryGetSegment(reader, out buffer, out total, out probeUnavailable))
            {
                return false;
            }

            if (total < WireIdentityTail.OverheadBytes + WireIdentityTail.EntryBytes)
            {
                return false;
            }

            return WireIdentityTail.TryRead(buffer, total, out bindings, out tailLength);
        }
    }
}
