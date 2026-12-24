using System;
using System.Reflection;
using HarmonyLib;
using SDG.NetTransport;
using SDG.NetPak;
using SDG.Unturned;
using UnboundID.Handshake;

namespace UnboundID.Patches
{
    /// <summary>
    /// Layer 3 of the R6 gate: the connection entry point.
    ///
    /// The three layers check each other in a ring, which is the only arrangement that survives any ONE of
    /// them failing to mount:
    ///  - layer 1 (read hooks) gone  -> layer 2 sees <c>ReadHooksMounted == false</c> and refuses the packet;
    ///  - layer 2 (packet gate) gone -> layer 3 sees <c>NetIntakeMounted == false</c> and refuses the join;
    ///  - layer 3 (entry check) gone -> <c>Plugin</c> cannot confirm all three, disarms the gate, and layer 2
    ///    then refuses every packet because the gate is not armed.
    /// Every link costs one volatile read. None of them parses a payload, takes a lock, or reflects at runtime.
    /// </summary>
    internal static class HandshakeEntryGate
    {
        internal static bool AllowEntry(bool isClientSide, out HandshakeVerdict verdict)
        {
            try
            {
                return HandshakeSession.TryPassEntryGate(isClientSide, out verdict);
            }
            catch (Exception exception)
            {
                verdict = HandshakeSession.ExceptionVerdict(exception);
                HandshakeSession.RecordVerdict(verdict, isClientSide);
                UnboundIDPlugin.SafeLogWarning("handshake entry gate failed - " + exception.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// Server side of layer 3, on the same vanilla read that carries the handshake. It runs before the
    /// negotiation logic so a missing packet gate is reported as a missing packet gate, not as a peer whose
    /// table did not match.
    /// </summary>
    [HarmonyPatch]
    internal static class HandshakeServerEntryCheckPatch
    {
        [HarmonyTargetMethod]
        internal static MethodBase TargetMethod()
        {
            Type handler = AccessTools.TypeByName("SDG.Unturned.ServerMessageHandler_ReadyToConnect");
            if (handler == null)
            {
                return null;
            }

            return AccessTools.Method(handler, "ReadMessage", new Type[]
            {
                typeof(ITransportConnection), typeof(NetPakReader)
            });
        }

        [HarmonyPrefix]
        internal static bool Prefix(ITransportConnection transportConnection)
        {
            HandshakeVerdict verdict;
            if (HandshakeEntryGate.AllowEntry(false, out verdict))
            {
                return true;
            }

            HandshakeReadHook.RejectOnServer(transportConnection, verdict.Explanation);
            return false;
        }
    }

    /// <summary>
    /// Client side of layer 3, on the one call that starts an outbound connection. Refusing HERE means the
    /// client never half-connects: no transport teardown, no half-initialised Provider state, no waiting for
    /// a reply that would be judged by a gate we know is missing.
    /// </summary>
    [HarmonyPatch]
    internal static class HandshakeClientEntryCheckPatch
    {
        [HarmonyTargetMethod]
        internal static MethodBase TargetMethod()
        {
            Type provider = AccessTools.TypeByName("SDG.Unturned.Provider");
            if (provider == null)
            {
                return null;
            }

            return AccessTools.Method(provider, "connect", new Type[]
            {
                typeof(ServerConnectParameters), typeof(SteamServerAdvertisement), typeof(System.Collections.Generic.List<Steamworks.PublishedFileId_t>)
            });
        }

        [HarmonyPrefix]
        internal static bool Prefix()
        {
            HandshakeVerdict verdict;
            if (HandshakeEntryGate.AllowEntry(true, out verdict))
            {
                return true;
            }

            // The player pressed Connect and nothing happened yet, so the fault has to be made visible right
            // here. The dashboard only reads ConnectionFailureInfo after a disconnect has already returned
            // them to the menu, which is exactly the path we are preventing.
            RefuseBeforeConnecting(verdict.Explanation);
            return false;
        }

        private static void RefuseBeforeConnecting(string explanation)
        {
            try
            {
                Provider.connectionFailureInfo = ESteamConnectionFailureInfo.PLUGIN;
                Provider.connectionFailureReason = explanation;
                MenuUI.alert(explanation);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("handshake client entry refusal could not be shown - " + exception.Message);
            }
        }
    }
}
