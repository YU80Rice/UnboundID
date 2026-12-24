using System;
using System.Reflection;
using HarmonyLib;
using SDG.NetTransport;
using SDG.Unturned;
using UnboundID.Handshake;

namespace UnboundID.Patches
{
    /// <summary>
    /// Layer 2 of the R6 gate: a check that runs before ANY inbound packet is handed to a message handler.
    ///
    /// Why this layer has to exist: layer 1 (the two handshake read hooks) can fail to mount - a renamed
    /// vanilla type, a Harmony clash, a broken install. When that happens the vanilla handler runs unchecked,
    /// and the connection is admitted as if both sides matched. The read hooks cannot catch their own absence,
    /// because the code that would notice is inside the hook that is not there.
    ///
    /// This layer notices. It sits on the packet entry point, which vanilla always calls, and it answers one
    /// question with one volatile flag: "are the read hooks mounted?" Under R6 the answer "I do not know" is a
    /// refusal, so a false answer rejects the connection with wording that points at the log.
    ///
    /// Cost: two volatile reads per packet, no locks, no reflection, no payload parsing. Everything expensive
    /// stays in layer 1, which runs once per connection.
    /// </summary>
    internal static class HandshakeIntakeGate
    {
        /// <summary>
        /// Decides whether this packet may proceed. Returns false when the connection must be refused.
        /// An exception here is NOT swallowed into a passthrough: R6 admits nobody we could not check, and
        /// the transparency baseline constrains the item-data path, not the front door.
        /// </summary>
        internal static bool AllowPacket(bool isClientSide, out HandshakeVerdict verdict)
        {
            try
            {
                return HandshakeSession.TryPassIntakeGate(isClientSide, out verdict);
            }
            catch (Exception exception)
            {
                verdict = HandshakeSession.ExceptionVerdict(exception);
                HandshakeSession.RecordVerdict(verdict, isClientSide);
                UnboundIDPlugin.SafeLogWarning("handshake intake gate failed - " + exception.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// Server side of layer 2. Vanilla calls <c>NetMessages.ReceiveMessageFromClient</c> for every packet that
    /// arrives from a client, before it dispatches on the message id, so this is the earliest point at which a
    /// refusal is still cheap and still meaningful.
    ///
    /// The reflection below is not gold-plating: <c>NetMessages</c> is internal, so the attribute form cannot
    /// name it, and a string type name would be resolved inside 0Harmony's own assembly and fail with
    /// TypeLoadException. TargetMethod is the only route that works against the real assembly.
    /// </summary>
    [HarmonyPatch]
    internal static class HandshakeNetIntakeServerPatch
    {
        [HarmonyTargetMethod]
        internal static MethodBase TargetMethod()
        {
            Type netMessages = AccessTools.TypeByName("SDG.Unturned.NetMessages");
            if (netMessages == null)
            {
                return null;
            }

            return AccessTools.Method(netMessages, "ReceiveMessageFromClient", new Type[]
            {
                typeof(ITransportConnection), typeof(byte[]), typeof(int), typeof(int)
            });
        }

        [HarmonyPrefix]
        internal static bool Prefix(object[] __args)
        {
            HandshakeVerdict verdict;
            if (HandshakeIntakeGate.AllowPacket(false, out verdict))
            {
                return true;
            }

            ITransportConnection transportConnection = (__args != null && __args.Length > 0)
                ? __args[0] as ITransportConnection
                : null;
            if (transportConnection != null)
            {
                HandshakeReadHook.RejectOnServer(transportConnection, verdict.Explanation);
            }

            return false;
        }
    }

    /// <summary>
    /// Client side of layer 2. <c>NetMessages.ReceiveMessageFromServer</c> has no transport connection
    /// parameter, so a refusal is expressed the way every other client-side refusal is: leave a reason the
    /// disconnect screen can display, then ask Provider to disconnect.
    /// </summary>
    [HarmonyPatch]
    internal static class HandshakeNetIntakeClientPatch
    {
        [HarmonyTargetMethod]
        internal static MethodBase TargetMethod()
        {
            Type netMessages = AccessTools.TypeByName("SDG.Unturned.NetMessages");
            if (netMessages == null)
            {
                return null;
            }

            return AccessTools.Method(netMessages, "ReceiveMessageFromServer", new Type[]
            {
                typeof(byte[]), typeof(int), typeof(int)
            });
        }

        [HarmonyPrefix]
        internal static bool Prefix()
        {
            HandshakeVerdict verdict;
            if (HandshakeIntakeGate.AllowPacket(true, out verdict))
            {
                return true;
            }

            HandshakeReadHook.RefuseOnClient(verdict.Explanation);
            return false;
        }
    }
}
