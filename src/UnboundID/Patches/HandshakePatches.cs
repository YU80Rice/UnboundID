using System;
using System.Reflection;
using HarmonyLib;
using SDG.NetPak;
using SDG.Unturned;
using UnboundID.Handshake;

namespace UnboundID.Patches
{
    /// <summary>
    /// Wraps a vanilla <c>ClientWriteHandler</c> so our payload is appended AFTER the original callback has
    /// written every vanilla field, and before <c>NetMessages</c> flushes the writer.
    ///
    /// The delegate type itself is internal to the game assembly, so it cannot be named here. That is why the
    /// patch is declared with a bare <c>[HarmonyPatch]</c> plus a reflected <c>TargetMethod</c>, and why the
    /// callback is swapped through a <c>ref object</c> parameter: Harmony writes the boxed delegate back into
    /// the argument slot, which is the only way to replace a parameter whose type we cannot reference.
    ///
    /// Appending through <c>WriteBytes</c> (not by writing into <c>writer.buffer</c> directly) matters: that
    /// method aligns the bit scratch and flushes it first, so the payload is byte aligned regardless of where
    /// the vanilla callback stopped.
    /// </summary>
    internal sealed class HandshakeAppender
    {
        private readonly Delegate original;
        private readonly byte[] payload;

        internal HandshakeAppender(Delegate originalCallback, byte[] payloadBytes)
        {
            original = originalCallback;
            payload = payloadBytes;
        }

        internal int AppendedCount;

        /// <summary>
        /// Matches the vanilla handler signature exactly: <c>void (NetPakWriter)</c>. The delegate is created
        /// with <see cref="Delegate.CreateDelegate(Type, object, MethodInfo)"/> against this method, so the
        /// parameter type must stay <c>NetPakWriter</c>.
        /// </summary>
        internal void Invoke(NetPakWriter writer)
        {
            if (original != null)
            {
                original.DynamicInvoke(new object[] { writer });
            }

            if (payload != null && payload.Length > 0 && writer != null)
            {
                writer.WriteBytes(payload, payload.Length);
                AppendedCount++;
            }
        }
    }

    /// <summary>
    /// Shared plumbing for the two write-side hooks. Keeping the "should we append at all" decision here means
    /// the two patches cannot disagree about when an outgoing message is ours to touch.
    /// </summary>
    internal static class HandshakeWriteHook
    {
        /// <summary>
        /// Replaces <paramref name="callback"/> with an appender, or leaves it untouched. Returns the delegate
        /// that must be stored back into the argument slot (the original when nothing is appended), so the
        /// caller does not have to branch.
        ///
        /// Every early exit returns the original delegate unchanged: a message we have nothing to say about
        /// must leave the process with the exact bytes vanilla would have produced.
        /// </summary>
        internal static object WrapOrKeep(object callback, byte[] payload)
        {
            if (callback == null || payload == null || payload.Length == 0)
            {
                return callback;
            }

            Delegate originalDelegate = callback as Delegate;
            if (originalDelegate == null)
            {
                return callback;
            }

            try
            {
                MethodInfo invoke = typeof(HandshakeAppender).GetMethod("Invoke",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (invoke == null)
                {
                    return callback;
                }

                HandshakeAppender appender = new HandshakeAppender(originalDelegate, payload);
                Delegate replacement = Delegate.CreateDelegate(originalDelegate.GetType(), appender, invoke);
                if (replacement == null)
                {
                    return callback;
                }

                return replacement;
            }
            catch (Exception)
            {
                // Failing to wrap is not a reason to disturb the message: send it vanilla.
                return callback;
            }
        }
    }
}

namespace UnboundID.Patches
{
    /// <summary>
    /// Client side write hook: appends our request payload to the ReadyToConnect message.
    ///
    /// Only ReadyToConnect is touched. This is not an optimisation - <c>ClientMessageHandler_Verify.ReadMessage</c>
    /// sends an Authenticate message from inside its own body, so a hook that appended to "whatever goes out
    /// while a handshake is in flight" would corrupt that message with our 100 bytes.
    /// </summary>
    [HarmonyPatch]
    internal static class HandshakeClientSendPatch
    {
        /// <summary>
        /// Resolved by name because <c>SDG.Unturned.NetMessages</c> is internal to the game assembly and cannot
        /// appear in a typeof expression. Returning null makes Harmony report a hard failure instead of
        /// silently patching the wrong member.
        /// </summary>
        [HarmonyTargetMethod]
        internal static MethodBase TargetMethod()
        {
            return HandshakeTargets.FindSendMessageToServer();
        }

        /// <summary>
        /// <c>__2</c> is the callback (third parameter). It is typed <c>object</c> because the real type,
        /// <c>NetMessages.ClientWriteHandler</c>, is internal; Harmony boxes it and writes our replacement back.
        /// </summary>
        [HarmonyPrefix]
        internal static void Prefix(EServerMessage index, ref object __2)
        {
            if (index != EServerMessage.ReadyToConnect)
            {
                HandshakeSession.RecordSkippedWrongIndex();
                return;
            }

            try
            {
                byte[] payload = HandshakeSession.BuildPayload();
                if (payload == null)
                {
                    return;
                }

                __2 = HandshakeWriteHook.WrapOrKeep(__2, payload);
                HandshakeSession.RecordRequestSent();
            }
            catch (Exception exception)
            {
                // Our own failure: leave the message vanilla and record it. Never rewrite a message we could
                // not prepare properly.
                HandshakeSession.RecordHandshakeException();
                UnboundIDPlugin.SafeLogWarning("handshake client write hook failed - " + exception.Message);
            }
        }
    }

    /// <summary>
    /// Server side write hook: appends the verdict payload to the Verify message.
    ///
    /// Verify is the one message whose vanilla callback is empty (<c>(NetPakWriter writer) =&gt; { }</c>), so
    /// appending is safe by construction: there is no vanilla bytes-after which to shift.
    /// </summary>
    [HarmonyPatch]
    internal static class HandshakeServerSendPatch
    {
        [HarmonyTargetMethod]
        internal static MethodBase TargetMethod()
        {
            return HandshakeTargets.FindSendMessageToClient();
        }

        /// <summary><c>__3</c> is the callback (fourth parameter); see the client patch for why it is object.</summary>
        [HarmonyPrefix]
        internal static void Prefix(EClientMessage index, ref object __3)
        {
            if (index != EClientMessage.Verify)
            {
                HandshakeSession.RecordSkippedWrongIndex();
                return;
            }

            try
            {
                byte[] payload = HandshakeSession.BuildPayload();
                if (payload == null)
                {
                    return;
                }

                __3 = HandshakeWriteHook.WrapOrKeep(__3, payload);
                HandshakeSession.RecordVerdictSent();
            }
            catch (Exception exception)
            {
                HandshakeSession.RecordHandshakeException();
                UnboundIDPlugin.SafeLogWarning("handshake server write hook failed - " + exception.Message);
            }
        }
    }
}

namespace UnboundID.Patches
{
    /// <summary>
    /// Locates the two <c>NetMessages</c> send methods without naming their callback parameter type.
    ///
    /// <c>SDG.Unturned.NetMessages</c> is internal, and so is the nested delegate <c>ClientWriteHandler</c>
    /// that the callbacks are typed as. A <c>typeof</c> expression is therefore impossible, and
    /// <see cref="AccessTools.Method(Type, string, Type[])"/> cannot express "whatever that delegate is".
    /// Matching on the leading parameter shape instead keeps the search exact: both methods are unique on
    /// (index enum, reliability, [...], callback) and nothing else in the class has that prefix.
    ///
    /// Returning null on a miss is intentional: Harmony then reports a hard patch failure for this class only
    /// (PatchSafelyStatic logs and continues), instead of silently binding to an overload we did not mean.
    /// </summary>
    internal static class HandshakeTargets
    {
        internal static MethodBase FindSendMessageToServer()
        {
            // D11: the 3-argument overload sends on the client's own connection, which the body reads from
            // Provider.clientTransport; there is no transport parameter to pin. Asking for one at position 0
            // (the shipped defect) matched nothing, Find returned null, Harmony skipped this class, and the
            // real client silently stopped appending its payload -- so every server rejected it as
            // "no payload". -1 states the shape: this overload must declare no ITransportConnection at all.
            return Find("SendMessageToServer", 3, -1);
        }

        internal static MethodBase FindSendMessageToClient()
        {
            return Find("SendMessageToClient", 4, 2);
        }

        /// <summary>
        /// <paramref name="parameterCount"/> is the exact arity; <paramref name="transportIndex"/> is the
        /// position of the <c>ITransportConnection</c> parameter, or -1 when the overload has none. Both are
        /// checked so a future overload cannot be picked by accident.
        /// </summary>
        private static MethodBase Find(string methodName, int parameterCount, int transportIndex)
        {
            Type netMessages = AccessTools.TypeByName("SDG.Unturned.NetMessages");
            if (netMessages == null)
            {
                return null;
            }

            MethodInfo[] candidates = netMessages.GetMethods(
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

            MethodBase found = null;
            int matchCount = 0;
            for (int i = 0; i < candidates.Length; i++)
            {
                MethodInfo candidate = candidates[i];
                if (!string.Equals(candidate.Name, methodName, StringComparison.Ordinal))
                {
                    continue;
                }

                ParameterInfo[] parameters = candidate.GetParameters();
                if (parameters.Length != parameterCount)
                {
                    continue;
                }

                // The last parameter is the callback delegate. Its type is internal, but that is fine: we
                // only ever need to know that it IS a delegate, because the patch replaces a boxed instance.
                Type callbackType = parameters[parameterCount - 1].ParameterType;
                if (callbackType == null || !typeof(Delegate).IsAssignableFrom(callbackType))
                {
                    continue;
                }

                if (transportIndex >= 0)
                {
                    if (parameters.Length <= transportIndex)
                    {
                        continue;
                    }

                    if (parameters[transportIndex].ParameterType != typeof(SDG.NetTransport.ITransportConnection))
                    {
                        continue;
                    }
                }
                else if (DeclaresTransport(parameters))
                {
                    // -1 promised the overload has no transport; enforce it, so a future signature change
                    // fails here instead of appending the payload to the wrong member.
                    continue;
                }

                found = candidate;
                matchCount++;
            }

            return matchCount == 1 ? found : null;
        }

        private static bool DeclaresTransport(ParameterInfo[] parameters)
        {
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].ParameterType == typeof(SDG.NetTransport.ITransportConnection))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
