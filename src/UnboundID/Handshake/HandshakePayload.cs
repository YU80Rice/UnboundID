using System;
using System.Text;

namespace UnboundID.Handshake
{
    /// <summary>
    /// Why a tail payload could not be accepted. The order matters only for diagnostics: the verdict
    /// layer treats every non-None value as "malformed payload" and reports the name, which is what the
    /// player-facing explanation quotes so a support report can say exactly which check failed.
    /// </summary>
    internal enum HandshakePayloadFailure
    {
        None = 0,

        /// <summary>The message was shorter than the fixed payload, so there is no tail to read.</summary>
        TooShort = 1,

        /// <summary>The four footer bytes were not U,B,H,S. This is also how "the other side sent nothing" looks when it is really random tail bytes.</summary>
        FooterMagic = 2,

        /// <summary>The four body bytes were not U,B,H,2 - a different payload generation or foreign bytes.</summary>
        BodyMagic = 3,

        /// <summary>The self-describing length field did not agree with the payload size.</summary>
        LengthField = 4,

        /// <summary>The FNV-1a checksum over the body disagreed, so at least one body byte was changed in flight.</summary>
        Checksum = 5,

        /// <summary>The version field claimed more bytes than it can hold, or did not decode as UTF-8.</summary>
        VersionEncoding = 6,

        /// <summary>The local plugin version string cannot fit in the payload at all (our own build error).</summary>
        VersionTooLong = 7,

        /// <summary>
        /// This installation could not even look for a payload: the two private NetPakReader fields the
        /// zero-touch probe reads were missing or unreadable. That is OUR fault, not the peer's, so the
        /// verdict layer must never turn it into "install UnboundID" - the player already did.
        /// </summary>
        ProbeUnavailable = 8
    }

    /// <summary>
    /// The decoded contents of one handshake payload. Exposed as a plain struct so the verdict layer and
    /// the offline harness can inspect every field without touching the wire format again.
    /// </summary>
    internal struct HandshakePayloadContents
    {
        internal ulong TableDigestLo;
        internal ulong TableDigestHi;
        internal int ConflictKeyCount;
        internal int EntryCount;
        internal int SourceCount;
        internal string Version;
        internal HandshakePayloadFailure Failure;

        internal bool IsValid
        {
            get { return Failure == HandshakePayloadFailure.None; }
        }
    }

    /// <summary>
    /// The fixed 100-byte tail payload both sides append to an existing vanilla message.
    ///
    /// Why a fixed size with its own magics instead of relying on the message reader: vanilla release
    /// builds never inspect <c>NetPakReader.errors</c> or <c>ReachedEndOfSegment</c> (those checks sit
    /// behind LOG_RECEIVE_FROM_CLIENT_ERRORS, defined only in editor/development builds), so a wrong
    /// length is not reported anywhere - it silently shifts every following field. The payload therefore
    /// has to prove its own identity, its own length and its own integrity:
    ///
    /// <code>
    /// offset len field
    ///  0     4   bodyMagic            'U','B','H','2'
    ///  4     8   tableDigestLo        conflict table digest, first 8 bytes (little endian)
    /// 12     8   tableDigestHi        conflict table digest, next 8 bytes (little endian)
    /// 20     4   conflictKeyCount     local conflict key count (diagnostics only)
    /// 24     4   entryCount           local table entry count (diagnostics only)
    /// 28     2   sourceCount          local source count (diagnostics only)
    /// 30     2   versionBytesUsed     plugin version string length, 0..56
    /// 32    56   versionUtf8          plugin version string, zero padded
    /// 88     4   payloadChecksum      FNV-1a 32 over [0,88)
    /// 92     4   footerMagic          'U','B','H','S' - the anchor a reader searches from the tail
    /// 96     2   totalPayloadBytes    100
    /// 98     2   trailerReserved      written 0, ignored on read
    /// </code>
    ///
    /// The footer is the anchor because the reader locates the payload from the END of the message, so
    /// the offset of everything else is derived from a known tail rather than from how much the vanilla
    /// handler happened to consume (it may consume nothing at all on an early-return path).
    /// </summary>
    internal static class HandshakePayload
    {
        /// <summary>Total payload size in bytes. Every offset below is fixed by this.</summary>
        internal const int TotalBytes = 100;

        /// <summary>The checksum covers the body only: magic, digest, counts and the version string.</summary>
        internal const int ChecksumCoveredBytes = 88;

        /// <summary>Capacity of the version field. Keep in sync with the check in <see cref="Build"/>.</summary>
        internal const int VersionCapacity = 56;

        internal const int BodyMagicOffset = 0;
        internal const int TableDigestLoOffset = 4;
        internal const int TableDigestHiOffset = 12;
        internal const int ConflictKeyCountOffset = 20;
        internal const int EntryCountOffset = 24;
        internal const int SourceCountOffset = 28;
        internal const int VersionBytesUsedOffset = 30;
        internal const int VersionOffset = 32;
        internal const int ChecksumOffset = 88;
        internal const int FooterMagicOffset = 92;
        internal const int TotalBytesOffset = 96;
        internal const int ReservedOffset = 98;

        internal const byte BodyMagic0 = (byte)'U';
        internal const byte BodyMagic1 = (byte)'B';
        internal const byte BodyMagic2 = (byte)'H';
        internal const byte BodyMagic3 = (byte)'2';

        internal const byte FooterMagic0 = (byte)'U';
        internal const byte FooterMagic1 = (byte)'B';
        internal const byte FooterMagic2 = (byte)'H';
        internal const byte FooterMagic3 = (byte)'S';

        /// <summary>FNV-1a 32-bit. Cheap, has no dependency, and only guards against corruption - not attack.</summary>
        internal static uint ComputeChecksum(byte[] buffer, int offset, int length)
        {
            uint hash = 2166136261u;
            if (buffer == null)
            {
                return hash;
            }

            int end = offset + length;
            if (offset < 0 || length < 0 || end > buffer.Length)
            {
                return hash;
            }

            for (int i = offset; i < end; i++)
            {
                hash ^= buffer[i];
                hash *= 16777619u;
            }

            return hash;
        }
    }

    /// <summary>
    /// Build and read side of the fixed payload. Kept together so the two halves of the format cannot
    /// drift apart: every offset used by <see cref="TryRead"/> is the same constant <see cref="Build"/>
    /// writes with.
    /// </summary>
    internal static class HandshakePayloadCodec
    {
        /// <summary>
        /// Writes the fixed 100-byte payload into <paramref name="destination"/> at <paramref name="offset"/>.
        /// Returns false (and writes nothing) when the version string cannot fit, which is a build error on
        /// our side rather than anything the peer did - the caller treats it as "we cannot handshake" and
        /// falls back to vanilla behaviour instead of punishing the player.
        /// </summary>
        internal static bool TryWrite(byte[] destination, int offset, ulong digestLo, ulong digestHi,
            int conflictKeyCount, int entryCount, int sourceCount, string version,
            out HandshakePayloadFailure failure)
        {
            failure = HandshakePayloadFailure.None;
            if (destination == null || offset < 0 || offset + HandshakePayload.TotalBytes > destination.Length)
            {
                failure = HandshakePayloadFailure.TooShort;
                return false;
            }

            byte[] versionBytes = Encoding.UTF8.GetBytes(version ?? string.Empty);
            if (versionBytes.Length > HandshakePayload.VersionCapacity)
            {
                failure = HandshakePayloadFailure.VersionTooLong;
                return false;
            }

            Array.Clear(destination, offset, HandshakePayload.TotalBytes);

            int p = offset + HandshakePayload.BodyMagicOffset;
            destination[p] = HandshakePayload.BodyMagic0;
            destination[p + 1] = HandshakePayload.BodyMagic1;
            destination[p + 2] = HandshakePayload.BodyMagic2;
            destination[p + 3] = HandshakePayload.BodyMagic3;

            WriteUInt64(destination, offset + HandshakePayload.TableDigestLoOffset, digestLo);
            WriteUInt64(destination, offset + HandshakePayload.TableDigestHiOffset, digestHi);
            WriteInt32(destination, offset + HandshakePayload.ConflictKeyCountOffset, conflictKeyCount);
            WriteInt32(destination, offset + HandshakePayload.EntryCountOffset, entryCount);
            WriteUInt16(destination, offset + HandshakePayload.SourceCountOffset, ClampToUShort(sourceCount));

            WriteUInt16(destination, offset + HandshakePayload.VersionBytesUsedOffset, (ushort)versionBytes.Length);
            Buffer.BlockCopy(versionBytes, 0, destination, offset + HandshakePayload.VersionOffset, versionBytes.Length);

            uint checksum = HandshakePayload.ComputeChecksum(destination, offset, HandshakePayload.ChecksumCoveredBytes);
            WriteUInt32(destination, offset + HandshakePayload.ChecksumOffset, checksum);

            p = offset + HandshakePayload.FooterMagicOffset;
            destination[p] = HandshakePayload.FooterMagic0;
            destination[p + 1] = HandshakePayload.FooterMagic1;
            destination[p + 2] = HandshakePayload.FooterMagic2;
            destination[p + 3] = HandshakePayload.FooterMagic3;

            WriteUInt16(destination, offset + HandshakePayload.TotalBytesOffset, HandshakePayload.TotalBytes);
            WriteUInt16(destination, offset + HandshakePayload.ReservedOffset, 0);
            return true;
        }

        internal static bool TryWrite(byte[] destination, int offset, ulong digestLo, ulong digestHi,
            int conflictKeyCount, int entryCount, int sourceCount, string version)
        {
            HandshakePayloadFailure ignored;
            return TryWrite(destination, offset, digestLo, digestHi, conflictKeyCount, entryCount, sourceCount, version, out ignored);
        }

        /// <summary>
        /// Reads the payload that is anchored at the END of <paramref name="buffer"/>. The caller is
        /// responsible for having decided that a tail is expected; this method only validates.
        ///
        /// Nothing here mutates the buffer, so a failed read leaves the message exactly as it was.
        /// </summary>
        internal static bool TryRead(byte[] buffer, int length, out HandshakePayloadContents contents)
        {
            contents = default(HandshakePayloadContents);
            if (buffer == null || length < HandshakePayload.TotalBytes || length > buffer.Length)
            {
                contents.Failure = HandshakePayloadFailure.TooShort;
                return false;
            }

            int offset = length - HandshakePayload.TotalBytes;

            if (buffer[offset + HandshakePayload.FooterMagicOffset] != HandshakePayload.FooterMagic0
                || buffer[offset + HandshakePayload.FooterMagicOffset + 1] != HandshakePayload.FooterMagic1
                || buffer[offset + HandshakePayload.FooterMagicOffset + 2] != HandshakePayload.FooterMagic2
                || buffer[offset + HandshakePayload.FooterMagicOffset + 3] != HandshakePayload.FooterMagic3)
            {
                contents.Failure = HandshakePayloadFailure.FooterMagic;
                return false;
            }

            if (buffer[offset + HandshakePayload.BodyMagicOffset] != HandshakePayload.BodyMagic0
                || buffer[offset + HandshakePayload.BodyMagicOffset + 1] != HandshakePayload.BodyMagic1
                || buffer[offset + HandshakePayload.BodyMagicOffset + 2] != HandshakePayload.BodyMagic2
                || buffer[offset + HandshakePayload.BodyMagicOffset + 3] != HandshakePayload.BodyMagic3)
            {
                contents.Failure = HandshakePayloadFailure.BodyMagic;
                return false;
            }

            int declaredTotal = ReadUInt16(buffer, offset + HandshakePayload.TotalBytesOffset);
            if (declaredTotal != HandshakePayload.TotalBytes)
            {
                contents.Failure = HandshakePayloadFailure.LengthField;
                return false;
            }

            uint declaredChecksum = ReadUInt32(buffer, offset + HandshakePayload.ChecksumOffset);
            uint actualChecksum = HandshakePayload.ComputeChecksum(buffer, offset, HandshakePayload.ChecksumCoveredBytes);
            if (declaredChecksum != actualChecksum)
            {
                contents.Failure = HandshakePayloadFailure.Checksum;
                return false;
            }

            int versionBytesUsed = ReadUInt16(buffer, offset + HandshakePayload.VersionBytesUsedOffset);
            if (versionBytesUsed < 0 || versionBytesUsed > HandshakePayload.VersionCapacity)
            {
                contents.Failure = HandshakePayloadFailure.VersionEncoding;
                return false;
            }

            string version;
            if (!TryDecodeVersion(buffer, offset + HandshakePayload.VersionOffset, versionBytesUsed, out version))
            {
                contents.Failure = HandshakePayloadFailure.VersionEncoding;
                return false;
            }

            contents.TableDigestLo = ReadUInt64(buffer, offset + HandshakePayload.TableDigestLoOffset);
            contents.TableDigestHi = ReadUInt64(buffer, offset + HandshakePayload.TableDigestHiOffset);
            contents.ConflictKeyCount = ReadInt32(buffer, offset + HandshakePayload.ConflictKeyCountOffset);
            contents.EntryCount = ReadInt32(buffer, offset + HandshakePayload.EntryCountOffset);
            contents.SourceCount = ReadUInt16(buffer, offset + HandshakePayload.SourceCountOffset);
            contents.Version = version;
            contents.Failure = HandshakePayloadFailure.None;
            return true;
        }

        private static bool TryDecodeVersion(byte[] buffer, int offset, int byteCount, out string version)
        {
            version = string.Empty;
            if (byteCount == 0)
            {
                return true;
            }

            // The field is zero padded, so a shorter version must not drag the padding into the string.
            // Validating the UTF-8 round trip also rejects a payload whose length field was tampered with
            // in a way that still happened to keep the checksum (e.g. a version with an invalid byte).
            try
            {
                string decoded = Encoding.UTF8.GetString(buffer, offset, byteCount);
                for (int i = 0; i < decoded.Length; i++)
                {
                    if (decoded[i] == '\0')
                    {
                        version = decoded.Substring(0, i);
                        return true;
                    }
                }

                version = decoded;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void WriteUInt16(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        }

        internal static void WriteUInt32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
            buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
            buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        internal static void WriteInt32(byte[] buffer, int offset, int value)
        {
            WriteUInt32(buffer, offset, unchecked((uint)value));
        }

        internal static void WriteUInt64(byte[] buffer, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
            {
                buffer[offset + i] = (byte)((value >> (i * 8)) & 0xFF);
            }
        }

        internal static ushort ReadUInt16(byte[] buffer, int offset)
        {
            return (ushort)(buffer[offset] | (buffer[offset + 1] << 8));
        }

        internal static uint ReadUInt32(byte[] buffer, int offset)
        {
            return (uint)(buffer[offset]
                | (buffer[offset + 1] << 8)
                | (buffer[offset + 2] << 16)
                | (buffer[offset + 3] << 24));
        }

        internal static int ReadInt32(byte[] buffer, int offset)
        {
            return unchecked((int)ReadUInt32(buffer, offset));
        }

        internal static ulong ReadUInt64(byte[] buffer, int offset)
        {
            ulong value = 0;
            for (int i = 0; i < 8; i++)
            {
                value |= ((ulong)buffer[offset + i]) << (i * 8);
            }

            return value;
        }

        private static ushort ClampToUShort(int value)
        {
            if (value <= 0)
            {
                return 0;
            }

            if (value > ushort.MaxValue)
            {
                return ushort.MaxValue;
            }

            return (ushort)value;
        }
    }
}
