using System;
using System.Reflection;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Handshake;
using UnboundID.Index;

namespace UnboundID.Patches
{
    // Scope only the remote client to the installed packs selected by the game.
    // The server retains its full table and compares the same digest as before.
    [HarmonyPatch(typeof(Assets), "ApplyServerAssetMapping")]
    internal static class WorkshopSessionScopePatch
    {
        [HarmonyPostfix]
        internal static void Postfix(System.Collections.Generic.List<Steamworks.PublishedFileId_t> __1)
        {
            if (Provider.isServer || !Provider.isConnected || __1 == null || __1.Count == 0) return;
            var sources = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            foreach (var id in __1)
                sources.Add("workshop:" + id.m_PublishedFileId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            HandshakeSession.SetConnectionSources(sources);
        }
    }
    /// <summary>
    /// Clears this connection's negotiation state at the one point where a connection actually ends.
    ///
    /// Why it matters: <c>agreed</c> is a statement about a NUMBERING, and the numbering belongs to the
    /// session that agreed to it. A client that disconnects and joins a different server must not carry the
    /// previous server's agreement into the new one - the ordinals it would accept there refer to a table the
    /// new server never confirmed. Layer 1 does re-judge on every connection, so the stale agreement was not
    /// directly exploitable, but between "the new handshake is still in flight" and "the new table is frozen"
    /// there was a window in which short codes were still considered usable against the OLD numbering.
    ///
    /// <c>Provider.disconnect</c> is the single real boundary: vanilla routes every disconnect through it,
    /// both the client teardown and the server shutdown. There is no "one player left" path through it, so
    /// clearing the process-wide state here cannot revoke anybody else's live connection.
    /// </summary>
    [HarmonyPatch(typeof(Provider), "disconnect", new Type[0])]
    internal static class HandshakeDisconnectResetPatch
    {
        [HarmonyPostfix]
        internal static void Postfix()
        {
            try
            {
                HandshakeSession.ResetConnectionStateForDisconnect();

                // The C-phase pending table belongs to the connection that was just torn down: its bindings were
                // published against a handshake generation that no longer exists, so they can never be consumed
                // again. Only the table is cleared - the frame counters are process-level observations and keep
                // their values, which is why the two resets are separate (design section 7.5).
                WorldPendingTable.ClearAll();
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("handshake disconnect reset failed - " + exception.Message);
            }
        }
    }

    /// <summary>
    /// Builds this machine's conflict table BEFORE the client announces itself to a server.
    ///
    /// Why: the client writes its table digest into the ReadyToConnect payload, and the server refuses a peer
    /// whose payload is absent ("install UnboundID on the client"). Vanilla fires <c>Provider.onLevelLoaded</c>
    /// for level 2 from <c>Level.onLevelLoaded</c>, which runs *after* asset loading, and the ReadyToConnect
    /// write happens inside that same vanilla method. A Prefix here therefore runs at the last moment where
    /// the table can still be built in time, and no later than that.
    ///
    /// <c>IndexService.EnsureBuilt</c> already returns immediately when the index is fresh, so a listen
    /// server and repeated level loads cost nothing extra; the guard below additionally keeps dedicated
    /// servers on their existing lazy path, because a dedicated server has no outbound connection to
    /// announce itself to.
    /// </summary>
    [HarmonyPatch(typeof(Provider), "onLevelLoaded", new Type[] { typeof(int) })]
    internal static class HandshakeClientPreConnectIndexPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(int level)
        {
            try
            {
                string note;
                if (!HandshakeClientPreConnectIndex.TryPrepare(level, Provider.isServer, out note))
                {
                    return;
                }

                if (!string.IsNullOrEmpty(note))
                {
                    UnboundIDPlugin.SafeLogWarning("handshake pre-connect index unavailable - " + note);
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("handshake pre-connect index build failed - " + exception.Message);
            }
        }
    }

    /// <summary>
    /// The decision half of the pre-connect hook, split out so it can be asserted at all.
    ///
    /// A Prefix that reads <c>Provider.isServer</c> directly can only be exercised on a real host, and the
    /// two things worth proving here - "a dedicated server never builds an index it will not use" and
    /// "a second level load does not rebuild" - are exactly the ones a real-host run cannot show without a
    /// rebuild counter. Both inputs are therefore parameters, and every attempt is counted.
    /// </summary>
    internal static class HandshakeClientPreConnectIndex
    {
        /// <summary>
        /// Performs the actual build. Production leaves this null so the real service is used; the
        /// self-test substitutes one because <c>IndexService.EnsureBuilt</c> cannot be entered off-host
        /// at all (its body reads <c>Assets.isLoading</c>, and a Unity ECall inside a method body makes
        /// the whole method un-JITtable on the desktop CLR - the process dies before any handler runs).
        /// </summary>
        internal delegate bool IndexPreparer(out string note);

        private static IndexPreparer preparer;

        private static long attempts;
        private static long buildsRequested;
        private static long skippedWrongLevel;
        private static long skippedDedicatedServer;
        private static long skippedAlreadyFresh;

        internal static long Attempts { get { return System.Threading.Interlocked.Read(ref attempts); } }
        internal static long BuildsRequested { get { return System.Threading.Interlocked.Read(ref buildsRequested); } }
        internal static long SkippedWrongLevel { get { return System.Threading.Interlocked.Read(ref skippedWrongLevel); } }
        internal static long SkippedDedicatedServer { get { return System.Threading.Interlocked.Read(ref skippedDedicatedServer); } }

        /// <summary>
        /// Counts level loads that found a fresh index already in place and therefore never entered the
        /// build path. This is the idempotency the hook is allowed to rely on.
        /// </summary>
        internal static long SkippedAlreadyFresh { get { return System.Threading.Interlocked.Read(ref skippedAlreadyFresh); } }

        internal static void SetPreparerForTesting(IndexPreparer value)
        {
            preparer = value;
        }

        internal static bool UsesRealPreparerForTesting { get { return preparer == null; } }

        /// <summary>
        /// Returns true when an index prepare was actually attempted (whether or not it succeeded), and
        /// reports the reason through <paramref name="note"/> when it failed. Returns false for the two
        /// paths that must not spend anything at all.
        /// </summary>
        internal static bool TryPrepare(int level, bool isServer, out string note)
        {
            note = null;
            System.Threading.Interlocked.Increment(ref attempts);

            if (level != 2)
            {
                System.Threading.Interlocked.Increment(ref skippedWrongLevel);
                return false;
            }

            if (isServer)
            {
                // A dedicated server has no outbound announcement to make, so it keeps its existing lazy
                // build path instead of paying for one at every level load.
                System.Threading.Interlocked.Increment(ref skippedDedicatedServer);
                return false;
            }

            System.Threading.Interlocked.Increment(ref buildsRequested);

            // A level load that repeats (listen server restarting a map, or a client re-entering the
            // playable level) must not pay for a rebuild. Asking the service to "ensure" a fresh index
            // would still enter it, so the freshness test is done here and the service is only consulted
            // when there is actually something to do.
            if (IndexService.Index != null && !IndexService.IsDirty)
            {
                System.Threading.Interlocked.Increment(ref skippedAlreadyFresh);
                return true;
            }

            IndexPreparer current = preparer;
            if (current != null)
            {
                return current(out note);
            }

            IndexService.EnsureBuilt(out note);
            return true;
        }

        internal static void ResetForTesting()
        {
            System.Threading.Interlocked.Exchange(ref attempts, 0);
            System.Threading.Interlocked.Exchange(ref buildsRequested, 0);
            System.Threading.Interlocked.Exchange(ref skippedWrongLevel, 0);
            System.Threading.Interlocked.Exchange(ref skippedDedicatedServer, 0);
            System.Threading.Interlocked.Exchange(ref skippedAlreadyFresh, 0);
            preparer = null;
        }
    }
}
