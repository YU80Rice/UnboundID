using System;
using System.Collections.Generic;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Handshake;
using UnboundID.Identity;

namespace UnboundID.Net
{
    /// <summary>
    /// Why a wire identity tail was or was not written. Every outbound item message lands in exactly one
    /// bucket, so a real-host log can account for every message instead of guessing.
    /// </summary>
    internal enum WireWriteOutcome
    {
        /// <summary>Tail written: the message carries candidate ordinals for conflict ids.</summary>
        Carried = 0,

        /// <summary>Session has not handshaken to Agreed yet, so nothing may be appended.</summary>
        SkippedNotAgreed = 1,

        /// <summary>A table was agreed but the index changed afterwards; ordinals are no longer trustworthy.</summary>
        SkippedStale = 2,

        /// <summary>No frozen table on this machine (no index yet). Nothing to number entries against.</summary>
        SkippedNoTable = 3,

        /// <summary>The message carries no conflict id at all, so it needs no tail.</summary>
        SkippedNoConflictId = 4,

        /// <summary>Nothing to bind (empty item list), so no tail header is emitted at all.</summary>
        SkippedEmpty = 5,

        /// <summary>Too many bindings for one message; refused rather than truncating silently.</summary>
        SkippedTooMany = 6,

        /// <summary>
        /// The sending inventory belongs to the local player (singleplayer or host), so this message never
        /// leaves the machine. Nothing may be carried: the bytes are for a loopback peer that already has the
        /// item, and extending them would only make a local save/undo path see a different message.
        /// </summary>
        SkippedLocalOwner = 7,

        /// <summary>
        /// The call-level snapshot could not be trusted: a writer-side field was invalid, the page structure did
        /// not match the carrier shape, a jar had no item, or a state array was longer than the one byte the
        /// message can carry. Nothing was appended; the message keeps its vanilla bytes.
        /// </summary>
        SkippedNoSnapshot = 8,

        /// <summary>
        /// The snapshot was valid when taken but the list changed while the message was being written, so the
        /// ordinals it recorded would no longer line up with what the reader receives. Refused rather than
        /// emitting an off-by-one trailer.
        /// </summary>
        SkippedListChanged = 9,

        /// <summary>
        /// The encoded trailer would not fit in the writer's remaining capacity. Checked exactly before writing so
        /// a partial trailer can never reach the buffer.
        /// </summary>
        SkippedNoCapacity = 10,

        /// <summary>
        /// Encoding failed, the write failed unexpectedly, or an exception escaped the append step. Deliberately
        /// one bucket: what an operator needs to see is "this message could not carry its identity", and the
        /// stage name in the log distinguishes encode / pre-write / write / post-write.
        /// </summary>
        SkippedInternalFailure = 11,
    }

    /// <summary>
    /// Read-side result for one message. Fail-closed by construction: anything that is not a clean match
    /// leaves the item with its vanilla ushort identity instead of inventing one.
    /// </summary>
    internal enum WireReadOutcome
    {
        Applied = 0,
        SkippedNoTail = 1,
        SkippedNotAgreed = 2,
        SkippedStale = 3,
        SkippedNoTable = 4,
        SkippedUnknownKey = 5,
        SkippedOrdinalOutOfRange = 6,
        SkippedIndexOutOfRange = 7,
    }

    /// <summary>
    /// The single gate between the handshake and every network channel in task-4.
    ///
    /// R6 makes this gate sufficient rather than merely necessary: a peer that is not running UnboundID, or
    /// runs a different build, or has a different conflict table, is refused at join time. Therefore every
    /// peer that can receive an item message has already agreed on (a) the same plugin version and (b) the
    /// same conflict table digest. Carrying identity on the wire is safe exactly while those three things
    /// hold, and the check below is the whole of it.
    ///
    /// Staleness matters more than it looks: the ordinal in a tail means "candidate N of key K in the frozen
    /// table". If the local index were rebuilt after freezing, a freshly built table could number the same
    /// key differently while a peer still holds the old numbering. Refusing to carry anything once stale is
    /// what keeps a live session from silently binding an identity to the wrong item.
    /// </summary>
    internal static class WireIdentitySession
    {
        private static readonly object Sync = new object();

        private static long totalCarried;
        private static long totalSkippedNotAgreed;
        private static long totalSkippedStale;
        private static long totalSkippedNoTable;
        private static long totalSkippedNoConflictId;
        private static long totalSkippedEmpty;
        private static long totalSkippedTooMany;
        private static long totalSkippedLocalOwner;
        private static long totalSkippedNoSnapshot;
        private static long totalSkippedListChanged;
        private static long totalSkippedNoCapacity;
        private static long totalSkippedInternalFailure;
        private static long totalApplied;
        private static long totalAppliedUnstamped;
        private static long totalReadSkippedNoTail;
        private static long totalReadSkippedNotAgreed;
        private static long totalReadSkippedStale;
        private static long totalReadSkippedUnknownKey;
        private static long totalReadSkippedOrdinalOutOfRange;
        private static long totalReadSkippedIndexOutOfRange;

        /// <summary>
        /// The frozen table to number bindings against, or null when nothing may be carried.
        ///
        /// This is the only place the three-way gate is evaluated, so a write path cannot accidentally
        /// apply two of the three conditions.
        /// </summary>
        internal static HandshakeSessionTable TableForCarrying(out WireWriteOutcome outcome)
        {
            // The decision and the table have to come from ONE read. Asking Agreed, then IsStale, then
            // LocalTable takes the session lock three times, and an index rebuild landing between any two of
            // those answers hands back a table the peer never agreed to - which is exactly the wrong-binding
            // damage this channel exists to prevent. The snapshot is taken under a single lock.
            HandshakeSession.HandshakeSessionSnapshot snapshot;
            if (HandshakeSession.TryGetSnapshotForCarrying(out snapshot))
            {
                outcome = WireWriteOutcome.Carried;
                return snapshot.Table;
            }

            outcome = DiagnoseCarryingRefusal();
            return null;
        }

        /// <summary>
        /// Names WHY nothing may be carried, for the counters only.
        ///
        /// Deliberately called only after the single-read snapshot already refused: nothing is carried on this
        /// path, so a rebuild landing between these reads can at worst mislabel a counter by one - it can
        /// never hand a caller a table to number against.
        /// </summary>
        private static WireWriteOutcome DiagnoseCarryingRefusal()
        {
            if (!HandshakeSession.Agreed)
            {
                return WireWriteOutcome.SkippedNotAgreed;
            }

            if (HandshakeSession.IsStale)
            {
                return WireWriteOutcome.SkippedStale;
            }

            return WireWriteOutcome.SkippedNoTable;
        }

        /// <summary>
        /// The same three-way gate for the RECEIVING side.
        ///
        /// Reading is not symmetric with writing, so this is a separate entry point rather than a reuse of
        /// <see cref="TableForCarrying"/>: the write side may open only while this machine is allowed to
        /// append anything at all, and the read side may resolve only while the table the peer numbered
        /// against is still the table we hold. A vanilla message arriving before agreement is not an error -
        /// it is simply a message with no tail to consume - so it reports NoTable rather than a rejection.
        /// </summary>
        internal static HandshakeSessionTable TableForReading(out WireReadOutcome outcome)
        {
            HandshakeSession.HandshakeSessionSnapshot ignored;
            return TableForReading(out outcome, out ignored);
        }

        /// <summary>
        /// The same read gate, additionally handing back the snapshot it was decided on.
        ///
        /// The in-flight world channel needs three facts that must all belong to ONE decision: the table that
        /// explains a candidate ordinal, the generation stamped onto each accepted binding, and - at the
        /// spawn site - the generation the binding is checked against. Reading the table here and the
        /// generation somewhere else would let an index rebuild land in between and pair a table with a
        /// generation it never belonged to. Callers that only need the table keep using the one-argument
        /// overload above; both run this same body, so there is still a single gate implementation.
        /// </summary>
        internal static HandshakeSessionTable TableForReading(
            out WireReadOutcome outcome,
            out HandshakeSession.HandshakeSessionSnapshot snapshot)
        {
            // Single-read for the same reason as the write side: the table handed out must be the one that
            // was agreed AND that is still current, decided once rather than in three separate steps.
            if (HandshakeSession.TryGetSnapshotForCarrying(out snapshot))
            {
                outcome = WireReadOutcome.Applied;
                return snapshot.Table;
            }

            outcome = DiagnoseReadingRefusal();
            return null;
        }

        /// <summary>Counter-only diagnosis for the read side; see <see cref="DiagnoseCarryingRefusal"/>.</summary>
        private static WireReadOutcome DiagnoseReadingRefusal()
        {
            if (!HandshakeSession.Agreed)
            {
                return WireReadOutcome.SkippedNotAgreed;
            }

            if (HandshakeSession.IsStale)
            {
                return WireReadOutcome.SkippedStale;
            }

            return WireReadOutcome.SkippedNoTable;
        }

        /// <summary>True when this machine may put identity on the wire right now.</summary>
        internal static bool CanCarry
        {
            get
            {
                WireWriteOutcome ignored;
                return TableForCarrying(out ignored) != null;
            }
        }

        /// <summary>
        /// Candidate ordinal of <paramref name="id"/> within the frozen table, or -1 when this id is not a
        /// conflict key in that table. The id alone is not enough to pick a candidate: that is precisely the
        /// ambiguity this whole channel exists to remove.
        /// </summary>
        internal static int FindKeyIndex(HandshakeSessionTable table, ushort id)
        {
            if (table == null)
            {
                return -1;
            }

            IReadOnlyList<HandshakeKeyEntry> keys = table.Keys;
            if (keys == null)
            {
                return -1;
            }

            // Linear on purpose: the table is rebuilt once per session and a freeze is rare, while a
            // per-message dictionary copy would allocate on every item message. Key counts are in the hundreds,
            // not the millions, so the cache costs more than it saves.
            AssetIdKey wanted = new AssetIdKey(EAssetType.ITEM, id);
            for (int i = 0; i < keys.Count; i++)
            {
                HandshakeKeyEntry entry = keys[i];
                if (entry != null && entry.Key.Equals(wanted))
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>
        /// Flattens a frozen table into (id to key) once, for the bulk channels where a per-item linear probe
        /// would be items-times-keys work. The returned map is owned by the caller and never mutated.
        /// </summary>
        internal static Dictionary<ushort, HandshakeKeyEntry> BuildKeyMap(HandshakeSessionTable table)
        {
            if (table == null)
            {
                return null;
            }

            IReadOnlyList<HandshakeKeyEntry> keys = table.Keys;
            if (keys == null || keys.Count == 0)
            {
                return null;
            }

            Dictionary<ushort, HandshakeKeyEntry> map = new Dictionary<ushort, HandshakeKeyEntry>(keys.Count);
            for (int i = 0; i < keys.Count; i++)
            {
                HandshakeKeyEntry entry = keys[i];
                if (entry == null)
                {
                    continue;
                }

                if (entry.Key.Type != EAssetType.ITEM)
                {
                    continue;
                }

                map[entry.Key.Id] = entry;
            }

            return map;
        }

        /// <summary>
        /// Ordinal of the candidate that <paramref name="identity"/> names, or -1 when the identity does not
        /// correspond to any candidate of that key.
        ///
        /// Matching is on (SourceKey, RelativePath), the same pair the table's own total order uses. An
        /// identity that cannot be placed is not guessed at: the item then travels with its vanilla id only,
        /// which is the R5 "never lose, never guess" answer.
        /// </summary>
        internal static int FindCandidateOrdinal(HandshakeKeyEntry entry, ItemIdentity identity)
        {
            if (entry == null || identity == null || entry.Candidates == null)
            {
                return -1;
            }

            for (int i = 0; i < entry.Candidates.Count; i++)
            {
                IdentityRecord candidate = entry.Candidates[i];
                if (candidate == null)
                {
                    continue;
                }

                if (string.Equals(candidate.SourceKey, identity.SourceKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(candidate.RelativePath, identity.RelativePath, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>
        /// Builds the bindings for one outbound message from its items, in the order the vanilla writer
        /// enumerated them.
        ///
        /// <paramref name="entryIndexOfItem"/> answers "what flat index did the vanilla writer give item i".
        /// Only items with a stamped conflict identity produce a binding, so a message full of unambiguous
        /// items carries no tail at all.
        /// </summary>
        internal static List<WireIdentityBinding> BuildBindings(
            HandshakeSessionTable table,
            IList<Item> items,
            Func<int, int> entryIndexOfItem,
            out WireWriteOutcome outcome)
        {
            return BuildBindings(table, BuildKeyMap(table), items, entryIndexOfItem, out outcome);
        }

        /// <summary>Same as the table overload, reusing a prebuilt key map for bulk channels.</summary>
        internal static List<WireIdentityBinding> BuildBindings(
            HandshakeSessionTable table,
            Dictionary<ushort, HandshakeKeyEntry> keyMap,
            IList<Item> items,
            Func<int, int> entryIndexOfItem,
            out WireWriteOutcome outcome)
        {
            outcome = WireWriteOutcome.SkippedEmpty;
            if (table == null || keyMap == null || items == null || items.Count == 0)
            {
                return null;
            }

            List<WireIdentityBinding> bindings = null;
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item == null)
                {
                    continue;
                }

                ItemIdentity identity;
                if (!ItemIdentityTable.TryGet(item, out identity) || identity == null || !identity.Stamped)
                {
                    continue;
                }

                HandshakeKeyEntry keyEntry;
                if (!keyMap.TryGetValue(item.id, out keyEntry) || keyEntry == null)
                {
                    continue;
                }

                int ordinal = FindCandidateOrdinal(keyEntry, identity);
                if (ordinal < 0)
                {
                    continue;
                }

                int entryIndex = entryIndexOfItem == null ? i : entryIndexOfItem(i);
                if (entryIndex <= 0 || entryIndex > ushort.MaxValue)
                {
                    continue;
                }

                if (bindings == null)
                {
                    bindings = new List<WireIdentityBinding>();
                }

                if (bindings.Count >= WireIdentityTail.MaxBindings)
                {
                    outcome = WireWriteOutcome.SkippedTooMany;
                    return null;
                }

                bindings.Add(new WireIdentityBinding((ushort)entryIndex, (ushort)ordinal));
            }

            if (bindings == null || bindings.Count == 0)
            {
                outcome = WireWriteOutcome.SkippedNoConflictId;
                return null;
            }

            outcome = WireWriteOutcome.Carried;
            return bindings;
        }

        /// <summary>
        /// Resolves one binding against the local frozen table. Returns null for every failure so the caller
        /// can leave the item untouched: a binding that does not resolve is not evidence of anything, and
        /// guessing here would be exactly the silent wrong-source bug the whole project exists to remove.
        /// </summary>
        internal static IdentityRecord ResolveBinding(
            HandshakeSessionTable table,
            ushort id,
            ushort candidateOrdinal,
            out WireReadOutcome outcome)
        {
            outcome = WireReadOutcome.SkippedNoTable;
            if (table == null)
            {
                return null;
            }

            int keyIndex = FindKeyIndex(table, id);
            if (keyIndex < 0)
            {
                outcome = WireReadOutcome.SkippedUnknownKey;
                return null;
            }

            HandshakeKeyEntry entry = table.Keys[keyIndex];
            if (entry == null || entry.Candidates == null || candidateOrdinal >= entry.Candidates.Count)
            {
                outcome = WireReadOutcome.SkippedOrdinalOutOfRange;
                return null;
            }

            return entry.Candidates[candidateOrdinal];
        }

        /// <summary>Records a write outcome. Only one counter moves per call, so the buckets are exhaustive.</summary>
        internal static void RecordWrite(WireWriteOutcome outcome)
        {
            switch (outcome)
            {
                case WireWriteOutcome.Carried:
                    System.Threading.Interlocked.Increment(ref totalCarried);
                    break;
                case WireWriteOutcome.SkippedNotAgreed:
                    System.Threading.Interlocked.Increment(ref totalSkippedNotAgreed);
                    break;
                case WireWriteOutcome.SkippedStale:
                    System.Threading.Interlocked.Increment(ref totalSkippedStale);
                    break;
                case WireWriteOutcome.SkippedNoTable:
                    System.Threading.Interlocked.Increment(ref totalSkippedNoTable);
                    break;
                case WireWriteOutcome.SkippedNoConflictId:
                    System.Threading.Interlocked.Increment(ref totalSkippedNoConflictId);
                    break;
                case WireWriteOutcome.SkippedEmpty:
                    System.Threading.Interlocked.Increment(ref totalSkippedEmpty);
                    break;
                case WireWriteOutcome.SkippedTooMany:
                    System.Threading.Interlocked.Increment(ref totalSkippedTooMany);
                    break;
                case WireWriteOutcome.SkippedLocalOwner:
                    System.Threading.Interlocked.Increment(ref totalSkippedLocalOwner);
                    break;
                case WireWriteOutcome.SkippedNoSnapshot:
                    System.Threading.Interlocked.Increment(ref totalSkippedNoSnapshot);
                    break;
                case WireWriteOutcome.SkippedListChanged:
                    System.Threading.Interlocked.Increment(ref totalSkippedListChanged);
                    break;
                case WireWriteOutcome.SkippedNoCapacity:
                    System.Threading.Interlocked.Increment(ref totalSkippedNoCapacity);
                    break;
                case WireWriteOutcome.SkippedInternalFailure:
                    System.Threading.Interlocked.Increment(ref totalSkippedInternalFailure);
                    break;
            }
        }

        /// <summary>Records a read outcome.</summary>
        internal static void RecordRead(WireReadOutcome outcome)
        {
            switch (outcome)
            {
                case WireReadOutcome.Applied:
                    System.Threading.Interlocked.Increment(ref totalApplied);
                    break;
                case WireReadOutcome.SkippedNoTail:
                    System.Threading.Interlocked.Increment(ref totalReadSkippedNoTail);
                    break;
                case WireReadOutcome.SkippedNotAgreed:
                    System.Threading.Interlocked.Increment(ref totalReadSkippedNotAgreed);
                    break;
                case WireReadOutcome.SkippedStale:
                    System.Threading.Interlocked.Increment(ref totalReadSkippedStale);
                    break;
                case WireReadOutcome.SkippedUnknownKey:
                    System.Threading.Interlocked.Increment(ref totalReadSkippedUnknownKey);
                    break;
                case WireReadOutcome.SkippedOrdinalOutOfRange:
                    System.Threading.Interlocked.Increment(ref totalReadSkippedOrdinalOutOfRange);
                    break;
                case WireReadOutcome.SkippedIndexOutOfRange:
                    System.Threading.Interlocked.Increment(ref totalReadSkippedIndexOutOfRange);
                    break;
            }
        }

        internal static void RecordReadResolvedButUnstamped()
        {
            System.Threading.Interlocked.Increment(ref totalAppliedUnstamped);
        }

        internal static WireIdentityStats SnapshotStats()
        {
            lock (Sync)
            {
                WireIdentityStats stats = new WireIdentityStats();
                stats.TotalCarried = System.Threading.Interlocked.Read(ref totalCarried);
                stats.TotalSkippedNotAgreed = System.Threading.Interlocked.Read(ref totalSkippedNotAgreed);
                stats.TotalSkippedStale = System.Threading.Interlocked.Read(ref totalSkippedStale);
                stats.TotalSkippedNoTable = System.Threading.Interlocked.Read(ref totalSkippedNoTable);
                stats.TotalSkippedNoConflictId = System.Threading.Interlocked.Read(ref totalSkippedNoConflictId);
                stats.TotalSkippedEmpty = System.Threading.Interlocked.Read(ref totalSkippedEmpty);
                stats.TotalSkippedTooMany = System.Threading.Interlocked.Read(ref totalSkippedTooMany);
                stats.TotalSkippedLocalOwner = System.Threading.Interlocked.Read(ref totalSkippedLocalOwner);
                stats.TotalSkippedNoSnapshot = System.Threading.Interlocked.Read(ref totalSkippedNoSnapshot);
                stats.TotalSkippedListChanged = System.Threading.Interlocked.Read(ref totalSkippedListChanged);
                stats.TotalSkippedNoCapacity = System.Threading.Interlocked.Read(ref totalSkippedNoCapacity);
                stats.TotalSkippedInternalFailure = System.Threading.Interlocked.Read(ref totalSkippedInternalFailure);
                stats.TotalApplied = System.Threading.Interlocked.Read(ref totalApplied);
                stats.TotalAppliedUnstamped = System.Threading.Interlocked.Read(ref totalAppliedUnstamped);
                stats.TotalReadSkippedNoTail = System.Threading.Interlocked.Read(ref totalReadSkippedNoTail);
                stats.TotalReadSkippedNotAgreed = System.Threading.Interlocked.Read(ref totalReadSkippedNotAgreed);
                stats.TotalReadSkippedStale = System.Threading.Interlocked.Read(ref totalReadSkippedStale);
                stats.TotalReadSkippedUnknownKey = System.Threading.Interlocked.Read(ref totalReadSkippedUnknownKey);
                stats.TotalReadSkippedOrdinalOutOfRange = System.Threading.Interlocked.Read(ref totalReadSkippedOrdinalOutOfRange);
                stats.TotalReadSkippedIndexOutOfRange = System.Threading.Interlocked.Read(ref totalReadSkippedIndexOutOfRange);
                return stats;
            }
        }

        internal static void ResetForTesting()
        {
            lock (Sync)
            {
                System.Threading.Interlocked.Exchange(ref totalCarried, 0);
                System.Threading.Interlocked.Exchange(ref totalSkippedNotAgreed, 0);
                System.Threading.Interlocked.Exchange(ref totalSkippedStale, 0);
                System.Threading.Interlocked.Exchange(ref totalSkippedNoTable, 0);
                System.Threading.Interlocked.Exchange(ref totalSkippedNoConflictId, 0);
                System.Threading.Interlocked.Exchange(ref totalSkippedEmpty, 0);
                System.Threading.Interlocked.Exchange(ref totalSkippedTooMany, 0);
                System.Threading.Interlocked.Exchange(ref totalSkippedLocalOwner, 0);
                System.Threading.Interlocked.Exchange(ref totalSkippedNoSnapshot, 0);
                System.Threading.Interlocked.Exchange(ref totalSkippedListChanged, 0);
                System.Threading.Interlocked.Exchange(ref totalSkippedNoCapacity, 0);
                System.Threading.Interlocked.Exchange(ref totalSkippedInternalFailure, 0);
                System.Threading.Interlocked.Exchange(ref totalApplied, 0);
                System.Threading.Interlocked.Exchange(ref totalAppliedUnstamped, 0);
                System.Threading.Interlocked.Exchange(ref totalReadSkippedNoTail, 0);
                System.Threading.Interlocked.Exchange(ref totalReadSkippedNotAgreed, 0);
                System.Threading.Interlocked.Exchange(ref totalReadSkippedStale, 0);
                System.Threading.Interlocked.Exchange(ref totalReadSkippedUnknownKey, 0);
                System.Threading.Interlocked.Exchange(ref totalReadSkippedOrdinalOutOfRange, 0);
                System.Threading.Interlocked.Exchange(ref totalReadSkippedIndexOutOfRange, 0);
            }
        }
    }

    /// <summary>Snapshot of every wire identity counter, for assertions and the real-host probe.</summary>
    internal struct WireIdentityStats
    {
        public long TotalCarried;
        public long TotalSkippedNotAgreed;
        public long TotalSkippedStale;
        public long TotalSkippedNoTable;
        public long TotalSkippedNoConflictId;
        public long TotalSkippedEmpty;
        public long TotalSkippedTooMany;
        public long TotalSkippedLocalOwner;

        /// <summary>Batch carrier: the call-level snapshot was not trustworthy, so nothing was appended.</summary>
        public long TotalSkippedNoSnapshot;

        /// <summary>Batch carrier: the item list moved between the prefix snapshot and the postfix write.</summary>
        public long TotalSkippedListChanged;

        /// <summary>Batch carrier: the exact size check refused the trailer rather than writing it partially.</summary>
        public long TotalSkippedNoCapacity;

        /// <summary>Batch carrier: encode / write / post-write failure, merged; the log carries the stage.</summary>
        public long TotalSkippedInternalFailure;
        public long TotalApplied;
        public long TotalAppliedUnstamped;
        public long TotalReadSkippedNoTail;
        public long TotalReadSkippedNotAgreed;
        public long TotalReadSkippedStale;
        public long TotalReadSkippedUnknownKey;
        public long TotalReadSkippedOrdinalOutOfRange;
        public long TotalReadSkippedIndexOutOfRange;
    }
}
