using System;
using System.Reflection;
using HarmonyLib;
using SDG.NetPak;
using SDG.NetTransport;
using SDG.Unturned;
using UnboundID.Handshake;

namespace UnboundID.Patches
{
    /// <summary>
    /// Shared plumbing for the two read-side hooks.
    ///
    /// Both hooks answer the same question ("what does the peer's tail payload say about its install?") and
    /// both must leave the message readable by vanilla afterwards, so the decision and the side effects live
    /// here instead of being duplicated into two Prefix bodies that could drift apart.
    ///
    /// Every path produces a verdict. That is the R6 rule: "we could not check" is a refusal, never a
    /// passthrough. The three refusal reasons stay distinct because the player action differs - install the
    /// plugin / retry in a moment / tell the owner - and only the first one is the peer's fault.
    /// </summary>
    internal static class HandshakeReadHook
    {
        /// <summary>
        /// Reads the peer's tail, evaluates it against our own table, and records exactly one verdict.
        ///
        /// Returns a verdict in every case; the return value is only false when the reader was unusable,
        /// which is itself a refusal. A machine that has not built its index yet used to be let through as
        /// "our failure, not the peer's" (design 7.4); R6 forbids that - an unchecked peer is an unchecked
        /// peer - so it now refuses with retryable wording that does not blame the peer's install.
        /// </summary>
        internal static bool TryJudge(NetPakReader reader, bool isClientSide, out HandshakeVerdict verdict)
        {
            verdict = default(HandshakeVerdict);

            // Not mounted means nobody can be checked on this installation. Refuse, and say so in terms the
            // player can act on (check the log) instead of "install UnboundID", which they already did.
            if (!HandshakeSession.GateArmed)
            {
                verdict = HandshakeSession.GateNotArmedVerdict(isClientSide);
                HandshakeSession.RecordVerdict(verdict, isClientSide);
                return false;
            }

            HandshakeSessionTable local = HandshakeSession.EnsureLocalTable();
            if (local == null)
            {
                verdict = HandshakeSession.NotReadyVerdict();
                HandshakeSession.RecordVerdict(verdict, isClientSide);
                return false;
            }

            HandshakeTailReader.TailReadResult tail = HandshakeTailReader.TryReadTail(reader);
            if (tail.HasPayload)
            {
                HandshakeSession.RecordRequestReceived();
            }

            HandshakePayloadContents? peer = tail.HasPayload
                ? new HandshakePayloadContents?(tail.Contents)
                : (HandshakePayloadContents?)null;

            verdict = isClientSide
                ? HandshakeSession.EvaluateAsClient(peer, tail.Failure, local, HandshakeSession.LocalVersion)
                : HandshakeSession.Evaluate(peer, tail.Failure, local, HandshakeSession.LocalVersion);

            HandshakeSession.RecordVerdict(verdict, isClientSide);
            return true;
        }

        /// <summary>
        /// Server-side refusal. <c>Provider.reject</c> is public static on both the client and the dedicated
        /// server assembly (verified by recon), so this needs no reflection.
        ///
        /// Wrapped because a refusal that throws would leave the connection in whatever state the exception
        /// interrupted; a logged failure plus vanilla's own timeout is strictly better than an escaped
        /// exception on the network thread.
        /// </summary>
        internal static void RejectOnServer(ITransportConnection transportConnection, string explanation)
        {
            try
            {
                Provider.reject(transportConnection, ESteamRejection.PLUGIN, explanation);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("handshake server reject failed - " + exception.Message);
            }
        }

        /// <summary>
        /// Client-side refusal. Sets the failure info the connection menu reads and asks the provider to
        /// disconnect; <c>RequestDisconnect</c> internally resets <c>isWaitingForConnectResponse</c>, so the
        /// player does not sit on a spinner.
        ///
        /// The properties are used rather than the backing fields because
        /// <c>_connectionFailureReason</c> is internal while <c>connectionFailureReason</c> is public; going
        /// through the property keeps this working on both assemblies.
        /// </summary>
        internal static void RefuseOnClient(string explanation)
        {
            try
            {
                Provider.connectionFailureInfo = ESteamConnectionFailureInfo.PLUGIN;
                Provider.connectionFailureReason = explanation;
                Provider.RequestDisconnect(explanation);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("handshake client refusal failed - " + exception.Message);
            }
        }
    }
}

namespace UnboundID.Patches
{
    /// <summary>
    /// Server side read hook on <c>ServerMessageHandler_ReadyToConnect.ReadMessage</c>.
    ///
    /// A Prefix returning <c>false</c> is what makes R6 enforceable: the vanilla body reads twenty-odd fields,
    /// runs the whole validation chain, adds the player to <c>Provider.pending</c> and calls
    /// <c>verifyNextPlayerInQueue</c>. A Postfix would run after all of that, so a rejected player would
    /// already have occupied a queue slot and been sent a Verify packet. Returning false skips the body
    /// entirely, which is exactly "this connection ends before it becomes a pending player".
    ///
    /// The hook never reads a single vanilla field, so it does not care that the client and server bodies
    /// hash differently (the server has extra PlayerHashValidation calls): it reads the tail payload out of
    /// band from the segment buffer and leaves every reader field exactly as it found it.
    /// </summary>
    [HarmonyPatch]
    internal static class HandshakeServerReadPatch
    {
        /// <summary>
        /// Resolved by name because <c>ServerMessageHandler_ReadyToConnect</c> is internal to the game
        /// assembly. Returning null makes Harmony report a hard failure for this class alone rather than
        /// binding to something we did not mean.
        /// </summary>
        [HarmonyTargetMethod]
        internal static MethodBase TargetMethod()
        {
            Type handler = AccessTools.TypeByName("SDG.Unturned.ServerMessageHandler_ReadyToConnect");
            if (handler == null)
            {
                return null;
            }

            return AccessTools.Method(handler, "ReadMessage",
                new Type[] { typeof(ITransportConnection), typeof(NetPakReader) });
        }

        /// <summary>
        /// Returns false only when the peer is refused. Anything else - including our own failure to judge -
        /// ends in a refusal, because R6 admits nobody unverified.
        /// </summary>
        [HarmonyPrefix]
        internal static bool Prefix(ITransportConnection transportConnection, NetPakReader reader)
        {
            HandshakeVerdict verdict;
            try
            {
                HandshakeReadHook.TryJudge(reader, false, out verdict);
            }
            catch (Exception exception)
            {
                // Our own bug. It is still a refusal: admitting a peer nobody checked is the exact conflict
                // this product exists to remove. The wording is retryable and does not blame the peer.
                verdict = HandshakeSession.ExceptionVerdict(exception);
                HandshakeSession.RecordVerdict(verdict, false);
                UnboundIDPlugin.SafeLogWarning("handshake server read hook failed - " + exception.Message);
            }

            if (verdict.IsAgreed)
            {
                return true;
            }

            HandshakeReadHook.RejectOnServer(transportConnection, verdict.Explanation);
            return false;
        }
    }
}

namespace UnboundID.Patches
{
    /// <summary>
    /// Client side read hook on <c>ClientMessageHandler_Verify.ReadMessage</c>.
    ///
    /// The vanilla body reads NOTHING from the reader - it opens a Steam auth ticket and immediately sends
    /// an Authenticate message. That is why the payload has to be read here: there is no vanilla read to
    /// piggyback on.
    ///
    /// On a refusal this Prefix returns FALSE, so the vanilla body never runs. Returning true looked
    /// harmless ("the disconnect was already requested anyway"), but the vanilla body does two things that
    /// hurt: it opens a Steam auth ticket whose failure overwrites <c>ConnectionFailureInfo</c> with
    /// AUTH_EMPTY and destroys the PLUGIN reason the player needs to read, and on success it sends
    /// Authenticate and arms the authentication wait flag, leaving the state machine waiting for a reply a
    /// disconnecting connection will never deliver. Skipping is safe because <c>Provider.RequestDisconnect</c>
    /// reaches <c>Provider.disconnect()</c>, which clears <c>isWaitingForConnectResponse</c> itself - the one
    /// vanilla statement we skip is redundant on this path.
    /// </summary>
    [HarmonyPatch]
    internal static class HandshakeClientReadPatch
    {
        [HarmonyTargetMethod]
        internal static MethodBase TargetMethod()
        {
            Type handler = AccessTools.TypeByName("SDG.Unturned.ClientMessageHandler_Verify");
            if (handler == null)
            {
                return null;
            }

            return AccessTools.Method(handler, "ReadMessage", new Type[] { typeof(NetPakReader) });
        }

        /// <summary>
        /// Returns false when this client must not go on with the connection, so the vanilla Verify body is
        /// skipped: see the type summary. A false return is a decision about the connection and never a
        /// failure of ours - everything we could not judge is turned into a refusal by the hook before we
        /// get here.
        /// </summary>
        [HarmonyPrefix]
        internal static bool Prefix(NetPakReader reader)
        {
            HandshakeVerdict verdict;
            try
            {
                HandshakeReadHook.TryJudge(reader, true, out verdict);
            }
            catch (Exception exception)
            {
                verdict = HandshakeSession.ExceptionVerdict(exception);
                HandshakeSession.RecordVerdict(verdict, true);
                UnboundIDPlugin.SafeLogWarning("handshake client read hook failed - " + exception.Message);
            }

            if (verdict.IsAgreed)
            {
                return true;
            }

            HandshakeReadHook.RefuseOnClient(verdict.Explanation);
            return false;
        }
    }
}
