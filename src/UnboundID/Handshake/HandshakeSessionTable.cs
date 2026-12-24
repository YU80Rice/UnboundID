using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SDG.Unturned;
using UnboundID.Identity;
using UnboundID.Index;

namespace UnboundID.Handshake
{
    /// <summary>
    /// One conflict key inside a handshake table: a legacy (type,id) slot claimed by more than one source,
    /// plus the ordered candidates that will share the same short codes on both peers.
    /// </summary>
    internal sealed class HandshakeKeyEntry
    {
        internal AssetIdKey Key;
        internal List<IdentityRecord> Candidates;

        /// <summary>
        /// True when two candidates inside this key sort identically by (SourceKey, RelativePath).
        /// Such a key has no cross-machine stable order, so it gets no short codes at all: task-4 will
        /// fall back to vanilla behaviour for it instead of risking a silent wrong binding. A number that
        /// means "A on the server, B on the client" is worse than no number.
        /// </summary>
        internal bool IsUnstable;

        internal string UnstableReason;
    }

    /// <summary>
    /// The frozen conflict table shared by both peers of one session.
    ///
    /// The whole design of task-4 rests on both sides deriving byte-identical short codes from the same
    /// assets, so this type deliberately contains no notion of "local" anything: the only inputs are the
    /// asset type, legacy id, source key, relative path and GUID. It never reads load order, file mtimes,
    /// absolute paths or object identity, because those differ between two machines that installed the
    /// same workshop items.
    ///
    /// Entry ordering inside a key is a total order on exactly three fields:
    ///   1. SourceKey   - OrdinalIgnoreCase (workshop ids are digits, so case folding is harmless here
    ///                     while it keeps a manually-typed origin name from splitting the order)
    ///   2. RelativePath - Ordinal (paths are compared byte for byte; this is what actually disambiguates
    ///                     two files inside the same workshop item)
    ///   3. Guid         - Ordinal (final tie break, still machine independent)
    ///
    /// The short code of the i-th candidate is i. Nothing else is ever used as an index.
    /// </summary>
    internal sealed class HandshakeSessionTable
    {
        /// <summary>
        /// A table with no conflict keys. It still carries the digest of an EMPTY canonical stream, not a
        /// zero digest: a server whose installed mods genuinely have no conflicts must agree with a client
        /// whose mods also have none. With a zero digest the two would disagree forever while being
        /// identical, and R6 would lock everyone out of a conflict-free server.
        /// </summary>
        internal static readonly HandshakeSessionTable Empty = new HandshakeSessionTable(
            new List<HandshakeKeyEntry>(), 0, 0, 0, 0, ComputeDigest(new List<HandshakeKeyEntry>()));

        private const int DigestBytes = 16;

        private readonly List<HandshakeKeyEntry> keys;
        private readonly byte[] digest;

        private HandshakeSessionTable(List<HandshakeKeyEntry> keys, int entryCount, int sourceCount,
            int unstableKeyCount, int excludedRuntimeKeys, byte[] digest)
        {
            this.keys = keys;
            this.digest = digest;
            EntryCount = entryCount;
            SourceCount = sourceCount;
            UnstableKeyCount = unstableKeyCount;
            ExcludedRuntimeKeyCount = excludedRuntimeKeys;
            IsFrozen = true;
        }

        /// <summary>Number of conflict keys that carry at least one short code.</summary>
        internal int ConflictKeyCount { get { return keys.Count; } }

        /// <summary>Total candidate entries across all keys (the number of short codes).</summary>
        internal int EntryCount { get; private set; }

        /// <summary>Distinct source keys observed across the table.</summary>
        internal int SourceCount { get; private set; }

        /// <summary>Keys dropped because they had no stable order (see <see cref="HandshakeKeyEntry.IsUnstable"/>).</summary>
        internal int UnstableKeyCount { get; private set; }

        /// <summary>
        /// Keys dropped because every candidate was created at runtime and has no on-disk relative path.
        /// Those cannot be reproduced from another machine's installed files, so they are excluded by
        /// design (P1 item 20 boundary) rather than being treated as an error.
        /// </summary>
        internal int ExcludedRuntimeKeyCount { get; private set; }

        /// <summary>
        /// True once the table has been handed to a session. A frozen table never changes its digest, so
        /// a later index rebuild can only mark the session stale - it cannot silently renumber short codes
        /// under traffic that is already using them.
        /// </summary>
        internal bool IsFrozen { get; private set; }

        internal ulong DigestLo { get { return ReadDigestUInt64(0); } }

        internal ulong DigestHi { get { return ReadDigestUInt64(8); } }

        /// <summary>First 8 hex characters of the digest, for player-facing mismatch messages.</summary>
        internal string DigestShortText
        {
            get
            {
                if (digest == null || digest.Length < 4)
                {
                    return "00000000";
                }

                StringBuilder builder = new StringBuilder(8);
                for (int i = 0; i < 4; i++)
                {
                    builder.Append(digest[i].ToString("x2", CultureInfo.InvariantCulture));
                }

                return builder.ToString();
            }
        }

        internal IReadOnlyList<HandshakeKeyEntry> Keys { get { return keys; } }

        /// <summary>Copy of the 16-byte digest, safe to hand out.</summary>
        internal byte[] CopyDigest()
        {
            byte[] copy = new byte[digest.Length];
            Buffer.BlockCopy(digest, 0, copy, 0, digest.Length);
            return copy;
        }

        /// <summary>
        /// Builds the table from a published index. Only cross-source conflict keys with at least two
        /// candidates enter it; a slot claimed by a single source has nothing to disambiguate and giving it
        /// a short code would waste the limited message budget task-4 has to work with.
        /// </summary>
        internal static HandshakeSessionTable Build(IdentityIndex index)
        {
            if (index == null)
            {
                return Empty;
            }

            List<HandshakeKeyEntry> built = new List<HandshakeKeyEntry>();
            HashSet<string> sources = new HashSet<string>(StringComparer.Ordinal);
            int entryCount = 0;
            int unstableKeys = 0;
            int runtimeKeys = 0;

            foreach (KeyValuePair<AssetIdKey, List<IdentityRecord>> pair in index.EntriesInOrder())
            {
                // Match ConflictDetector: NONE has no numeric ID space.
                if (pair.Key.Type == EAssetType.NONE)
                {
                    continue;
                }

                List<IdentityRecord> members = pair.Value;
                if (members == null || members.Count < 2)
                {
                    continue;
                }

                if (!IsCrossSource(members))
                {
                    continue;
                }

                List<IdentityRecord> candidates = new List<IdentityRecord>(members.Count);
                bool allRuntime = true;
                for (int i = 0; i < members.Count; i++)
                {
                    IdentityRecord member = members[i];
                    if (member == null)
                    {
                        continue;
                    }

                    if (!member.IsRuntimeCreated)
                    {
                        allRuntime = false;
                    }

                    candidates.Add(member);
                }

                if (candidates.Count < 2)
                {
                    continue;
                }

                // Runtime-created assets have no on-disk relative path, so another machine cannot derive the
                // same ordering for them. A key made only of such entries is excluded and counted instead of
                // being declared unstable: it is a documented capability boundary, not a data problem.
                if (allRuntime)
                {
                    runtimeKeys++;
                    continue;
                }

                candidates.Sort(CompareCandidates);

                HandshakeKeyEntry entry = new HandshakeKeyEntry();
                entry.Key = pair.Key;
                entry.Candidates = candidates;

                string unstableReason = FindInstability(candidates);
                if (unstableReason != null)
                {
                    entry.IsUnstable = true;
                    entry.UnstableReason = unstableReason;
                    unstableKeys++;
                    continue;
                }

                for (int i = 0; i < candidates.Count; i++)
                {
                    string sourceKey = candidates[i].SourceKey;
                    if (!string.IsNullOrEmpty(sourceKey))
                    {
                        sources.Add(sourceKey);
                    }
                }

                entryCount += candidates.Count;
                built.Add(entry);
            }

            byte[] digestValue = ComputeDigest(built);
            return new HandshakeSessionTable(built, entryCount, sources.Count, unstableKeys, runtimeKeys, digestValue);
        }

        /// <summary>
        /// True when the candidates span at least two distinct source keys. A duplicate id inside ONE pack
        /// (two files of the same workshop item claiming the same number) is a packing error in that pack and
        /// is not something a cross-machine short code can resolve either, so it is not a table conflict.
        /// </summary>
        private static bool IsCrossSource(List<IdentityRecord> members)
        {
            string first = null;
            bool hasFirst = false;
            for (int i = 0; i < members.Count; i++)
            {
                IdentityRecord member = members[i];
                if (member == null)
                {
                    continue;
                }

                if (!hasFirst)
                {
                    first = member.SourceKey;
                    hasFirst = true;
                    continue;
                }

                if (!string.Equals(member.SourceKey, first, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The total order that decides short codes. Every comparison is on a value that two machines that
        /// installed the same workshop items will agree on; see the type summary for why each one is here.
        /// </summary>
        private static int CompareCandidates(IdentityRecord left, IdentityRecord right)
        {
            if (ReferenceEquals(left, right))
            {
                return 0;
            }

            if (left == null)
            {
                return -1;
            }

            if (right == null)
            {
                return 1;
            }

            int bySource = string.Compare(left.SourceKey ?? string.Empty, right.SourceKey ?? string.Empty,
                StringComparison.OrdinalIgnoreCase);
            if (bySource != 0)
            {
                return bySource;
            }

            int byPath = string.Compare(left.RelativePath ?? string.Empty, right.RelativePath ?? string.Empty,
                StringComparison.Ordinal);
            if (byPath != 0)
            {
                return byPath;
            }

            int byGuid = left.Guid.CompareTo(right.Guid);
            if (byGuid != 0)
            {
                return byGuid;
            }

            int byName = string.Compare(left.Name ?? string.Empty, right.Name ?? string.Empty, StringComparison.Ordinal);
            if (byName != 0)
            {
                return byName;
            }

            return left.Id.CompareTo(right.Id);
        }

        /// <summary>
        /// Returns a reason when two candidates inside the key cannot be ordered stably across machines.
        /// The only such case is identical (SourceKey, RelativePath): the GUID tie break that follows would
        /// still order them, but two machines only see the same GUIDs when they installed identical files -
        /// and an identical path inside an identical pack means the pack itself is malformed. Declaring the
        /// key unstable keeps that malformed pack from producing a silently wrong cross-machine binding.
        /// </summary>
        private static string FindInstability(List<IdentityRecord> candidates)
        {
            for (int i = 1; i < candidates.Count; i++)
            {
                IdentityRecord previous = candidates[i - 1];
                IdentityRecord current = candidates[i];
                if (previous == null || current == null)
                {
                    continue;
                }

                bool sameSource = string.Equals(previous.SourceKey ?? string.Empty,
                    current.SourceKey ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                bool samePath = string.Equals(previous.RelativePath ?? string.Empty,
                    current.RelativePath ?? string.Empty, StringComparison.Ordinal);
                if (sameSource && samePath)
                {
                    return "duplicate (source,path): " + (previous.SourceKey ?? "<null>") + " :: "
                        + (previous.RelativePath ?? "<null>");
                }
            }

            return null;
        }

        /// <summary>
        /// The canonical byte stream both peers hash. Every field is written at its natural width with an
        /// explicit little-endian encoding and the strings are NUL terminated, so the stream cannot be
        /// ambiguous when a source key or path itself contains a separator character.
        /// </summary>
        private static byte[] ComputeDigest(List<HandshakeKeyEntry> keys)
        {
            using (SHA256 sha = SHA256.Create())
            {
                List<byte> stream = new List<byte>(keys.Count * 32);
                for (int keyIndex = 0; keyIndex < keys.Count; keyIndex++)
                {
                    HandshakeKeyEntry entry = keys[keyIndex];
                    stream.Add((byte)entry.Key.Type);
                    AppendUInt16(stream, entry.Key.Id);
                    AppendUInt16(stream, (ushort)Math.Min(entry.Candidates.Count, ushort.MaxValue));

                    for (int i = 0; i < entry.Candidates.Count; i++)
                    {
                        IdentityRecord candidate = entry.Candidates[i];
                        AppendString(stream, candidate == null ? string.Empty : candidate.SourceKey);
                        AppendString(stream, candidate == null ? string.Empty : candidate.RelativePath);
                        byte[] guidBytes = candidate == null ? new byte[16] : candidate.Guid.ToByteArray();
                        for (int b = 0; b < 16; b++)
                        {
                            stream.Add(b < guidBytes.Length ? guidBytes[b] : (byte)0);
                        }
                    }
                }

                byte[] hash = sha.ComputeHash(stream.ToArray());
                byte[] truncated = new byte[DigestBytes];
                Buffer.BlockCopy(hash, 0, truncated, 0, DigestBytes);
                return truncated;
            }
        }

        private static void AppendUInt16(List<byte> stream, ushort value)
        {
            stream.Add((byte)(value & 0xFF));
            stream.Add((byte)((value >> 8) & 0xFF));
        }

        private static void AppendString(List<byte> stream, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            for (int i = 0; i < bytes.Length; i++)
            {
                stream.Add(bytes[i]);
            }

            stream.Add(0);
        }

        private ulong ReadDigestUInt64(int offset)
        {
            ulong value = 0;
            for (int i = 0; i < 8; i++)
            {
                int index = offset + i;
                if (index >= digest.Length)
                {
                    break;
                }

                value |= ((ulong)digest[index]) << (i * 8);
            }

            return value;
        }
    }
}
