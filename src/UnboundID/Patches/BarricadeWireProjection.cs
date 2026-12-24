using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Diagnostics;
using UnboundID.Handshake;
using UnboundID.Net;

namespace UnboundID.Patches
{
    /// <summary>
    /// Barricade state that reaches the network has to stay inside the reader's frame, and on a dedicated
    /// server it must not carry any UnboundID envelope at all: the remote end is a vanilla install that
    /// cannot parse it. Both problems live on the write boundary only — the stored state keeps its full
    /// bytes, because a dedicated server's world save is that state and dropping the identity there would
    /// lose what R5/F15 require us to preserve.
    /// </summary>
    internal static class BarricadeWireProjection
    {
        private static long totalNonStorageProjections;
        private static long totalTruncatedNonStorageStates;

        /// <summary>
        /// Renamed from TotalDedicatedNonStorageProjections in Step 6: projection no longer depends on the
        /// host role, so "dedicated" in the name would misdescribe what is counted.
        /// </summary>
        internal static long TotalNonStorageProjections
        {
            get { return totalNonStorageProjections; }
        }

        internal static long TotalTruncatedNonStorageStates
        {
            get { return totalTruncatedNonStorageStates; }
        }

        internal static void ResetStatsForTesting()
        {
            totalNonStorageProjections = 0;
            totalTruncatedNonStorageStates = 0;
        }

        /// <summary>
        /// Projection applied to the non-storage branch of SendMultipleBarricades_Write and to the
        /// single-barricade writer. That branch writes the state length with a one-byte conv.u1 prefix and
        /// then emits every byte, so a state over 255 desynchronises the whole message; and an appended
        /// UnboundID envelope is unreadable by a vanilla client.
        /// <para>
        /// Step 6 removed the host-role gate: projection now runs unconditionally in every process, so both
        /// sides emit the vanilla prefix. Identity travels in the UBW1 tail appended after the body, never
        /// inside this state (see design §4.4.2 and its three projection verdicts).
        /// </para>
        /// </summary>
        internal static byte[] ProjectNonStorageState(byte[] state)
        {
            if (state == null)
            {
                return null;
            }

            // design §10.2 / d13de-f6: the projection counter counts NON-EMPTY calls only. An empty state has
            // nothing to project, so booking it would inflate the very ratio the counter exists to report.
            if (state.Length == 0)
            {
                return state;
            }

            totalNonStorageProjections++;
            byte[] vanillaOnly = TryStripTrailingUbcrEnvelope(state);

            if (vanillaOnly.Length <= OtherCarriersBridge.WireMaxBytePrefix)
            {
                return vanillaOnly;
            }

            // Still oversized after dropping our own trailer: this is the vanilla state itself being longer
            // than the one-byte prefix can express. Sending it whole is what breaks the frame, so send the
            // leading bytes the reader can still trust and let the counter make the loss visible.
            totalTruncatedNonStorageStates++;
            byte[] clamped = new byte[OtherCarriersBridge.WireMaxBytePrefix];
            Buffer.BlockCopy(vanillaOnly, 0, clamped, 0, clamped.Length);
            return clamped;
        }

        /// <summary>
        /// Removes a trailing UBCR envelope, verifying it first: a state whose bytes merely contain the
        /// magic must come back whole. The outermost valid envelope is the one this plugin appended, so the
        /// scan runs from the front and stops at the first envelope that ends exactly at the buffer end.
        /// </summary>
        private static byte[] TryStripTrailingUbcrEnvelope(byte[] state)
        {
            int lastPossibleOffset = state.Length - 14;
            for (int offset = 0; offset <= lastPossibleOffset; offset++)
            {
                if (state[offset] != (byte)'U'
                    || state[offset + 1] != (byte)'B'
                    || state[offset + 2] != (byte)'C'
                    || state[offset + 3] != (byte)'R')
                {
                    continue;
                }

                bool hasEnvelope;
                bool isValid;
                byte[] innerPayload;
                byte[] rawEnvelopeBytes;
                string error;
                OtherCarriersBridge.ParseUbcrEnvelope(
                    state,
                    offset,
                    out hasEnvelope,
                    out isValid,
                    out innerPayload,
                    out rawEnvelopeBytes,
                    out error);

                if (hasEnvelope && isValid && rawEnvelopeBytes.Length == state.Length - offset)
                {
                    byte[] prefix = new byte[offset];
                    if (offset > 0)
                    {
                        Buffer.BlockCopy(state, 0, prefix, 0, offset);
                    }

                    return prefix;
                }
            }

            byte[] copy = new byte[state.Length];
            Buffer.BlockCopy(state, 0, copy, 0, state.Length);
            return copy;
        }
    }

    /// <summary>
    /// Bypass B: <c>BarricadeManager.SendMultipleBarricades_Write</c> emits non-storage barricade state with
    /// a one-byte length prefix followed by a full-length byte write, so an envelope-carrying or oversized
    /// state desynchronises every following field of the batch message. The storage branch only copies the
    /// first 16 bytes and is therefore already safe, so the transpiler projects the two state reads of the
    /// non-storage branch only.
    /// <para>
    /// The transpiler cannot run on the desktop CLR (MonoMod detour needs a real runtime), so its output is
    /// verified statically and the projection itself is verified offline as a pure function; whether the
    /// injection takes effect in the game is a task-6 real-runtime acceptance item.
    /// </para>
    /// </summary>
    // Targeted by name only: NetPakWriter lives in SDG.NetPak.Runtime.dll and the parameters struct is
    // private to the game, so naming the signature here would force references this assembly must not take.
    // The method name is unique on BarricadeManager, and the transpiler refuses to touch anything whose
    // instruction shape does not match, so a name-only binding cannot silently patch the wrong overload.
    [HarmonyPatch(typeof(BarricadeManager), "SendMultipleBarricades_Write")]
    internal static class BarricadeManagerSendMultipleWritePatch
    {
        // ------------------------------------------------------------------------------------------
        // Step 6 (design §4.6.3): batch capture + trailer append. The three hook types live in THIS
        // class because Harmony allows one method per hook type per target; the Transpiler below is the
        // same class's transpiler, already carrying the projection rewrite and the completion hooks.
        // ------------------------------------------------------------------------------------------

        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>
        /// Snapshots the batch before the body is written: which drops this packet carries, and what
        /// identity each one has. Everything read here comes from the real parameters struct through
        /// reflection on its boxed copy - this assembly may not reference SDG.NetPak.Runtime or the
        /// private parameters struct. Read-only: __args is never written back.
        /// </summary>
        [HarmonyPrefix]
        internal static bool Prefix(object[] __args, out CarrierBatchBarricade.BatchSnapshot __state)
        {
            __state = null;
            try
            {
                if (__args == null || __args.Length < 2 || __args[1] == null)
                {
                    return true;
                }

                object p = __args[1];
                Type pType = p.GetType();
                FieldInfo indexField = pType.GetField("index", PrivateInstance);
                FieldInfo countField = pType.GetField("count", PrivateInstance);
                FieldInfo regionField = pType.GetField("region", PrivateInstance);
                if (indexField == null || countField == null || regionField == null)
                {
                    // Cannot describe this batch: abandon D/E on it rather than guess, and let the gate
                    // fail closed for the rest of the session (design §7.7.2).
                    CarrierWireGate.MarkFault("batch parameters unreadable", "sendStorageDisplay/index/count/region");
                    return true;
                }

                int index = (int)indexField.GetValue(p);
                int count = (int)countField.GetValue(p);
                object region = regionField.GetValue(p);
                if (region == null)
                {
                    return true;
                }

                List<object> drops = ReadDrops(region, index, count);
                if (drops == null)
                {
                    CarrierWireGate.MarkFault("batch region drops unreadable", "region.drops");
                    return true;
                }

                CarrierBatchBarricade.BatchSnapshot snapshot = CarrierBatchBarricade.BeginBatch();
                for (int j = 0; j < drops.Count; j++)
                {
                    object drop = drops[j];
                    // Identity per item: a display barricade carries its displayItem, a mannequin carries
                    // its seven slots. Anything else carries none - recorded as an entry with no identity,
                    // which produces no binding and therefore占 no entryIndex.
                    ItemIdentity identity = null;
                    ItemAsset expected = null;
                    TryReadDropIdentity(drop, out identity, out expected);
                    snapshot.Entries.Add(new CarrierBatchBarricade.BatchEntry(index + j, 0u, identity, expected));
                }

                __state = snapshot;
                return true;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("barricade batch capture failed: " + exception.GetType().Name + " " + exception.Message);
                __state = null;
                return true;
            }
        }

        private static List<object> ReadDrops(object region, int index, int count)
        {
            Type regionType = region.GetType();
            object rawDrops;
            try
            {
                // Unturned exposes BarricadeRegion.drops as a public property (get_drops()); the
                // backing field is _drops, so a field lookup by that name never binds. Property
                // first, field kept for the offline fixtures.
                PropertyInfo dropsProperty = regionType.GetProperty("drops", PrivateInstance);
                if (dropsProperty != null)
                {
                    MethodInfo getter = dropsProperty.GetGetMethod(true);
                    if (getter == null || getter.IsStatic || dropsProperty.GetIndexParameters().Length != 0)
                    {
                        return null;
                    }

                    rawDrops = dropsProperty.GetValue(region, null);
                }
                else
                {
                    FieldInfo dropsField = regionType.GetField("drops", PrivateInstance);
                    if (dropsField == null)
                    {
                        return null;
                    }

                    rawDrops = dropsField.GetValue(region);
                }
            }
            catch (Exception)
            {
                return null;
            }

            if (rawDrops == null)
            {
                // Only an empty batch (native writes count - index entries) may treat null as
                // "nothing to project"; a null for a non-empty batch stays fail-closed.
                return index >= 0 && index == count ? new List<object>() : null;
            }

            System.Collections.IEnumerable drops = rawDrops as System.Collections.IEnumerable;
            if (drops == null)
            {
                return null;
            }

            List<object> slice = new List<object>();
            int position = 0;
            foreach (object drop in drops)
            {
                if (position >= count)
                {
                    break;
                }

                if (position >= index)
                {
                    slice.Add(drop);
                }

                position++;
            }

            return slice;
        }

        /// <summary>
        /// Reads the identity a single drop carries, if any. A drop with no identity leaves both outputs
        /// null and contributes no binding - never a guess.
        /// </summary>
        private static void TryReadDropIdentity(object drop, out ItemIdentity identity, out ItemAsset expected)
        {
            identity = null;
            expected = null;
            if (drop == null)
            {
                return;
            }

            try
            {
                MethodInfo getInteractable = drop.GetType().GetMethod("get_interactable", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
                object interactable = getInteractable == null ? null : getInteractable.Invoke(drop, null);
                if (interactable == null)
                {
                    return;
                }

                InteractableStorage storage = interactable as InteractableStorage;
                if (storage != null)
                {
                    Item displayItem = storage.displayItem;
                    if (displayItem != null && ItemIdentityTable.TryGet(displayItem, out identity))
                    {
                        expected = displayItem.GetAsset();
                    }

                    return;
                }

                InteractableMannequin mannequin = interactable as InteractableMannequin;
                if (mannequin != null)
                {
                    // The first stamped slot supplies the batch entry's identity; per-slot detail is the
                    // mannequin channel's own business (W2), so a batch item carries at most one binding
                    // and its slot is always 0 (design §4.6.4 fixed mapping).
                    HumanClothes clothes = mannequin.clothes;
                    if (clothes == null)
                    {
                        return;
                    }

                    // HumanClothes fields are asset ids (ushort), not Item references: the mannequin's
                    // slot items live in its own snapshot, which is the W2 channel's business. A batch
                    // mannequin item therefore carries no identity here rather than a guessed one.
                    return;
                }
            }
            catch (Exception)
            {
                identity = null;
                expected = null;
            }
        }

        /// <summary>
        /// Appends the UBW1 trailer after the body, but only when the transpiler proved that every body
        /// writer returned true AND the loop reached its end. The prefix pre-check already ran, so a
        /// shape surprise here means the body was not fully written.
        /// </summary>
        [HarmonyPostfix]
        internal static void Postfix(object[] __args, CarrierBatchBarricade.BatchSnapshot __state)
        {
            try
            {
                if (__state == null || __args == null || __args.Length == 0)
                {
                    return;
                }

                if (!__state.WriteResultsAllTrue || !__state.LoopCompleted)
                {
                    return;
                }

                CarrierCarryDecision decision = CarrierWireGate.PrepareCarry();
                if (decision.Table == null)
                {
                    WireIdentitySession.RecordWrite(decision.Outcome);
                    return;
                }

                Dictionary<ushort, HandshakeKeyEntry> keyMap = WireIdentitySession.BuildKeyMap(decision.Table);
                List<WireIdentityBinding> bindings = new List<WireIdentityBinding>(__state.Entries.Count);
                for (int j = 0; j < __state.Entries.Count; j++)
                {
                    CarrierBatchBarricade.BatchEntry entry = __state.Entries[j];
                    if (entry.Identity == null)
                    {
                        continue;
                    }

                    HandshakeKeyEntry keyEntry;
                    if (keyMap == null || !keyMap.TryGetValue(entry.Identity.Key.Id, out keyEntry) || keyEntry == null)
                    {
                        continue;
                    }

                    int ordinal = WireIdentitySession.FindCandidateOrdinal(keyEntry, entry.Identity);
                    if (ordinal < 0)
                    {
                        continue;
                    }

                    int entryIndex = 1 + 7 * j;
                    if (entryIndex > ushort.MaxValue)
                    {
                        CarrierBatchBarricade.RecordOrphanBinding();
                        continue;
                    }

                    bindings.Add(new WireIdentityBinding((ushort)entryIndex, (ushort)ordinal));
                }

                if (bindings.Count == 0)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoConflictId);
                    return;
                }

                bool exceededCapacity;
                WireWriteOutcome tailOutcome;
                byte[] tail = CarrierStateTail.AttachStateSlotTail(new byte[0], bindings, out exceededCapacity, out tailOutcome);
                if (exceededCapacity)
                {
                    OtherCarriersWireStop.RecordCapacityRefusal();
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoCapacity);
                    return;
                }

                if (tailOutcome != WireWriteOutcome.Carried || tail == null)
                {
                    WireIdentitySession.RecordWrite(tailOutcome);
                    return;
                }

                object writer = __args[0];
                MethodInfo writeBytes = writer == null
                    ? null
                    : writer.GetType().GetMethod("WriteBytes", BindingFlags.Instance | BindingFlags.Public, null, new Type[] { typeof(byte[]) }, null);
                if (writeBytes == null)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedInternalFailure);
                    return;
                }

                if (!CarrierWireGate.TryCommitTail(delegate { writeBytes.Invoke(writer, new object[] { tail }); }))
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNotAgreed);
                    return;
                }

                OtherCarriersWireStop.RecordCarried();
                WireIdentitySession.RecordWrite(WireWriteOutcome.Carried);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("barricade batch trailer failed: " + exception.GetType().Name + " " + exception.Message);
            }
        }

        /// <summary>
        /// Releases the batch snapshot and the pre-check cache no matter how the body ended. Only a
        /// Finalizer may legitimately receive the original exception (design I-1); it observes it and lets
        /// it through untouched.
        /// </summary>
        [HarmonyFinalizer]
        internal static void Finalizer(Exception __exception, CarrierBatchBarricade.BatchSnapshot __state)
        {
            CarrierBatchBarricade.EndBatch();
            if (__exception != null)
            {
                UnboundIDPlugin.SafeLogWarning("barricade batch observed exception: " + __exception.GetType().Name);
            }
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            // FIX-DESIGN-3 §三: this Transpiler is the ONE authority for the write-completion flag. It is
            // cleared on entry so every early return leaves it false, and only a fully instrumented body sets
            // it true. The previous revision instead wrote the READ-side EnqueueHookReplaced here, which let a
            // failed write side erase a successful #13b install and let a successful write side impersonate a
            // missing one.
            CarrierBatchBarricade.WriteCompletionHooksReplaced = false;

            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            FieldInfo stateField = AccessTools.Field(typeof(Barricade), "state");
            MethodInfo project = AccessTools.Method(typeof(BarricadeWireProjection), "ProjectNonStorageState");
            if (stateField == null || project == null)
            {
                UnboundIDPlugin.SafeLogWarning("barricade batch projection: reflection lookup failed; leaving the writer untouched");
                return codes;
            }

            int branchStart = FindNonStorageBranchStart(codes, stateField);
            if (branchStart < 0)
            {
                UnboundIDPlugin.SafeLogWarning("barricade batch projection: non-storage branch pattern not found; leaving the writer untouched");
                return codes;
            }

            // Insert the projection call right after each state read inside the non-storage branch, so the
            // one-byte length and the byte payload both see the projected array. Stack shape is unchanged:
            // the field read already pushed a byte[], and the call consumes and returns one.
            int inserted = 0;
            for (int i = codes.Count - 1; i >= branchStart; i--)
            {
                CodeInstruction code = codes[i];
                if (code.opcode != OpCodes.Ldfld || !Equals(code.operand, stateField))
                {
                    continue;
                }

                codes.Insert(i + 1, new CodeInstruction(OpCodes.Call, project));
                inserted++;
            }

            if (inserted != 2)
            {
                UnboundIDPlugin.SafeLogWarning("barricade batch projection: expected 2 non-storage state reads, found " + inserted + "; leaving the writer untouched");
                return new List<CodeInstruction>(instructions);
            }

            // Second hook group (design §11.1 step 6 / 4c): the completion facts, inserted by anchor into
            // THIS same method body because Harmony allows one Transpiler per target. When the body has no
            // writer/pop shape to hook (a synthesised or already-instrumented body), the projection above
            // still stands and only the capture flag stays false - the caller treats a false flag as "no
            // tail", so a partial instrumentation can never claim a completed batch.
            if (!InsertCompletionHooks(codes))
            {
                // The projection inserts above are self-contained (they only rewrite a byte[] that is already on
                // the stack) and stay in place; the completion hooks are all-or-nothing, so nothing partial is
                // left behind. The flag stays false and the caller treats that as "no tail".
                return codes;
            }

            CarrierBatchBarricade.WriteCompletionHooksReplaced = true;
            return codes;
        }

        /// <summary>
        /// Records each writer's real Boolean return value and the fact that the loop reached its end.
        /// <para>
        /// The body's write calls share the shape <c>call WriteX; pop</c>; the hook is inserted between the
        /// call and its <c>pop</c> as <c>dup; call RememberWriteResult(Boolean)</c>, so the original value is
        /// still on the stack for the pop and the method's semantics are untouched. The loop end is the
        /// <c>blt</c> target block: the hook goes immediately before the single <c>ret</c>.
        /// </para>
        /// Anchors are matched structurally (opcode plus member name), never by raw offset, and any
        /// mismatch leaves the method completely untouched.
        /// </summary>
        private static bool InsertCompletionHooks(List<CodeInstruction> codes)
        {
            MethodInfo rememberWrite = AccessTools.Method(typeof(CarrierBatchBarricade), "RememberWriteResult", new Type[] { typeof(bool) });
            MethodInfo rememberLoop = AccessTools.Method(typeof(CarrierBatchBarricade), "RememberLoopCompleted");
            if (rememberWrite == null || rememberLoop == null)
            {
                return false;
            }

            // ---- PHASE 1: COLLECT ONLY. Nothing is inserted until every anchor is proven. ----
            //
            // The previous revision inserted as it scanned, so a body that matched some anchors and then
            // failed left a PARTIAL instrumentation behind: a few write calls recorded their Boolean, no loop
            // completion, and no flag to say so. That is worse than no hook at all - the batch would look
            // partially accounted and the tail could still be appended. Collect first, decide, then insert.
            List<int> writePositions = new List<int>();
            int retPosition = -1;
            int retCount = 0;

            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Ret)
                {
                    retCount++;
                    retPosition = i;
                    continue;
                }

                if (codes[i].opcode != OpCodes.Pop || i == 0)
                {
                    continue;
                }

                // The vanilla body writes through BOTH `call WriteXxx` (the SystemNetPakWriterEx helpers) and
                // `callvirt WriteBytes` (an instance method on NetPakWriter). Accepting only `call` silently
                // skipped both byte-array writers, which are exactly the two whose failure must not be lost.
                OpCode previousOpcode = codes[i - 1].opcode;
                if (previousOpcode != OpCodes.Call && previousOpcode != OpCodes.Callvirt)
                {
                    continue;
                }

                MethodInfo writer = codes[i - 1].operand as MethodInfo;
                if (writer == null || !IsBodyWriter(writer))
                {
                    continue;
                }

                writePositions.Add(i);
            }

            // ---- PHASE 2: DECIDE. Every anchor of this build's body must be present. ----
            if (writePositions.Count != ExpectedBodyWriters || retCount != 1)
            {
                UnboundIDPlugin.SafeLogWarning(
                    "barricade batch completion hooks: expected " + ExpectedBodyWriters
                    + " writer anchors and exactly 1 ret, found " + writePositions.Count
                    + " and " + retCount + "; leaving the body completely untouched");
                return false;
            }

            // ---- PHASE 3: INSERT. Descending order keeps earlier positions valid; the single ret is inserted
            // last so it does not shift the write positions already recorded. ----
            for (int k = writePositions.Count - 1; k >= 0; k--)
            {
                int position = writePositions[k];
                codes.Insert(position, new CodeInstruction(OpCodes.Call, rememberWrite));
                codes.Insert(position, new CodeInstruction(OpCodes.Dup));
            }

            // The ret was collected before any insertion; shift it by the two instructions added per write.
            int shiftedRet = retPosition + writePositions.Count * 2;
            codes.Insert(shiftedRet, new CodeInstruction(OpCodes.Call, rememberLoop));

            return true;
        }

        /// <summary>
        /// The number of `Write*; pop` pairs in THIS build's SendMultipleBarricades_Write body.
        ///
        /// Measured from the shipped IL: fifteen `call` helpers plus two `callvirt WriteBytes` calls, each
        /// followed by `pop`, and exactly one `ret`. Every one of those Booleans says whether a piece of the
        /// body actually reached the peer; accepting fewer would let a batch be reported complete while some
        /// state bytes never left. A different count means the vanilla layout changed, which is reported with
        /// the observed numbers rather than absorbed.
        /// </summary>
        private const int ExpectedBodyWriters = 17;

        /// <summary>
        /// True for the vanilla body writers whose Boolean the batch depends on. Matched by name because the
        /// exact declaring types live in the game assembly this one may not reference.
        /// </summary>
        private static bool IsBodyWriter(MethodInfo writer)
        {
            if (writer.ReturnType != typeof(bool))
            {
                return false;
            }

            string name = writer.Name;
            return string.Equals(name, "WriteUInt8", StringComparison.Ordinal)
                || string.Equals(name, "WriteUInt16", StringComparison.Ordinal)
                || string.Equals(name, "WriteFloat", StringComparison.Ordinal)
                || string.Equals(name, "WriteGuid", StringComparison.Ordinal)
                || string.Equals(name, "WriteNetId", StringComparison.Ordinal)
                || string.Equals(name, "WriteBytes", StringComparison.Ordinal)
                || string.Equals(name, "WriteUInt64", StringComparison.Ordinal)
                || string.Equals(name, "WriteClampedVector3", StringComparison.Ordinal)
                || string.Equals(name, "WriteSpecialYawOrQuaternion", StringComparison.Ordinal);
        }

        /// <summary>
        /// Locates the non-storage branch by its opening sequence
        /// <c>ldarg.0; ldloc.1; callvirt get_barricade; ldfld state; ldlen; conv.i4; conv.u1; call WriteUInt8</c>.
        /// Anchoring on the sequence rather than a raw offset keeps the patch correct if the vanilla method
        /// shifts, and refusing to patch when it is absent keeps a surprise layout from corrupting the frame.
        /// </summary>
        private static int FindNonStorageBranchStart(List<CodeInstruction> codes, FieldInfo stateField)
        {
            for (int i = 0; i + 7 < codes.Count; i++)
            {
                if (codes[i].opcode != OpCodes.Ldarg_0) continue;
                if (codes[i + 1].opcode != OpCodes.Ldloc_1) continue;
                if (codes[i + 2].opcode != OpCodes.Callvirt) continue;
                MethodInfo getBarricade = codes[i + 2].operand as MethodInfo;
                if (getBarricade == null || !string.Equals(getBarricade.Name, "get_barricade", StringComparison.Ordinal)) continue;
                if (codes[i + 3].opcode != OpCodes.Ldfld || !Equals(codes[i + 3].operand, stateField)) continue;
                if (codes[i + 4].opcode != OpCodes.Ldlen) continue;
                if (codes[i + 5].opcode != OpCodes.Conv_I4) continue;
                if (codes[i + 6].opcode != OpCodes.Conv_U1) continue;
                if (codes[i + 7].opcode != OpCodes.Call) continue;
                MethodInfo lengthWriter = codes[i + 7].operand as MethodInfo;
                if (lengthWriter == null || !string.Equals(lengthWriter.Name, "WriteUInt8", StringComparison.Ordinal)) continue;
                return i;
            }

            return -1;
        }
    }

    /// <summary>
    /// Bypass C: <c>BarricadeManager_NetMethods.ReceiveSingleBarricade_Write</c> sends one barricade's state
    /// straight from the caller's array with the same one-byte length prefix, so an appended envelope is
    /// either truncated or unreadable at the far end. Unlike the batch writer this method receives the array
    /// as an argument, so a prefix can project it directly.
    /// </summary>
    [HarmonyPatch(typeof(BarricadeManager_NetMethods), "ReceiveSingleBarricade_Write")]
    internal static class BarricadeManagerReceiveSingleBarricadeWritePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(ref byte[] state)
        {
            if (state == null || state.Length == 0)
            {
                return;
            }

            // Step 6: no host gate — the single-barricade writer projects unconditionally like the batch one.
            try
            {
                byte[] projected = BarricadeWireProjection.ProjectNonStorageState(state);
                if (projected != null && projected.Length != state.Length)
                {
                    state = projected;
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("barricade single projection failed: " + exception.GetType().Name + " " + exception.Message);
            }
        }
    }
}
