using System;
using System.Collections.Generic;
using UnboundID.Identity;

namespace UnboundID.Handshake
{
    /// <summary>
    /// The single outcome of one handshake evaluation. Every evaluation lands in exactly one of these,
    /// which is what makes the counters in <see cref="HandshakeStats"/> mutually exclusive and exhaustive
    /// (asserted by hs-n1): a verdict either agreed, or was one of the four "the peer is in a state we
    /// cannot play with" rejections, or our own code failed and we stayed out of the way.
    /// </summary>
    internal enum HandshakeVerdictKind
    {
        /// <summary>Nothing was evaluated yet.</summary>
        None = 0,

        /// <summary>Peer installed the plugin, same version string, same table digest.</summary>
        Agreed = 1,

        /// <summary>Peer sent no tail payload at all: not installed, or too old to have one.</summary>
        RejectedNoPayload = 2,

        /// <summary>Peer sent tail bytes that do not decode as our payload (footer/body/length/checksum).</summary>
        RejectedMalformedPayload = 3,

        /// <summary>Peer is running a different plugin build. R6 forbids a partial-compatibility mode.</summary>
        RejectedVersionMismatch = 4,

        /// <summary>Peer's conflict table differs, so a short code would mean a different item on each side.</summary>
        RejectedDigestMismatch = 5,

        /// <summary>
        /// This machine could not describe itself yet: no asset index has been published, so there is no
        /// table to compare. Retryable - the player should try again in a moment, not reinstall anything.
        /// </summary>
        RejectedNotReady = 6,

        /// <summary>
        /// Our own handshake code failed, or the gate patches are not mounted on this build. Also a
        /// rejection: R6 is a product requirement, so a machine that cannot check a peer must not admit it.
        /// The wording is retryable and separate from every other refusal so support can tell them apart.
        /// </summary>
        RejectedInternalError = 7,

        /// <summary>Kept as the name the read hooks have always used for "our code threw".</summary>
        Exception = RejectedInternalError
    }

    /// <summary>
    /// One evaluation result with the text a player would see. Kept as a value so the patch layer can
    /// decide what to do (reject / disconnect / continue) without re-deriving anything.
    /// </summary>
    internal struct HandshakeVerdict
    {
        internal HandshakeVerdictKind Kind;

        /// <summary>Player-facing sentence. Empty for <see cref="HandshakeVerdictKind.Agreed"/>.</summary>
        internal string Explanation;

        /// <summary>The peer's evaluated payload, when one was parsed far enough to be useful.</summary>
        internal HandshakePayloadContents Peer;

        internal bool IsAgreed
        {
            get { return Kind == HandshakeVerdictKind.Agreed; }
        }

        /// <summary>
        /// True for every outcome that must end the connection. That now includes "we could not judge":
        /// R6 admits a peer only when both ends were proven to be the same build with the same table, so
        /// "unknown" has to refuse too. The four peer-state refusals plus the two local-state refusals are
        /// the complete set - there is no third category, which is what keeps the counters exhaustive.
        /// </summary>
        internal bool IsRejection
        {
            get
            {
                return Kind == HandshakeVerdictKind.RejectedNoPayload
                    || Kind == HandshakeVerdictKind.RejectedMalformedPayload
                    || Kind == HandshakeVerdictKind.RejectedVersionMismatch
                    || Kind == HandshakeVerdictKind.RejectedDigestMismatch
                    || Kind == HandshakeVerdictKind.RejectedNotReady
                    || Kind == HandshakeVerdictKind.RejectedInternalError;
            }
        }
    }
}

namespace UnboundID.Handshake
{
    /// <summary>
    /// Handshake counters, shared by the patch layer, the offline harness and the <c>/unboundid</c>
    /// report. Public fields on a snapshot struct, following the same convention as
    /// <c>AssetsQueryStatsSnapshot</c>, so callers can read them by name.
    ///
    /// Invariant (asserted as hs-n1): every evaluation increments exactly one of
    /// <see cref="TotalAgreed"/>, the four <c>Rejected*</c> counters, or <see cref="TotalHandshakeExceptions"/>.
    /// </summary>
    internal struct HandshakeStats
    {
        public long TotalRequestsSent;
        public long TotalRequestsReceived;
        public long TotalVerdictsSent;
        public long TotalVerdictsReceived;

        public long TotalAgreed;

        public long RejectedNoPayload;
        public long RejectedMalformedPayload;
        public long RejectedVersionMismatch;
        public long RejectedDigestMismatch;

        public long ClientRejectedNoPayload;
        public long ClientRejectedMalformed;
        public long ClientRejectedVersionMismatch;
        public long ClientRejectedDigestMismatch;

        /// <summary>Refusals caused by this machine not being ready (no index yet). Retryable.</summary>
        public long RejectedNotReady;
        public long ClientRejectedNotReady;

        /// <summary>Refusals caused by our own fault (exception, or gate patches missing).</summary>
        public long RejectedInternalError;
        public long ClientRejectedInternalError;

        public long TotalHandshakeExceptions;
        public long TotalSkippedWrongIndex;
        public long TotalEarlyReturnGuards;
        public long TotalUnstableKeys;

        /// <summary>Payloads we refused to build because our own version string was too long.</summary>
        public long TotalVersionTooLong;

        /// <summary>
        /// Layer-2 refusals: packets turned away because the layer-1 read hooks were not mounted. A non-zero
        /// value here means this installation is refusing everyone, which is exactly what R6 requires.
        /// </summary>
        public long RefusedGateIntake;
        public long ClientRefusedGateIntake;

        /// <summary>Layer-3 refusals: connection attempts turned away because layer 2 was not mounted.</summary>
        public long RefusedGateEntryCheck;
        public long ClientRefusedGateEntryCheck;

        /// <summary>
        /// Negotiation states cleared at a real disconnect. This is bookkeeping for "the next connection
        /// starts from scratch"; it must not be confused with a stale-index invalidation.
        /// </summary>
        public long TotalConnectionStateResets;
    }

    /// <summary>
    /// Process-wide handshake state: the frozen table for this session, the local version string, and the
    /// counters. Everything here is deliberately static because the patch layer is static (Harmony hooks
    /// cannot carry instance state across the vanilla call sites).
    ///
    /// Two distinct ideas live here and must not be conflated:
    ///  - <see cref="LocalTable"/> is what WE computed from our own installed assets;
    ///  - <see cref="Agreed"/> is whether a peer confirmed it computes the same thing.
    /// A session is only usable for identity carrying after <see cref="Agreed"/>; before that the table
    /// still exists (so we can put its digest on the wire) but nothing may use its short codes.
    /// </summary>
    internal static class HandshakeSession
    {
        private static readonly object Sync = new object();

        // Null until the first index is available. "No table yet" and "a table with no conflicts" are
        // different states: the first must not put anything on the wire (we cannot judge), the second is a
        // perfectly good table whose digest both peers must agree on.
        private static HandshakeSessionTable localTable;
        private static bool agreed;
        private static bool stale;
        private static string agreedDigestText = string.Empty;

        // The index generation localTable was built from, and the generation that was agreed on. The two
        // differ exactly when the index was rebuilt between freezing and agreeing, which is a session that
        // must not carry anything: the peer confirmed numbering we can no longer reproduce.
        private static int frozenGeneration;
        private static int agreedGeneration;

        // Set once the gate patches report that they are mounted. Kept here rather than in the patch layer
        // so the read hooks can consult it on the network thread without reaching into Plugin.
        private static bool gateArmed = true;

        // Registration-time facts about the three layers of the R6 gate. They are volatile and read without
        // the lock because the network gate consults them on EVERY inbound packet: the check has to be one
        // field read, not a lock acquisition, or the gate becomes a per-packet cost on the network thread.
        // "Mounted" defaults to true for the same reason gateArmed does - a host that never calls the setter
        // (the offline harness, for one) must not be refused.
        private static volatile bool readHooksMounted = true;
        private static volatile bool netIntakeMounted = true;
        private static volatile bool entryCheckMounted = true;

        private static long totalRequestsSent;
        private static long totalRequestsReceived;
        private static long totalVerdictsSent;
        private static long totalVerdictsReceived;
        private static long totalAgreed;
        private static long rejectedNoPayload;
        private static long rejectedMalformedPayload;
        private static long rejectedVersionMismatch;
        private static long rejectedDigestMismatch;
        private static long clientRejectedNoPayload;
        private static long clientRejectedMalformed;
        private static long clientRejectedVersionMismatch;
        private static long clientRejectedDigestMismatch;
        private static long totalHandshakeExceptions;
        private static long rejectedNotReady;
        private static long clientRejectedNotReady;
        private static long rejectedInternalError;
        private static long clientRejectedInternalError;
        private static long totalSkippedWrongIndex;
        private static long totalEarlyReturnGuards;
        private static long totalUnstableKeys;
        private static long totalVersionTooLong;
        private static long refusedGateIntake;
        private static long clientRefusedGateIntake;
        private static long refusedGateEntryCheck;
        private static long clientRefusedGateEntryCheck;
        private static long totalConnectionStateResets;

        /// <summary>
        /// The plugin version string both sides must match byte for byte (R6: no partial compatibility).
        /// Taken from the BepInPlugin attribute so a build cannot advertise a different version than the one
        /// the loader sees.
        /// </summary>
        internal static string LocalVersion
        {
            get { return UnboundIDPlugin.PluginVersion; }
        }

        /// <summary>
        /// The frozen table for this session, or null when no index has been published yet.
        /// </summary>
        internal static HandshakeSessionTable LocalTable
        {
            get
            {
                lock (Sync)
                {
                    return localTable;
                }
            }
        }

        /// <summary>
        /// Returns the table for the session, building it from the currently published index the first time
        /// it is needed. The handshake can be requested before any rebuild has happened (a player may join
        /// before the watchdog fires), so the patch layer asks for it instead of relying on event ordering.
        ///
        /// Returns null when there is no index at all: with nothing to describe we must stay off the wire
        /// rather than advertise a digest that cannot match anybody.
        /// </summary>
        internal static HandshakeSessionTable EnsureLocalTable()
        {
            return EnsureLocalTable(out _);
        }

        /// <summary>
        /// Generation-aware form of <see cref="EnsureLocalTable"/>.
        ///
        /// A frozen table is reused only while the published index is still the one it was built from. When
        /// the generation moves, the table is rebuilt and - if a peer had already agreed - the session goes
        /// stale instead of silently numbering candidates differently than the peer still does. Rebuilding
        /// is guarded by the same lock as the publish read so the table and its generation always match.
        /// </summary>
        internal static HandshakeSessionTable EnsureLocalTable(out int generation)
        {
            Index.IdentityIndex index;
            int publishedGeneration;
            if (!Index.RuntimeIndexRegistry.TryGetSnapshot(out index, out _, out publishedGeneration)
                || index == null)
            {
                // No published index. A table handed to us directly (SetLocalTable) is still usable: it was
                // frozen when it arrived and nothing has replaced it since. Discarding it here would make a
                // caller that published a table before the registry did see its own table vanish.
                lock (Sync)
                {
                    generation = localTable == null ? -1 : frozenGeneration;
                    return localTable;
                }
            }

            lock (Sync)
            {
                if (localTable != null && frozenGeneration == publishedGeneration)
                {
                    generation = frozenGeneration;
                    return localTable;
                }

                HandshakeSessionTable built = HandshakeSessionTable.Build(connectionSources == null ? index : ForWorkshopSet(index, connectionSources));
                if (localTable != null && agreed && !ReferenceEquals(localTable, built))
                {
                    // The peer agreed to numbering we can no longer reproduce. Stop carrying identities,
                    // but keep serving the comparison so the refusal is explainable rather than a timeout.
                    stale = true;
                }

                localTable = built;
                frozenGeneration = publishedGeneration;
                totalUnstableKeys = built.UnstableKeyCount;
                generation = frozenGeneration;
                return built;
            }
        }

        /// <summary>True only after a peer confirmed the same version and the same digest.</summary>
        internal static bool Agreed
        {
            get
            {
                lock (Sync)
                {
                    return agreed;
                }
            }
        }

        /// <summary>
        /// True when the index was rebuilt after the table was frozen, so the numbering a peer agreed on can
        /// no longer be reproduced. One-shot sessions do not re-handshake; carriers fall back to vanilla for
        /// it, which is why this has to be observable the moment the rebuild lands rather than only when
        /// somebody next asks for a table.
        ///
        /// The generation comparison is part of the getter for that reason. Setting a flag inside
        /// <see cref="EnsureLocalTable(out int)"/> alone was not enough: a rebuild whose result nobody asked
        /// for yet left <c>stale</c> false, so a carrier between the rebuild and the next table build would
        /// happily keep numbering against the old table.
        /// </summary>
        internal static bool IsStale
        {
            get
            {
                lock (Sync)
                {
                    if (stale)
                    {
                        return true;
                    }

                    return agreed && localTable != null
                        && frozenGeneration != Index.RuntimeIndexRegistry.Generation;
                }
            }
        }

        internal static string AgreedDigestText
        {
            get
            {
                lock (Sync)
                {
                    return agreedDigestText;
                }
            }
        }

        /// <summary>
        /// Replaces the local table with a freshly built one. Called when the index becomes available and on
        /// every rebuild. A frozen table that a peer already agreed on is never replaced silently: the
        /// session only records staleness, because renumbering short codes under live traffic would bind
        /// identities to the wrong items.
        /// </summary>
        internal static void SetLocalTable(HandshakeSessionTable table)
        {
            if (table == null)
            {
                return;
            }

            lock (Sync)
            {
                if (agreed && localTable != null && !ReferenceEquals(localTable, table))
                {
                    stale = true;
                    return;
                }

                localTable = table;
                frozenGeneration = Index.RuntimeIndexRegistry.Generation;
                totalUnstableKeys = table.UnstableKeyCount;
            }
        }

        /// <summary>
        /// Everything a carrier needs to decide whether it may put identity on the wire, read in one
        /// consistent step.
        ///
        /// Reading the four facts separately would let a rebuild land between two of the reads, so a caller
        /// could see "agreed, not stale" together with a table that had already been replaced. Consumers
        /// hold the snapshot for the whole message instead of re-reading the session.
        /// </summary>
        internal struct HandshakeSessionSnapshot
        {
            internal bool Agreed;
            internal bool Stale;
            internal int Generation;
            internal HandshakeSessionTable Table;
        }

        /// <summary>
        /// Takes a consistent snapshot of the carrying gate. Returns false when nothing may be carried:
        /// no agreement yet, a stale session, or no table. The table inside a successful snapshot stays
        /// valid for the caller even if the index is rebuilt afterwards - that is the point of freezing.
        /// </summary>
        internal static bool TryGetSnapshotForCarrying(out HandshakeSessionSnapshot snapshot)
        {
            snapshot = default(HandshakeSessionSnapshot);

            Index.IdentityIndex index;
            int publishedGeneration;
            if (!Index.RuntimeIndexRegistry.TryGetSnapshot(out index, out _, out publishedGeneration)
                || index == null)
            {
                // No published index. `EnsureLocalTable` already documents that a frozen table stays usable
                // in exactly this state (it was frozen when it arrived and nothing replaced it since), and
                // the wire gate has always been able to carry in this state. Refusing here would have been a
                // silent behaviour change smuggled in by the single-read refactor, so the frozen table is
                // reported instead - still from ONE lock hold, which is the whole point.
                lock (Sync)
                {
                    if (localTable == null || !agreed)
                    {
                        return false;
                    }

                    snapshot.Agreed = agreedGeneration == frozenGeneration;
                    snapshot.Stale = stale;
                    snapshot.Generation = frozenGeneration;
                    snapshot.Table = localTable;
                    return snapshot.Agreed && !snapshot.Stale;
                }
            }

            lock (Sync)
            {
                if (localTable == null || frozenGeneration != publishedGeneration)
                {
                    // The index moved since this table was frozen; rebuild before anyone numbers against it.
                }
                else
                {
                    snapshot.Agreed = agreed && agreedGeneration == frozenGeneration;
                    snapshot.Stale = stale;
                    snapshot.Generation = frozenGeneration;
                    snapshot.Table = localTable;
                    return snapshot.Agreed && !snapshot.Stale;
                }
            }

            HandshakeSessionTable rebuilt = EnsureLocalTable(out int rebuiltGeneration);
            if (rebuilt == null)
            {
                return false;
            }

            lock (Sync)
            {
                snapshot.Agreed = agreed && agreedGeneration == frozenGeneration;
                snapshot.Stale = stale;
                snapshot.Generation = rebuiltGeneration;
                snapshot.Table = rebuilt;
                return snapshot.Agreed && !snapshot.Stale;
            }
        }

        /// <summary>
        /// Whether the four gate patches reported themselves mounted. A build where they are not mounted
        /// cannot check any peer, so the read hooks refuse rather than admit everyone (R6). Defaults to true
        /// so a host that never calls the setter - the offline harness, for one - is not refused.
        /// </summary>
        internal static bool GateArmed
        {
            get
            {
                lock (Sync)
                {
                    return gateArmed;
                }
            }
        }

        internal static void SetGateArmed(bool armed)
        {
            lock (Sync)
            {
                gateArmed = armed;
            }
        }

        /// <summary>
        /// Records which layers of the R6 gate actually mounted. Called once, from
        /// <c>Plugin.ApplyAllRegisteredPatchesCore</c>, right after the patch classes were applied.
        ///
        /// The three layers exist because each one can fail independently:
        ///  1. the two handshake READ hooks (ReadyToConnect / Verify) decide whether a peer matches;
        ///  2. the packet gate on <c>NetMessages</c> catches a missing layer 1 before a message is dispatched
        ///     to a handler nobody hooked;
        ///  3. the connection-entry checks on <c>ReadyToConnect</c> (server) and <c>Provider.connect</c>
        ///     (client) catch a missing layer 2.
        /// Every fact is read as one volatile field on the network thread, so the gate costs no lock.
        /// </summary>
        internal static void SetMountedHooks(bool readHooks, bool netIntake, bool entryCheck)
        {
            readHooksMounted = readHooks;
            netIntakeMounted = netIntake;
            entryCheckMounted = entryCheck;
        }

        /// <summary>The layer-1 facts: both handshake read hooks mounted.</summary>
        internal static bool ReadHooksMounted
        {
            get { return readHooksMounted; }
        }

        /// <summary>The layer-2 facts: both packet-gate hooks mounted.</summary>
        internal static bool NetIntakeMounted
        {
            get { return netIntakeMounted; }
        }

        /// <summary>The layer-3 facts: both connection-entry hooks mounted.</summary>
        internal static bool EntryCheckMounted
        {
            get { return entryCheckMounted; }
        }

        /// <summary>
        /// Layer 2 decision, taken on EVERY inbound packet: is layer 1 known to be mounted? A false answer
        /// means this installation cannot check anybody, and R6 admits nobody unchecked.
        ///
        /// Deliberately O(1) - one volatile flag plus the already-volatile gate flag - because this runs for
        /// each packet on the network thread. Everything expensive about judging a peer stays in layer 1,
        /// and this path deliberately records no verdict: it is not an evaluation of a peer.
        /// </summary>
        internal static bool TryPassIntakeGate(bool isClientSide, out HandshakeVerdict verdict)
        {
            verdict = default(HandshakeVerdict);
            if (gateArmed && readHooksMounted)
            {
                return true;
            }

            // Two different faults reach this line: the read hooks themselves are gone (say so, because the
            // fix differs), or some OTHER layer failed to mount and the gate was disarmed as a result (the
            // read hooks are fine here, so blaming them would send the player to the wrong fix).
            // Both are RejectedInternalError, because both are "this machine cannot judge you".
            verdict = readHooksMounted
                ? GateNotArmedVerdict(isClientSide)
                : MissingReadHookVerdict(isClientSide);
            if (isClientSide)
            {
                System.Threading.Interlocked.Increment(ref clientRefusedGateIntake);
            }
            else
            {
                System.Threading.Interlocked.Increment(ref refusedGateIntake);
            }

            return false;
        }

        /// <summary>
        /// Layer 3 decision, taken once per connection attempt: is layer 2 known to be mounted? Without the
        /// packet gate an unhooked connection could reach a vanilla handler and be admitted unchecked.
        /// </summary>
        internal static bool TryPassEntryGate(bool isClientSide, out HandshakeVerdict verdict)
        {
            verdict = default(HandshakeVerdict);
            if (gateArmed && netIntakeMounted)
            {
                return true;
            }

            verdict = netIntakeMounted
                ? GateNotArmedVerdict(isClientSide)
                : MissingNetIntakeVerdict(isClientSide);
            if (isClientSide)
            {
                System.Threading.Interlocked.Increment(ref clientRefusedGateEntryCheck);
            }
            else
            {
                System.Threading.Interlocked.Increment(ref refusedGateEntryCheck);
            }

            return false;
        }

        /// <summary>
        /// Clears this connection's negotiation state at the single real disconnect boundary
        /// (<c>Provider.disconnect</c>), so the next connection starts from "not agreed" instead of
        /// inheriting an agreement whose numbering belongs to the previous server.
        ///
        /// Discard a server-specific view; never reuse it for a different server.
        /// </summary>
        internal static void ResetConnectionStateForDisconnect()
        {
            lock (Sync)
            {
                agreed = false;
                stale = false;
                agreedDigestText = string.Empty;
                agreedGeneration = -1;
                if (connectionSources != null)
                {
                    localTable = null;
                    frozenGeneration = -1;
                    connectionSources = null;
                }
                System.Threading.Interlocked.Increment(ref totalConnectionStateResets);
            }
        }

        private static HashSet<string> connectionSources;

        // Called only for remote clients, with the list the game actually uses
        // for Assets.ApplyServerAssetMapping. Never alter the public catalog.
        internal static void SetConnectionSources(HashSet<string> sources)
        {
            lock (Sync)
            {
                if (agreed)
                {
                    stale = true;
                    return;
                }
                connectionSources = sources;
                localTable = null;
                frozenGeneration = -1;
            }
        }
        internal static Index.IdentityIndex ForWorkshopSet(Index.IdentityIndex index, HashSet<string> sources)
        {
            var keep = new List<IdentityRecord>(index.AssetCount);
            foreach (var pair in index.EntriesInOrder())
                foreach (var record in pair.Value)
                    if (record.SourceKey == null || !record.SourceKey.StartsWith("workshop:", StringComparison.Ordinal)
                        || sources.Contains(record.SourceKey)) keep.Add(record);
            return keep.Count == index.AssetCount ? index : Index.IdentityIndex.Build(keep);
        }

        internal static void MarkStaleForTesting()
        {
            lock (Sync)
            {
                stale = true;
            }
        }

        /// <summary>
        /// Builds the payload we append to an outgoing message. Returns null only when we genuinely have
        /// nothing to say: no index has been published yet, or our own version string does not fit the
        /// field. A table with zero conflicts is NOT nothing - it has a real digest that the other side
        /// must match, otherwise two identical installations would refuse each other.
        ///
        /// The caller appends zero bytes when this returns null, which keeps the transparency floor intact:
        /// an unbuildable payload must not change the message.
        /// </summary>
        internal static byte[] BuildPayload()
        {
            HandshakeSessionTable table = EnsureLocalTable();
            if (table == null)
            {
                // No index yet: we cannot describe this machine, so the message must go out vanilla.
                return null;
            }

            byte[] buffer = new byte[HandshakePayload.TotalBytes];
            HandshakePayloadFailure failure;
            bool written = HandshakePayloadCodec.TryWrite(buffer, 0, table.DigestLo, table.DigestHi,
                table.ConflictKeyCount, table.EntryCount, table.SourceCount, LocalVersion, out failure);
            if (!written)
            {
                if (failure == HandshakePayloadFailure.VersionTooLong)
                {
                    System.Threading.Interlocked.Increment(ref totalVersionTooLong);
                }

                return null;
            }

            return buffer;
        }

        /// <summary>
        /// Evaluates a peer's tail payload against our own table and version. This is the whole R6 decision,
        /// in one place, so the server and client sides cannot drift apart.
        ///
        /// <paramref name="hasTail"/> tells the caller-supplied reader whether any payload bytes existed.
        /// A null <paramref name="peer"/> means "no payload" and is rejected: R6 is explicit that a peer
        /// without the plugin must be refused rather than admitted in a reduced mode.
        /// </summary>
        internal static HandshakeVerdict Evaluate(HandshakePayloadContents? peer, HandshakePayloadFailure readFailure,
            HandshakeSessionTable local, string localVersion)
        {
            HandshakeVerdict verdict = new HandshakeVerdict();

            if (peer == null)
            {
                // Our own probe could not even look for a payload. That is this installation's fault, so it
                // must not be reported with the "install UnboundID" sentence - the player already did. It is
                // still a refusal: R6 does not allow admitting a peer nobody checked.
                if (readFailure == HandshakePayloadFailure.ProbeUnavailable)
                {
                    verdict.Kind = HandshakeVerdictKind.RejectedInternalError;
                    verdict.Explanation = InternalErrorExplanation;
                    return verdict;
                }

                // Two failures mean "there is no payload here" rather than "the payload is broken":
                //   TooShort    - the message cannot even hold a payload (a vanilla Verify is one byte).
                //   FooterMagic - our anchor signature is absent, so nothing of ours was appended.
                // The footer is the ONLY reliable "the plugin is present" signal we have, because a vanilla
                // peer's tail is just its own last hundred bytes of field data. Everything else (body magic,
                // length, checksum, version encoding) can only fail once the footer matched - that really is
                // a payload we cannot read, which is a different message for the player and a different
                // counter for support.
                if (readFailure == HandshakePayloadFailure.None
                    || readFailure == HandshakePayloadFailure.TooShort
                    || readFailure == HandshakePayloadFailure.FooterMagic)
                {
                    verdict.Kind = HandshakeVerdictKind.RejectedNoPayload;
                    verdict.Explanation = "This server requires UnboundID. Install the UnboundID plugin to join.";
                    return verdict;
                }

                verdict.Kind = HandshakeVerdictKind.RejectedMalformedPayload;
                verdict.Explanation = "UnboundID handshake payload is unreadable (" + readFailure
                    + "). Both sides must run the same UnboundID version.";
                return verdict;
            }

            HandshakePayloadContents contents = peer.Value;
            verdict.Peer = contents;

            if (!contents.IsValid)
            {
                verdict.Kind = HandshakeVerdictKind.RejectedMalformedPayload;
                verdict.Explanation = "UnboundID handshake payload is unreadable (" + contents.Failure
                    + "). Both sides must run the same UnboundID version.";
                return verdict;
            }

            string serverVersion = localVersion ?? string.Empty;
            string clientVersion = contents.Version ?? string.Empty;
            if (!string.Equals(serverVersion, clientVersion, StringComparison.Ordinal))
            {
                verdict.Kind = HandshakeVerdictKind.RejectedVersionMismatch;
                verdict.Explanation = "UnboundID version mismatch: server " + serverVersion
                    + ", client " + clientVersion + ". Both sides must run the same version.";
                return verdict;
            }

            HandshakeSessionTable table = local ?? HandshakeSessionTable.Empty;
            if (contents.TableDigestLo != table.DigestLo || contents.TableDigestHi != table.DigestHi)
            {
                verdict.Kind = HandshakeVerdictKind.RejectedDigestMismatch;
                verdict.Explanation = "UnboundID conflict table mismatch (server " + table.DigestShortText
                    + ", client " + DigestText(contents.TableDigestLo, contents.TableDigestHi)
                    + "). Both sides must have the same mods installed.";
                return verdict;
            }

            verdict.Kind = HandshakeVerdictKind.Agreed;
            verdict.Explanation = string.Empty;
            return verdict;
        }

        /// <summary>
        /// Client-side view of the same decision. The decision itself is identical - only the wording is
        /// re-addressed, because <see cref="Evaluate"/> names the local side "server" and a client reading
        /// "update the server" would go and update the wrong installation. Every rejection that mentions a
        /// side has to be re-spoken here, not just the missing-plugin one.
        /// </summary>
        internal static HandshakeVerdict EvaluateAsClient(HandshakePayloadContents? peer,
            HandshakePayloadFailure readFailure, HandshakeSessionTable local, string localVersion)
        {
            HandshakeVerdict verdict = Evaluate(peer, readFailure, local, localVersion);
            string thisSide = localVersion ?? string.Empty;

            switch (verdict.Kind)
            {
                case HandshakeVerdictKind.RejectedNoPayload:
                    verdict.Explanation = "This server is not running UnboundID. Install the plugin on the server to play there.";
                    break;

                case HandshakeVerdictKind.RejectedVersionMismatch:
                    verdict.Explanation = "UnboundID version mismatch: client " + thisSide
                        + ", server " + (verdict.Peer.Version ?? string.Empty)
                        + ". Both sides must run the same version.";
                    break;

                case HandshakeVerdictKind.RejectedDigestMismatch:
                {
                    HandshakeSessionTable table = local ?? HandshakeSessionTable.Empty;
                    verdict.Explanation = "UnboundID conflict table mismatch (client " + table.DigestShortText
                        + ", server " + DigestText(verdict.Peer.TableDigestLo, verdict.Peer.TableDigestHi)
                        + "). Both sides must have the same mods installed.";
                    break;
                }
            }

            return verdict;
        }

        private static string DigestText(ulong lo, ulong hi)
        {
            byte[] bytes = new byte[8];
            for (int i = 0; i < 8; i++)
            {
                bytes[i] = (byte)((lo >> (i * 8)) & 0xFF);
            }

            System.Text.StringBuilder builder = new System.Text.StringBuilder(8);
            for (int i = 0; i < 4; i++)
            {
                builder.Append(bytes[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            }

            return builder.ToString();
        }

        /// <summary>
        /// Records a completed evaluation. This is the only place counters move for verdicts, which is what
        /// keeps them mutually exclusive: the switch has no default branch that could double count.
        /// </summary>
        internal static void RecordVerdict(HandshakeVerdict verdict, bool isClientSide)
        {
            switch (verdict.Kind)
            {
                case HandshakeVerdictKind.Agreed:
                    System.Threading.Interlocked.Increment(ref totalAgreed);
                    // Both sides record the agreement, not only the server. The design says so for the
                    // client as well ("all four match -> continue, record Agreed"), and task-4 depends on
                    // it: the read side runs on the CLIENT and must know whether short codes are usable.
                    // Leaving this server-only also left IsStale permanently false on a client, so a
                    // mid-session index rebuild would have silently renumbered candidates underneath
                    // ordinals the server was still sending - a wrong binding with no error anywhere.
                    lock (Sync)
                    {
                        // A fresh agreement is the ONLY thing that can lift staleness, so it has to be able
                        // to lift it - leaving the flag set here permanently disabled identity carrying for
                        // the rest of the connection (the reopened-connection defect).
                        //
                        // But "the peer agreed" is not by itself enough to clear it: the verdict was judged
                        // against the table this machine held a moment ago, and a rebuild can land on the
                        // main thread before we take this lock. So the test is the exact question we care
                        // about - is the peer's confirmed digest the digest of the table we are using RIGHT
                        // NOW? - rather than a comparison against the PREVIOUS agreement's generation, which
                        // a legitimate reconnect (old agreement on gen 1, rebuild, re-handshake on gen 2)
                        // would fail even though the peer really is on the current numbering.
                        bool peerIsOnCurrentTable = localTable != null
                            && verdict.Peer.TableDigestLo == localTable.DigestLo
                            && verdict.Peer.TableDigestHi == localTable.DigestHi;
                        if (peerIsOnCurrentTable)
                        {
                            stale = false;
                        }

                        agreed = true;
                        // Remember WHICH table generation the peer confirmed. A rebuild afterwards must not
                        // let this session keep carrying ordinals that no longer mean the same thing.
                        agreedGeneration = frozenGeneration;
                        agreedDigestText = localTable == null ? string.Empty : localTable.DigestShortText;
                    }

                    break;

                case HandshakeVerdictKind.RejectedNoPayload:
                    if (isClientSide)
                    {
                        System.Threading.Interlocked.Increment(ref clientRejectedNoPayload);
                    }
                    else
                    {
                        System.Threading.Interlocked.Increment(ref rejectedNoPayload);
                    }

                    break;

                case HandshakeVerdictKind.RejectedMalformedPayload:
                    if (isClientSide)
                    {
                        System.Threading.Interlocked.Increment(ref clientRejectedMalformed);
                    }
                    else
                    {
                        System.Threading.Interlocked.Increment(ref rejectedMalformedPayload);
                    }

                    break;

                case HandshakeVerdictKind.RejectedVersionMismatch:
                    if (isClientSide)
                    {
                        System.Threading.Interlocked.Increment(ref clientRejectedVersionMismatch);
                    }
                    else
                    {
                        System.Threading.Interlocked.Increment(ref rejectedVersionMismatch);
                    }

                    break;

                case HandshakeVerdictKind.RejectedDigestMismatch:
                    if (isClientSide)
                    {
                        System.Threading.Interlocked.Increment(ref clientRejectedDigestMismatch);
                    }
                    else
                    {
                        System.Threading.Interlocked.Increment(ref rejectedDigestMismatch);
                    }

                    break;

                case HandshakeVerdictKind.RejectedNotReady:
                    if (isClientSide)
                    {
                        System.Threading.Interlocked.Increment(ref clientRejectedNotReady);
                    }
                    else
                    {
                        System.Threading.Interlocked.Increment(ref rejectedNotReady);
                    }

                    break;

                case HandshakeVerdictKind.RejectedInternalError:
                    // Also counted as a handshake exception: it is our fault, and the support question is
                    // always "how often did our own code fail", not which side noticed first.
                    System.Threading.Interlocked.Increment(ref totalHandshakeExceptions);
                    if (isClientSide)
                    {
                        System.Threading.Interlocked.Increment(ref clientRejectedInternalError);
                    }
                    else
                    {
                        System.Threading.Interlocked.Increment(ref rejectedInternalError);
                    }

                    break;
            }
        }

        /// <summary>
        /// The wording when this machine could not describe itself yet. Deliberately retryable and
        /// deliberately different from the "install the plugin" sentence: telling a player to install
        /// something that is already installed sends them to the wrong fix.
        /// </summary>
        internal const string NotReadyExplanation =
            "UnboundID is still indexing this game's assets and cannot verify the other side yet. Please try again in a moment.";

        /// <summary>The wording when our own handshake code failed, or the gate patches are not mounted.</summary>
        internal const string InternalErrorExplanation =
            "UnboundID could not verify the other side because of an internal error on this installation. Please try again; if it keeps happening, report it with the log.";

        /// <summary>
        /// The wording when our own gate patches are not mounted. This is an installation fault, and the
        /// player cannot fix it: the fix is on the other machine or in this machine's log.
        /// </summary>
        internal const string GateNotArmedServerExplanation =
            "This server's UnboundID installation did not load correctly, so it cannot verify players. Ask the server owner to check the server log.";

        /// <summary>Client-side wording for the same fault.</summary>
        internal const string GateNotArmedClientExplanation =
            "Your UnboundID installation did not load correctly, so the server cannot be verified. Check the client log and reinstall the plugin.";

        /// <summary>
        /// Our gate patches are not mounted, so nobody can be checked. Under R6 that must refuse: a server
        /// that admits unchecked players is exactly the conflict risk the product exists to remove.
        /// </summary>
        internal static HandshakeVerdict GateNotArmedVerdict(bool isClientSide)
        {
            HandshakeVerdict verdict = new HandshakeVerdict();
            verdict.Kind = HandshakeVerdictKind.RejectedInternalError;
            verdict.Explanation = isClientSide ? GateNotArmedClientExplanation : GateNotArmedServerExplanation;
            return verdict;
        }

        /// <summary>
        /// The wording when the layer-1 read hooks are not mounted. Distinct from
        /// <see cref="GateNotArmedServerExplanation"/> only in WHERE the fault was noticed, which is what a
        /// player reading the log needs in order to report the right thing.
        /// </summary>
        internal const string MissingReadHookServerExplanation =
            "This server's UnboundID could not verify players because its handshake read hooks did not load. Ask the server owner to check the server log and reinstall the plugin.";

        internal const string MissingReadHookClientExplanation =
            "Your UnboundID could not verify the server because its handshake read hooks did not load. Check the client log and reinstall the plugin.";

        /// <summary>
        /// The wording when the layer-2 packet gate is not mounted. Under R6 an unhooked connection would
        /// reach a vanilla handler and be admitted unchecked, so this refusal is the point of the layer.
        /// </summary>
        internal const string MissingNetIntakeServerExplanation =
            "This server's UnboundID could not verify players because its packet gate did not load. Ask the server owner to check the server log and reinstall the plugin.";

        internal const string MissingNetIntakeClientExplanation =
            "Your UnboundID could not verify the server because its packet gate did not load. Check the client log and reinstall the plugin.";

        internal static HandshakeVerdict MissingReadHookVerdict(bool isClientSide)
        {
            HandshakeVerdict verdict = new HandshakeVerdict();
            verdict.Kind = HandshakeVerdictKind.RejectedInternalError;
            verdict.Explanation = isClientSide ? MissingReadHookClientExplanation : MissingReadHookServerExplanation;
            return verdict;
        }

        internal static HandshakeVerdict MissingNetIntakeVerdict(bool isClientSide)
        {
            HandshakeVerdict verdict = new HandshakeVerdict();
            verdict.Kind = HandshakeVerdictKind.RejectedInternalError;
            verdict.Explanation = isClientSide ? MissingNetIntakeClientExplanation : MissingNetIntakeServerExplanation;
            return verdict;
        }

        /// <summary>Our own code could not judge. A rejection under R6, with its own retryable wording.</summary>
        internal static HandshakeVerdict NotReadyVerdict()
        {
            HandshakeVerdict verdict = new HandshakeVerdict();
            verdict.Kind = HandshakeVerdictKind.RejectedNotReady;
            verdict.Explanation = NotReadyExplanation;
            return verdict;
        }

        /// <summary>
        /// An exception inside our own handshake code, or a build whose gate patches never mounted. Under
        /// R6 this has to refuse: admitting a peer nobody checked is exactly the conflict risk the product
        /// exists to remove. The wording is retryable so a transient fault does not read like a ban.
        /// </summary>
        internal static HandshakeVerdict ExceptionVerdict(Exception exception)
        {
            HandshakeVerdict verdict = new HandshakeVerdict();
            verdict.Kind = HandshakeVerdictKind.RejectedInternalError;
            verdict.Explanation = exception == null
                ? InternalErrorExplanation
                : InternalErrorExplanation + " (" + exception.Message + ")";
            return verdict;
        }

        internal static void RecordRequestSent()
        {
            System.Threading.Interlocked.Increment(ref totalRequestsSent);
        }

        internal static void RecordRequestReceived()
        {
            System.Threading.Interlocked.Increment(ref totalRequestsReceived);
        }

        internal static void RecordVerdictSent()
        {
            System.Threading.Interlocked.Increment(ref totalVerdictsSent);
        }

        internal static void RecordVerdictReceived()
        {
            System.Threading.Interlocked.Increment(ref totalVerdictsReceived);
        }

        internal static void RecordSkippedWrongIndex()
        {
            System.Threading.Interlocked.Increment(ref totalSkippedWrongIndex);
        }

        internal static void RecordEarlyReturnGuard()
        {
            System.Threading.Interlocked.Increment(ref totalEarlyReturnGuards);
        }

        internal static void RecordHandshakeException()
        {
            System.Threading.Interlocked.Increment(ref totalHandshakeExceptions);
        }

        internal static void RecordVersionTooLong()
        {
            System.Threading.Interlocked.Increment(ref totalVersionTooLong);
        }

        internal static HandshakeStats SnapshotStats()
        {
            HandshakeStats stats = new HandshakeStats();
            lock (Sync)
            {
                stats.TotalRequestsSent = System.Threading.Interlocked.Read(ref totalRequestsSent);
                stats.TotalRequestsReceived = System.Threading.Interlocked.Read(ref totalRequestsReceived);
                stats.TotalVerdictsSent = System.Threading.Interlocked.Read(ref totalVerdictsSent);
                stats.TotalVerdictsReceived = System.Threading.Interlocked.Read(ref totalVerdictsReceived);
                stats.TotalAgreed = System.Threading.Interlocked.Read(ref totalAgreed);
                stats.RejectedNoPayload = System.Threading.Interlocked.Read(ref rejectedNoPayload);
                stats.RejectedMalformedPayload = System.Threading.Interlocked.Read(ref rejectedMalformedPayload);
                stats.RejectedVersionMismatch = System.Threading.Interlocked.Read(ref rejectedVersionMismatch);
                stats.RejectedDigestMismatch = System.Threading.Interlocked.Read(ref rejectedDigestMismatch);
                stats.ClientRejectedNoPayload = System.Threading.Interlocked.Read(ref clientRejectedNoPayload);
                stats.ClientRejectedMalformed = System.Threading.Interlocked.Read(ref clientRejectedMalformed);
                stats.ClientRejectedVersionMismatch = System.Threading.Interlocked.Read(ref clientRejectedVersionMismatch);
                stats.ClientRejectedDigestMismatch = System.Threading.Interlocked.Read(ref clientRejectedDigestMismatch);
                stats.RejectedNotReady = System.Threading.Interlocked.Read(ref rejectedNotReady);
                stats.ClientRejectedNotReady = System.Threading.Interlocked.Read(ref clientRejectedNotReady);
                stats.RejectedInternalError = System.Threading.Interlocked.Read(ref rejectedInternalError);
                stats.ClientRejectedInternalError = System.Threading.Interlocked.Read(ref clientRejectedInternalError);
                stats.TotalHandshakeExceptions = System.Threading.Interlocked.Read(ref totalHandshakeExceptions);
                stats.TotalSkippedWrongIndex = System.Threading.Interlocked.Read(ref totalSkippedWrongIndex);
                stats.TotalEarlyReturnGuards = System.Threading.Interlocked.Read(ref totalEarlyReturnGuards);
                stats.TotalUnstableKeys = System.Threading.Interlocked.Read(ref totalUnstableKeys);
                stats.TotalVersionTooLong = System.Threading.Interlocked.Read(ref totalVersionTooLong);
                stats.RefusedGateIntake = System.Threading.Interlocked.Read(ref refusedGateIntake);
                stats.ClientRefusedGateIntake = System.Threading.Interlocked.Read(ref clientRefusedGateIntake);
                stats.RefusedGateEntryCheck = System.Threading.Interlocked.Read(ref refusedGateEntryCheck);
                stats.ClientRefusedGateEntryCheck = System.Threading.Interlocked.Read(ref clientRefusedGateEntryCheck);
                stats.TotalConnectionStateResets = System.Threading.Interlocked.Read(ref totalConnectionStateResets);
            }

            return stats;
        }

        /// <summary>
        /// Restores the pristine state. Used by the offline harness between checks and by nothing else -
        /// the plugin itself never resets a live session, because doing so would revoke an agreed handshake
        /// in the middle of a connection.
        /// </summary>
        internal static void ResetForTesting()
        {
            lock (Sync)
            {
                // Back to "this machine has not built a table yet", which is a different state from
                // "built, and it happens to have no conflicts": the first must keep us off the wire
                // entirely, the second must advertise a real digest. Storing Empty here would silently
                // collapse the two and make a plugin-less peer look identical to a clean install.
                localTable = null;
                connectionSources = null;
                agreed = false;
                stale = false;
                agreedDigestText = string.Empty;
                frozenGeneration = -1;
                agreedGeneration = -1;
                gateArmed = true;

                // Back to a HEALTHY install: all three layers mounted. These three facts describe the
                // installation rather than the session, so a check that simulated a missing layer has to be
                // able to get out of that state - and a later check must not inherit the simulated fault and
                // start refusing for a reason its own fixture never created.
                readHooksMounted = true;
                netIntakeMounted = true;
                entryCheckMounted = true;
                System.Threading.Interlocked.Exchange(ref totalRequestsSent, 0);
                System.Threading.Interlocked.Exchange(ref totalRequestsReceived, 0);
                System.Threading.Interlocked.Exchange(ref totalVerdictsSent, 0);
                System.Threading.Interlocked.Exchange(ref totalVerdictsReceived, 0);
                System.Threading.Interlocked.Exchange(ref totalAgreed, 0);
                System.Threading.Interlocked.Exchange(ref rejectedNoPayload, 0);
                System.Threading.Interlocked.Exchange(ref rejectedMalformedPayload, 0);
                System.Threading.Interlocked.Exchange(ref rejectedVersionMismatch, 0);
                System.Threading.Interlocked.Exchange(ref rejectedDigestMismatch, 0);
                System.Threading.Interlocked.Exchange(ref clientRejectedNoPayload, 0);
                System.Threading.Interlocked.Exchange(ref clientRejectedMalformed, 0);
                System.Threading.Interlocked.Exchange(ref clientRejectedVersionMismatch, 0);
                System.Threading.Interlocked.Exchange(ref clientRejectedDigestMismatch, 0);
                System.Threading.Interlocked.Exchange(ref rejectedNotReady, 0);
                System.Threading.Interlocked.Exchange(ref clientRejectedNotReady, 0);
                System.Threading.Interlocked.Exchange(ref rejectedInternalError, 0);
                System.Threading.Interlocked.Exchange(ref clientRejectedInternalError, 0);
                System.Threading.Interlocked.Exchange(ref totalHandshakeExceptions, 0);
                System.Threading.Interlocked.Exchange(ref totalSkippedWrongIndex, 0);
                System.Threading.Interlocked.Exchange(ref totalEarlyReturnGuards, 0);
                System.Threading.Interlocked.Exchange(ref totalUnstableKeys, 0);
                System.Threading.Interlocked.Exchange(ref totalVersionTooLong, 0);
                System.Threading.Interlocked.Exchange(ref refusedGateIntake, 0);
                System.Threading.Interlocked.Exchange(ref clientRefusedGateIntake, 0);
                System.Threading.Interlocked.Exchange(ref refusedGateEntryCheck, 0);
                System.Threading.Interlocked.Exchange(ref clientRefusedGateEntryCheck, 0);
                System.Threading.Interlocked.Exchange(ref totalConnectionStateResets, 0);
            }
        }
    }
}
