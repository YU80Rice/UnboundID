using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SDG.NetPak;
using SDG.Unturned;
using UnboundID.Handshake;
using UnboundID.Net;

namespace UnboundID.Patches
{
    /// <summary>
    /// W4 read side (design §3.2 / §3.3 / §3.4 / §3.5): the four client-side batch targets.
    ///
    /// #13a ReceiveMultipleBarricades - collects the read loop's real facts, then parses the tail at the
    ///     loop's ACTUAL stop point (never a recomputed index).
    /// #13b AddInstantiation         - keeps the item actually inserted, so the tail can map back to it.
    /// #14  spawnBarricade           - takes the ticket for this exact state and pushes a spawn scope.
    /// #15b updateState@IL_03DF      - relays one bulk display authorisation into the delivery hop.
    /// </summary>
    internal static class W4ReadSidePatches
    {
        // ---------------------------------------------------------------------------------------
        // #13a: ReceiveMultipleBarricades(ref ClientInvocationContext)
        // ---------------------------------------------------------------------------------------

        [HarmonyPatch(typeof(BarricadeManager), "ReceiveMultipleBarricades")]
        internal static class BarricadeManagerReceiveMultiplePatch
        {
            [HarmonyPrefix]
            internal static void Prefix(out CarrierBatchBarricade.InboundScope __state)
            {
                __state = CarrierBatchBarricade.BeginInbound();
            }

            [HarmonyTranspiler]
            internal static IEnumerable<CodeInstruction> Transpiler(
                IEnumerable<CodeInstruction> instructions, MethodBase original)
            {
                return W4TranspilerShared.RewriteReceiveMultiple(instructions, original);
            }

            [HarmonyPostfix]
            internal static void Postfix(CarrierBatchBarricade.InboundScope __state)
            {
                if (__state == null)
                {
                    return;
                }

                try
                {
                    // Counting never happened -> not a tail-carrying package at all.
                    if (!__state.CountObserved)
                    {
                        CarrierBatchBarricade.RecordInboundTailAbsent();
                        return;
                    }

                    // Empty batch carries no tail; the vanilla empty branch skips ReadFloat entirely.
                    if (__state.Count == 0)
                    {
                        CarrierBatchBarricade.RecordInboundTailAbsent();
                        return;
                    }

                    // Design §21.2: any precondition failure is REJECTED (a read we could not complete is
                    // not the peer telling us it carried nothing), and it returns WITHOUT parsing a tail.
                    int expectedBodyReads = 5 + 9 * __state.Count;
                    if (__state.ProbeUnavailable
                        || !__state.StopRecorded
                        || !__state.BodyReadsAllOk
                        || __state.BodyReadsSeen != expectedBodyReads
                        || __state.Enqueued != __state.Count
                        || !__state.LoopCompleted)
                    {
                        CarrierBatchBarricade.RecordInboundTailRejected();
                        return;
                    }

                    int bodyEndBit = __state.StopByteIndex * 8 - __state.StopScratchBits;
                    if (bodyEndBit < 0 || bodyEndBit > __state.BufferLength * 8)
                    {
                        CarrierBatchBarricade.RecordInboundTailRejected();
                        return;
                    }

                    int padBits = (8 - (bodyEndBit & 7)) & 7;
                    for (int b = 0; b < padBits; b++)
                    {
                        int bit = bodyEndBit + b;
                        int byteIndex = bit >> 3;
                        if (byteIndex >= __state.BufferLength
                            || (__state.RawBuffer[byteIndex] & (1 << (bit & 7))) != 0)
                        {
                            CarrierBatchBarricade.RecordInboundTailRejected();
                            return;
                        }
                    }

                    int tailStartByte = (bodyEndBit + padBits) / 8;
                    int tailBytes = __state.BufferLength - tailStartByte;
                    if (tailBytes == 0)
                    {
                        CarrierBatchBarricade.RecordInboundTailAbsent();
                        return;
                    }

                    if (tailBytes < WireIdentityTail.OverheadBytes)
                    {
                        CarrierBatchBarricade.RecordInboundTailRejected();
                        return;
                    }

                    int payload = tailBytes - WireIdentityTail.OverheadBytes;
                    if (payload % WireIdentityTail.EntryBytes != 0)
                    {
                        CarrierBatchBarricade.RecordInboundTailRejected();
                        return;
                    }

                    int k = payload / WireIdentityTail.EntryBytes;
                    if (k < 1 || k > WireIdentityTail.MaxBindings)
                    {
                        CarrierBatchBarricade.RecordInboundTailRejected();
                        return;
                    }

                    List<WireIdentityBinding> bindings;
                    if (!WireIdentityTail.TryReadExact(
                            __state.RawBuffer, tailStartByte, __state.BufferLength, k, out bindings)
                        || bindings == null || bindings.Count != k)
                    {
                        CarrierBatchBarricade.RecordInboundTailRejected();
                        return;
                    }

                    CarrierBatchBarricade.RegisterBatch(__state, bindings);
                }
                catch (Exception exception)
                {
                    UnboundIDPlugin.SafeLogWarning("#13a postfix failed: " + exception);
                    CarrierBatchBarricade.RecordInboundTailRejected();
                }
                finally
                {
                    CarrierBatchBarricade.EndInbound(__state);
                }
            }

            [HarmonyFinalizer]
            internal static void Finalizer(Exception __exception, CarrierBatchBarricade.InboundScope __state)
            {
                CarrierBatchBarricade.EndInbound(__state);
            }
        }
        // ---------------------------------------------------------------------------------------
        // #13b: PlaceableInstantiationManager.AddInstantiation(ref PlaceableInstantiationParameters)
        // ---------------------------------------------------------------------------------------

        /// <summary>
        /// Design §3.3. PlaceableInstantiationManager is not public in the game assembly, so the target type is
        /// resolved by name at install time (the same pattern the handshake patches use) and the patch is applied
        /// through a manual PatchProcessor rather than a [HarmonyPatch(typeof(...))] attribute.
        /// </summary>
        internal static class PlaceableInstantiationAddPatch
        {
            internal const string TargetTypeName = "SDG.Unturned.PlaceableInstantiationManager";

            [HarmonyPrefix]
            internal static void Prefix(out object __state)
            {
                __state = CarrierBatchBarricade.CurrentInbound;
            }

            /// <summary>Design §3.3: installs the transpiler on the private manager type.</summary>
            internal static bool TryInstall(Harmony harmony)
            {
                Type target = AccessTools.TypeByName(TargetTypeName);
                if (target == null || harmony == null)
                {
                    // FIX-DESIGN-3 §1.3: never fail silently - name what was missing and what WAS resolved.
                    UnboundIDPlugin.SafeLogWarning(
                        "#13b install: target type '" + TargetTypeName + "' resolved=" + (target != null)
                        + " harmony=" + (harmony != null) + "; enqueue hook NOT installed");
                    CarrierBatchBarricade.EnqueueHookReplaced = false;
                    return false;
                }

                MethodInfo original = AccessTools.Method(target, "AddInstantiation");
                MethodInfo transpiler = AccessTools.Method(
                    typeof(PlaceableInstantiationAddPatch), "Transpiler");
                if (original == null || transpiler == null)
                {
                    UnboundIDPlugin.SafeLogWarning(
                        "#13b install: AddInstantiation=" + (original != null)
                        + " Transpiler=" + (transpiler != null) + "; enqueue hook NOT installed");
                    CarrierBatchBarricade.EnqueueHookReplaced = false;
                    return false;
                }

                harmony.Patch(original, transpiler: new HarmonyMethod(transpiler));

                // FIX-DESIGN-4 §2 / review guard: POSITIVE evidence is emitted ONLY when the mount is real.
                //
                // The first version printed this line unconditionally after Harmony.Patch returned, which could
                // produce "mounted ... insertAnchorHit=False" - the owner and Transpiler fields were merely the
                // arguments of this call, not a record of what is actually mounted. That is the same shape of
                // false green this project keeps paying for, so the emission now requires BOTH:
                //   1. the Insert anchor really matched (the flag is only true when exactly one Insert was
                //      replaced - without it the Transpiler left the body untouched and nothing was published);
                //   2. Harmony.GetPatchInfo reports this exact owner AND this exact MethodInfo among the
                //      mounted transpilers, which is the only authoritative "it is on the method" fact.
                //
                // The business return value is unchanged: the caller still gates on EnqueueHookReplaced alone.
                bool anchorHit = CarrierBatchBarricade.EnqueueHookReplaced;
                if (anchorHit && IsTranspilerMountedFor(harmony, original, transpiler))
                {
                    UnboundIDPlugin.SafeLog(
                        "#13b POSITIVE: AddInstantiation mounted"
                        + " owner=" + harmony.Id
                        + " target=" + original.DeclaringType.FullName + "." + original.Name
                        + " transpiler=" + transpiler.DeclaringType.FullName + "." + transpiler.Name
                        + " insertAnchorHit=" + anchorHit);
                }

                return CarrierBatchBarricade.EnqueueHookReplaced;
            }

            [HarmonyTranspiler]
            internal static IEnumerable<CodeInstruction> Transpiler(
                IEnumerable<CodeInstruction> instructions, MethodBase original)
            {
                // Design §3.3 / FIX-DESIGN-2 §3.3: the ONLY anchor is the Insert call. Right after it returns,
                // publish the real parameters struct so the tail can map back to the item.
                //
                // AddInstantiation takes `ref PlaceableInstantiationParameters`, so ldarg.0 pushes a MANAGED
                // POINTER, not a value. A `call` neither dereferences it nor boxes it, so handing it straight to
                // PublishEnqueued(object) is invalid IL - the machine log recorded InvalidProgramException and
                // "Awake failed", which left the whole plugin inert. The value must be dereferenced (ldobj) and
                // lifted (box) before the call.
                CarrierBatchBarricade.EnqueueHookReplaced = false;

                List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
                MethodInfo publish = AccessTools.Method(typeof(CarrierBatchBarricade), "PublishEnqueued");
                if (publish == null)
                {
                    // FIX-DESIGN-4 §1: this early return used to be silent, so a missing helper looked exactly
                    // like "the anchor never matched". Counted as well as logged, so the number is observable
                    // without parsing a message.
                    CarrierBatchBarricade.RecordEnqueueHookMiss(CarrierBatchBarricade.EnqueueMissReason.PublishHelperMissing);
                    UnboundIDPlugin.SafeLogWarning(
                        "#13b miss: PublishEnqueued helper not found; leaving Insert untouched");
                    return codes;
                }

                // The contract type comes from the METHOD SIGNATURE, never from "the first ldobj in the body":
                // those only coincide today, and a wrong type would dereference and box silently instead of
                // failing closed.
                Type parametersType = ResolveByRefParametersType(original);
                if (parametersType == null || !parametersType.IsValueType)
                {
                    // FIX-DESIGN-3 §1.3: name the actual signature so a mismatch is diagnosable from the log
                    // alone instead of requiring another machine round.
                    UnboundIDPlugin.SafeLogWarning(
                        "#13b: AddInstantiation has no single by-ref value-type parameter; leaving Insert untouched. "
                        + DescribeSignatureForDiagnostics(original));
                    CarrierBatchBarricade.RecordEnqueueHookMiss(CarrierBatchBarricade.EnqueueMissReason.ByRefSignatureRejected);
                    CarrierBatchBarricade.EnqueueHookReplaced = false;
                    return new List<CodeInstruction>(instructions);
                }

                int replaced = 0;
                for (int i = 0; i < codes.Count; i++)
                {
                    if (codes[i].opcode != OpCodes.Callvirt && codes[i].opcode != OpCodes.Call)
                    {
                        continue;
                    }

                    MethodInfo callee = codes[i].operand as MethodInfo;
                    if (callee == null || callee.Name != "Insert")
                    {
                        continue;
                    }

                    codes.Insert(i + 1, new CodeInstruction(OpCodes.Ldarg_0));                 // managed pointer
                    codes.Insert(i + 2, new CodeInstruction(OpCodes.Ldobj, parametersType));   // dereference to a value
                    codes.Insert(i + 3, new CodeInstruction(OpCodes.Box, parametersType));     // lift the value
                    codes.Insert(i + 4, new CodeInstruction(OpCodes.Call, publish));           // PublishEnqueued(object)
                    // The vanilla block ends with `i += 2`; this REPLACES that line - it does not stack on top.
                    i += 4;
                    replaced++;
                }

                if (replaced != 1)
                {
                    // FIX-DESIGN-3 §1.3: list the candidate call sites that WERE seen, so "found 0" explains
                    // itself instead of hiding the real anchor shape.
                    UnboundIDPlugin.SafeLogWarning(
                        "#13b: expected exactly 1 Insert, found " + replaced
                        + "; parametersType=" + (parametersType == null ? "null" : parametersType.FullName)
                        + "; " + DescribeDiagnostics(original));
                    CarrierBatchBarricade.RecordEnqueueHookMiss(CarrierBatchBarricade.EnqueueMissReason.InsertAnchorCountMismatch);
                    CarrierBatchBarricade.EnqueueHookReplaced = false;
                    return new List<CodeInstruction>(instructions);
                }

                CarrierBatchBarricade.EnqueueHookReplaced = true;
                return codes;
            }

            /// <summary>
            /// True only when Harmony reports THIS exact owner and THIS exact Transpiler method as mounted on the
            /// target. Reading back what Harmony recorded is the difference between "we called Patch" and "the
            /// patch is there".
            /// </summary>
            private static bool IsTranspilerMountedFor(Harmony harmony, MethodBase original, MethodInfo transpiler)
            {
                if (harmony == null || original == null || transpiler == null)
                {
                    return false;
                }

                try
                {
                    HarmonyLib.Patches info = Harmony.GetPatchInfo(original);
                    if (info == null || info.Transpilers == null)
                    {
                        return false;
                    }

                    foreach (HarmonyLib.Patch patch in info.Transpilers)
                    {
                        if (patch == null)
                        {
                            continue;
                        }

                        if (string.Equals(patch.owner, harmony.Id, StringComparison.Ordinal)
                            && patch.PatchMethod == transpiler)
                        {
                            return true;
                        }
                    }
                }
                catch (Exception)
                {
                    // A reflection failure must not turn into a claim. Silence here means "not proven", which
                    // keeps the POSITIVE line from ever becoming wishful.
                }

                return false;
            }

            /// <summary>
            /// The element type of the ONE by-ref parameter, taken from the method signature.
            ///
            /// AddInstantiation is `static void AddInstantiation(ref PlaceableInstantiationParameters)`. The
            /// struct is PRIVATE to the game assembly, so its type must come from the parameter - never from a
            /// name literal, and never from "the first ldobj in the body", which only coincides today and would
            /// silently dereference the wrong type if the body ever contains another value-type ldobj earlier.
            /// </summary>
            /// <summary>
            /// FIX-DESIGN-3 §1.3: renders the method signature so a failed by-ref check states the actual shape.
            /// </summary>
            private static string DescribeSignatureForDiagnostics(MethodBase original)
            {
                if (original == null)
                {
                    return "signature: <null>";
                }

                ParameterInfo[] parameters = original.GetParameters();
                System.Text.StringBuilder builder = new System.Text.StringBuilder("signature: ");
                builder.Append(original.IsStatic ? "static " : "instance ").Append('(');
                for (int i = 0; i < parameters.Length; i++)
                {
                    if (i > 0) builder.Append(", ");
                    builder.Append(parameters[i].ParameterType.FullName);
                }
                builder.Append(") count=").Append(parameters.Length);
                return builder.ToString();
            }

            /// <summary>
            /// FIX-DESIGN-3 §1.3: lists the call candidates found in the body, so a failed anchor names what the
            /// real IL actually contains.
            /// </summary>
            private static string DescribeDiagnostics(MethodBase original)
            {
                if (original == null)
                {
                    return "candidates: <no MethodBase>";
                }

                // Only REAL observables. An earlier revision reported "calls=" from an empty array and
                // "listed=" from a counter that was never incremented - both were placeholders, and a log full
                // of zeros reads as evidence when it is nothing of the kind. ilBytes is the one number this
                // method can state without decoding tokens.
                //
                // try/catch is kept deliberately: this runs INSIDE the Transpiler, so an escaping exception
                // would take the whole hook install down. Diagnostics must never become a new failure source.
                try
                {
                    MethodBody body = original.GetMethodBody();
                    if (body == null)
                    {
                        return "candidates: <no body>";
                    }

                    byte[] il = body.GetILAsByteArray();
                    return "candidates: ilBytes=" + (il == null ? -1 : il.Length);
                }
                catch (Exception exception)
                {
                    return "candidates: <diagnostics failed: " + exception.GetType().Name + ">";
                }
            }

            private static Type ResolveByRefParametersType(MethodBase original)
            {
                if (original == null || !original.IsStatic)
                {
                    return null;
                }

                ParameterInfo[] parameters = original.GetParameters();
                if (parameters.Length != 1)
                {
                    return null;
                }

                Type declared = parameters[0].ParameterType;
                if (!declared.IsByRef)
                {
                    return null;
                }

                return declared.GetElementType();
            }
        }

        // ---------------------------------------------------------------------------------------
        // #14: BarricadeManager.spawnBarricade (nine parameters, netId is the ninth)
        // ---------------------------------------------------------------------------------------

        [HarmonyPatch(typeof(BarricadeManager), "spawnBarricade")]
        internal static class BarricadeManagerSpawnBarricadePatch
        {
            [HarmonyPrefix]
            internal static void Prefix(
                BarricadeRegion region,
                byte[] state,
                NetId netId,
                out CarrierBatchBarricade.SpawnScope __state)
            {
                CarrierBatchBarricade.InboundRegistration registration;
                bool registered = CarrierBatchBarricade.TryTake(state, region, netId, out registration);

                // Design §16.7: always push a layer. Without a ticket it is a blanketing layer, which hides
                // the outer scope instead of letting a nested spawn borrow the outer authorisation.
                __state = CarrierBatchBarricade.SpawnScopeEnter(registered ? registration : null);
            }

            [HarmonyFinalizer]
            internal static void Finalizer(CarrierBatchBarricade.SpawnScope __state)
            {
                if (__state != null)
                {
                    CarrierBatchBarricade.SpawnScopeExit(__state);
                }
            }
        }
    }

    /// <summary>
    /// Design §7.2 / DE-ADDENDUM-06: the three PlaceableInstantiationManager cancel paths.
    ///
    /// Each takes a typed snapshot of the pending queue in its prefix and cancels exactly the registrations whose
    /// state actually left the queue. Targeted removal by real removed item - never a guessed block range, and
    /// never an enumeration of the weak table (net472's ConditionalWeakTable has no public enumerator).
    /// </summary>
    internal static class PimCancellationPatches
    {
        private const string ManagerTypeName = "SDG.Unturned.PlaceableInstantiationManager";

        /// <summary>Design §7.2: one queued item, captured as the real struct plus its state reference.</summary>
        internal sealed class PendingEntry
        {
            internal readonly byte[] State;
            internal readonly object Raw;

            internal PendingEntry(byte[] state, object raw)
            {
                State = state;
                Raw = raw;
            }
        }

        private static List<PendingEntry> SnapshotPendingQueue()
        {
            List<PendingEntry> copy = new List<PendingEntry>();
            Type manager = AccessTools.TypeByName(ManagerTypeName);
            if (manager == null)
            {
                return copy;
            }

            FieldInfo field = manager.GetField("pendingInstantiations",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            System.Collections.IList pending = field == null ? null : field.GetValue(null) as System.Collections.IList;
            if (pending == null)
            {
                return copy;
            }

            Type parameters = AccessTools.TypeByName("SDG.Unturned.PlaceableInstantiationParameters");
            FieldInfo stateField = parameters == null ? null : parameters.GetField("state",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (stateField == null)
            {
                return copy;
            }

            for (int i = 0; i < pending.Count; i++)
            {
                object raw = pending[i];
                if (raw == null)
                {
                    continue;
                }

                byte[] state = stateField.GetValue(raw) as byte[];
                copy.Add(new PendingEntry(state, raw));
            }

            return copy;
        }

        /// <summary>
        /// Design §7.2: cancels the registrations of the items that are no longer in the queue. Compares the
        /// original state array REFERENCE - that array is the item's physical identity, so no boxing is involved.
        /// </summary>
        private static void CancelRemovedItems(List<PendingEntry> before)
        {
            if (before == null || before.Count == 0)
            {
                return;
            }

            List<PendingEntry> after = SnapshotPendingQueue();
            for (int i = 0; i < before.Count; i++)
            {
                if (before[i].State == null)
                {
                    continue;
                }

                bool stillPresent = false;
                for (int j = 0; j < after.Count; j++)
                {
                    if (ReferenceEquals(after[j].State, before[i].State))
                    {
                        stillPresent = true;
                        break;
                    }
                }

                if (!stillPresent)
                {
                    CarrierBatchBarricade.CancelByStateRef(before[i].State);
                }
            }
        }

        /// <summary>Design §7.2: installs all three cancel hooks on the private manager type.</summary>
        internal static bool TryInstallAll(Harmony harmony)
        {
            Type manager = AccessTools.TypeByName(ManagerTypeName);
            if (manager == null || harmony == null)
            {
                return false;
            }

            bool all = true;
            all &= Install(harmony, manager, "ClearNetworkStuff",
                typeof(PimClearNetworkStuffPatch), null, "Postfix");
            all &= Install(harmony, manager, "CancelInstantiationByNetId",
                typeof(PimCancelByNetIdPatch), "Prefix", "Postfix");
            all &= Install(harmony, manager, "CancelInstantiationsInRegion",
                typeof(PimCancelInRegionPatch), "Prefix", "Postfix");
            return all;
        }

        private static bool Install(Harmony harmony, Type target, string methodName,
            Type patchClass, string prefixName, string postfixName)
        {
            MethodInfo original = AccessTools.Method(target, methodName);
            if (original == null)
            {
                return false;
            }

            MethodInfo postfix = AccessTools.Method(patchClass, postfixName);
            if (postfix == null)
            {
                return false;
            }

            MethodInfo prefix = prefixName == null ? null : AccessTools.Method(patchClass, prefixName);
            if (prefixName != null && prefix == null)
            {
                return false;
            }

            harmony.Patch(original,
                prefix == null ? null : new HarmonyMethod(prefix),
                new HarmonyMethod(postfix));
            return true;
        }
        internal static class PimClearNetworkStuffPatch
        {
            [HarmonyPostfix]
            internal static void Postfix()
            {
                // Design §7.2 / §16.5: clearing the network drops ALL registrations - an item that already left
                // the queue but was never consumed is exactly the case a diff-set cannot see.
                CarrierBatchBarricade.CancelAllRegistrations();
            }
        }

        internal static class PimCancelByNetIdPatch
        {
            [HarmonyPrefix]
            internal static void Prefix(out List<PendingEntry> __state)
            {
                __state = SnapshotPendingQueue();
            }

            [HarmonyPostfix]
            internal static void Postfix(NetId netId, uint netIdBlockSize, List<PendingEntry> __state)
            {
                CancelRemovedItems(__state);
            }
        }

        internal static class PimCancelInRegionPatch
        {
            [HarmonyPrefix]
            internal static void Prefix(out List<PendingEntry> __state)
            {
                __state = SnapshotPendingQueue();
            }

            [HarmonyPostfix]
            internal static void Postfix(object region, uint netIdBlockSize, List<PendingEntry> __state)
            {
                CancelRemovedItems(__state);
            }
        }
    }

    /// <summary>
    /// Shared transpiler bodies for the four W4 targets. Kept separate so the patch classes stay readable and
    /// so the install-time anchor result can be reported per target.
    /// </summary>
    internal static class W4TranspilerShared
    {
internal static IEnumerable<CodeInstruction> RewriteReceiveMultiple(
    IEnumerable<CodeInstruction> instructions, MethodBase original)
{
    CarrierBatchBarricade.CountAnchorReplaced = false;
    var input = new List<CodeInstruction>(instructions);

    IList<LocalVariableInfo> locals;
    try
    {
        MethodBody body = original == null ? null : original.GetMethodBody();
        locals = body == null ? null : body.LocalVariables;
    }
    catch (Exception)
    {
        return RejectReceiveMultiple(input, "cannot read the original local table");
    }

    if (locals == null)
        return RejectReceiveMultiple(input, "missing original local table");

    int readerSlot = -1;
    foreach (LocalVariableInfo local in locals)
    {
        if (local.LocalType != typeof(NetPakReader)) continue;
        if (readerSlot >= 0)
            return RejectReceiveMultiple(input, "ambiguous NetPakReader local");
        readerSlot = local.LocalIndex;
    }

    MethodInfo countReadHook = AccessTools.Method(
        typeof(CarrierBatchBarricade), "RememberInboundCountRead", new[] { typeof(bool) });
    MethodInfo countValueHook = AccessTools.Method(
        typeof(CarrierBatchBarricade), "RememberInboundCountValue", new[] { typeof(ushort) });
    MethodInfo bodyHook = AccessTools.Method(
        typeof(CarrierBatchBarricade), "RememberBodyReadOk", new[] { typeof(bool) });
    MethodInfo stopHook = AccessTools.Method(
        typeof(CarrierBatchBarricade), "RememberInboundStop", new[] { typeof(NetPakReader) });

    if (readerSlot < 0 || countReadHook == null || countValueHook == null
        || bodyHook == null || stopHook == null)
        return RejectReceiveMultiple(input, "reader local or hook unavailable");

    int countCall = -1;
    int countLoad = -1;
    int normalRet = -1;
    var bodyCalls = new HashSet<int>();

    for (int i = 0; i < input.Count; i++)
    {
        CodeInstruction code = input[i];
        if (i >= 2 && code.opcode == OpCodes.Ret
            && input[i - 2].opcode == OpCodes.Ldc_I4_0
            && input[i - 1].opcode == OpCodes.Stsfld)
        {
            FieldInfo field = input[i - 1].operand as FieldInfo;
            if (field != null && field.DeclaringType == typeof(Level)
                && field.Name == "isLoadingBarricades" && field.FieldType == typeof(bool))
            {
                if (normalRet >= 0 || HasReceiveBoundary(code))
                    return RejectReceiveMultiple(input, "ambiguous or targeted normal ret");
                normalRet = i;
            }
        }

        MethodInfo read = code.operand as MethodInfo;
        if (read == null) continue;
        bool isCount = read.Name == "ReadUInt16";
        if (!isCount && !IsBodyReadName(read.Name)) continue;

        if ((code.opcode != OpCodes.Call && code.opcode != OpCodes.Callvirt)
            || read.ReturnType != typeof(bool)
            || i + 1 >= input.Count || input[i + 1].opcode != OpCodes.Pop
            || HasReceiveBoundary(input[i + 1])
            || (code.blocks != null && code.blocks.Count != 0))
            return RejectReceiveMultiple(input, "unexpected read stack shape: " + read.Name);

        if (!isCount)
        {
            bodyCalls.Add(i);
            continue;
        }

        if (countCall >= 0 || i == 0 || i + 2 >= input.Count)
            return RejectReceiveMultiple(input, "missing or duplicate count anchor");

        CodeInstruction address = input[i - 1];
        CodeInstruction reload = input[i + 2];
        LocalVariableInfo addrLocal = address.operand as LocalVariableInfo;
        LocalVariableInfo loadLocal = reload.operand as LocalVariableInfo;
        ParameterInfo[] parameters = read.GetParameters();

        if ((address.opcode != OpCodes.Ldloca_S && address.opcode != OpCodes.Ldloca)
            || (reload.opcode != OpCodes.Ldloc_S && reload.opcode != OpCodes.Ldloc)
            || parameters.Length == 0
            || parameters[parameters.Length - 1].ParameterType != typeof(ushort).MakeByRefType()
            || addrLocal == null || loadLocal == null
            || addrLocal.LocalIndex != loadLocal.LocalIndex
            || addrLocal.LocalIndex < 0 || addrLocal.LocalIndex >= locals.Count
            || locals[addrLocal.LocalIndex].LocalIndex != addrLocal.LocalIndex
            || locals[addrLocal.LocalIndex].LocalType != typeof(ushort)
            || HasReceiveBoundary(reload))
            return RejectReceiveMultiple(input, "count address and reload do not match");

        countCall = i;
        countLoad = i + 2;
    }

    if (countCall < 0 || countLoad < 0 || bodyCalls.Count != 14 || normalRet < 0)
        return RejectReceiveMultiple(input, "anchors "
            + (countCall < 0 ? 0 : 1) + "/" + (countLoad < 0 ? 0 : 1) + "/"
            + bodyCalls.Count + "/" + (normalRet < 0 ? 0 : 1) + " (expected 1/1/14/1)");

    CodeInstruction readerLoad = MakeReceiveReaderLoad(input, normalRet, readerSlot);
    if (readerLoad == null)
        return RejectReceiveMultiple(input, "no usable reader load");

    var output = new List<CodeInstruction>(input.Count + 34);
    for (int i = 0; i < input.Count; i++)
    {
        if (i == normalRet)
        {
            output.Add(readerLoad);
            output.Add(new CodeInstruction(OpCodes.Call, stopHook));
        }

        output.Add(input[i]); // Original instructions keep their labels and exception blocks.

        MethodInfo hook = i == countCall ? countReadHook
            : i == countLoad ? countValueHook
            : bodyCalls.Contains(i) ? bodyHook : null;
        if (hook != null)
        {
            output.Add(new CodeInstruction(OpCodes.Dup));
            output.Add(new CodeInstruction(OpCodes.Call, hook));
        }
    }

    CarrierBatchBarricade.CountAnchorReplaced = true;
    return output;
}

private static bool HasReceiveBoundary(CodeInstruction code)
{
    return (code.labels != null && code.labels.Count != 0)
        || (code.blocks != null && code.blocks.Count != 0);
}

private static CodeInstruction MakeReceiveReaderLoad(
    List<CodeInstruction> input, int before, int readerSlot)
{
    switch (readerSlot)
    {
        case 0: return new CodeInstruction(OpCodes.Ldloc_0);
        case 1: return new CodeInstruction(OpCodes.Ldloc_1);
        case 2: return new CodeInstruction(OpCodes.Ldloc_2);
        case 3: return new CodeInstruction(OpCodes.Ldloc_3);
    }

    for (int i = before - 1; i >= 0; i--)
    {
        CodeInstruction code = input[i];
        if (code.opcode != OpCodes.Ldloc_S && code.opcode != OpCodes.Ldloc) continue;
        var local = code.operand as LocalVariableInfo;
        if (local != null && local.LocalIndex == readerSlot)
            return new CodeInstruction(code.opcode, code.operand);
    }
    return null;
}

private static IEnumerable<CodeInstruction> RejectReceiveMultiple(
    List<CodeInstruction> input, string reason)
{
    UnboundIDPlugin.SafeLogWarning("#13a: " + reason + "; leaving the body untouched");
    return input;
}

        /// <summary>Design §3.2: exactly the nine per-item body reads reachable from the loop.</summary>
        private static bool IsBodyReadName(string name)
        {
            return name == "ReadUInt8"
                || name == "ReadNetId"
                || name == "ReadUInt64"
                || name == "ReadFloat"
                || name == "ReadGuid"
                || name == "ReadBytes"
                || name == "ReadClampedVector3"
                || name == "ReadSpecialYawOrQuaternion";
        }

    }
}