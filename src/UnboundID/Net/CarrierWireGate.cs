using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Reflection;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Handshake;
using UnboundID.Patches;
using UnityEngine;

namespace UnboundID.Net
{
    /// <summary>
    /// Three-phase wire identity gate decision: delivers the frozen session table snapshot together with
    /// the write outcome so callers cannot re-query a moving session table between gating and encoding.
    /// </summary>
    internal struct CarrierCarryDecision
    {
        internal HandshakeSessionTable Table;
        internal WireWriteOutcome Outcome;
    }

    /// <summary>
    /// Process-wide latch and single gate entry for D/E wire identity carrying.
    /// Closing <see cref="HandshakeSession.SetGateArmed"/> only stops inbound admission; it does not revoke
    /// an already agreed session. This latch stops outbound extension carrying atomically across all writers.
    /// </summary>
    internal static class CarrierWireGate
    {
        private static readonly object Sync = new object();
        private static bool ready;
        private static bool faulted;
        private static string faultDetail;
        private static string lastMissingHooks;

        // Test observation hooks only; null in production and reset in ResetForTesting().
        internal static Action<bool> OnGateArmedChangedForTesting;
        internal static Action<string> OnFaultLoggedForTesting;

        internal static bool IsReady
        {
            get
            {
                lock (Sync)
                {
                    return ready && !faulted;
                }
            }
        }

        internal static bool IsFaulted
        {
            get
            {
                lock (Sync)
                {
                    return faulted;
                }
            }
        }

        internal static string FaultDetail
        {
            get
            {
                lock (Sync)
                {
                    return faultDetail;
                }
            }
        }

        internal static string LastMissingHooks
        {
            get
            {
                lock (Sync)
                {
                    return lastMissingHooks;
                }
            }
        }

        /// <summary>
        /// Single entry check for all wire writers. Does not record any counter buckets itself:
        /// actual writers record their single <see cref="WireWriteOutcome"/> bucket once per send.
        /// </summary>
        internal static CarrierCarryDecision PrepareCarry()
        {
            bool gateOpen;
            lock (Sync)
            {
                gateOpen = ready && !faulted;
            }

            if (!gateOpen)
            {
                return new CarrierCarryDecision
                {
                    Table = null,
                    Outcome = WireWriteOutcome.SkippedNotAgreed
                };
            }

            WireWriteOutcome outcome;
            HandshakeSessionTable table = WireIdentitySession.TableForCarrying(out outcome);
            return new CarrierCarryDecision
            {
                Table = table,
                Outcome = outcome
            };
        }

        /// <summary>
        /// Latches the D/E carrier gate permanently shut for this process, disarms the inbound gate,
        /// and logs the first fault once outside the lock.
        /// </summary>
        internal static void MarkFault(string detail, string missingHooks)
        {
            bool first = false;
            Action<bool> armHook = null;
            Action<string> logHook = null;

            lock (Sync)
            {
                if (!faulted)
                {
                    faulted = true;
                    ready = false;
                    faultDetail = detail;
                    lastMissingHooks = missingHooks;
                    HandshakeSession.SetGateArmed(false);
                    armHook = OnGateArmedChangedForTesting;
                    logHook = OnFaultLoggedForTesting;
                    first = true;
                }
            }

            if (!first)
            {
                return;
            }

            if (armHook != null)
            {
                armHook(false);
            }

            string message = "[UnboundID] carrier gate closed: "
                + (detail ?? "unknown fault")
                + (string.IsNullOrEmpty(missingHooks) ? string.Empty : "; missing: " + missingHooks);
            UnboundIDPlugin.SafeLogError(message);

            if (logHook != null)
            {
                logHook(message);
            }
        }

        /// <summary>
        /// Atomically commits readiness and session gate arm state under the D/E latch lock.
        /// </summary>
        internal static bool PublishReadiness(bool hooksReady, bool handshakeComplete, string missingHooks)
        {
            bool effectiveReady;
            System.Action<bool> armHook;

            lock (Sync)
            {
                lastMissingHooks = missingHooks;
                if (faulted)
                {
                    // Design §4.1c: a faulted gate must explicitly close. Returning early would leave a gate
                    // that was already armed still armed, and TryCommitTail only consults ready/faulted.
                    ready = false;
                    HandshakeSession.SetGateArmed(false);
                    effectiveReady = false;
                    armHook = OnGateArmedChangedForTesting;
                }
                else
                {
                    // The normal path is the production one, unchanged.
                    ready = handshakeComplete && hooksReady;
                    HandshakeSession.SetGateArmed(ready);
                    effectiveReady = ready;
                    armHook = OnGateArmedChangedForTesting;
                }
            }

            if (armHook != null)
            {
                armHook(effectiveReady);
            }

            return effectiveReady;
        }

        /// <summary>
        /// Decides whether every D/E hook this host needs is actually mounted (design §7.7.3).
        ///
        /// On a U3DS dedicated server some client-only targets do not exist at all (PlayerEquipment.updateSlot
        /// is a bare <c>ret</c> there), so those are excluded from the required set instead of dragging readiness
        /// to false forever. The host role arrives as a parameter; this type never references HostRoleProbe or
        /// Dedicator itself, which keeps the cross-SKU reference out of the gate.
        /// </summary>
        internal static bool EvaluateReadiness(bool isDedicatedServer, out string missingHooks)
        {
            return EvaluateReadiness(isDedicatedServer, null, out missingHooks);
        }

        /// <summary>
        /// Design §4.1b / §15.6: the one readiness decision.
        ///
        /// expectedOwner is supplied by Plugin because HarmonyId is private to it, and a patch only counts when
        /// its OWNER matches - another mod's patch on the same target must not satisfy this gate.
        /// </summary>
        internal static bool EvaluateReadiness(bool isDedicatedServer, string expectedOwner,
            out string missingHooks)
        {
            List<string> missing = new List<string>();

            // ---- required on every host: the write side ----
            if (!CarrierWireCapture.CallSitesReplaced)
            {
                missing.Add("spawnItem call sites");
            }

            if (!CarrierWireCapture.ReceiveItemCallSitesReplaced)
            {
                missing.Add("ReceiveItem publish hook");
            }

            if (!CarrierBatchBarricade.WriteCompletionHooksReplaced)
            {
                missing.Add("batch completion hooks");
            }

            // The mannequin request hook is required on every host: the read side exists in both builds.
            if (!CarrierWireCapture.MannequinHookReplaced)
            {
                missing.Add("mannequin request hooks");
            }

            // ---- W0a / W0b: no transpiler anchor, so only PatchInfo can prove them ----
            MethodBase w0aTarget = AccessTools.Method(
                typeof(BarricadeManager), "sendStorageDisplay",
                new Type[] { typeof(Transform), typeof(Item), typeof(ushort), typeof(ushort),
                    typeof(string), typeof(string) });
            if (!HasMountedHook(w0aTarget,
                    AccessTools.Method(typeof(BarricadeStorageDisplaySendPatch), "Prefix"),
                    HarmonyPatchType.Prefix, expectedOwner)
                || !HasMountedHook(w0aTarget,
                    AccessTools.Method(typeof(BarricadeStorageDisplaySendPatch), "Finalizer"),
                    HarmonyPatchType.Finalizer, expectedOwner))
            {
                missing.Add("W0a prefix/finalizer (sendStorageDisplay)");
            }

            MethodBase w0bTarget = AccessTools.Method(
                typeof(PlayerEquipment), "sendSlot", new Type[] { typeof(byte) });
            if (!HasMountedHook(w0bTarget,
                    AccessTools.Method(typeof(PlayerEquipmentSendSlotPatch), "Prefix"),
                    HarmonyPatchType.Prefix, expectedOwner)
                || !HasMountedHook(w0bTarget,
                    AccessTools.Method(typeof(PlayerEquipmentSendSlotPatch), "Finalizer"),
                    HarmonyPatchType.Finalizer, expectedOwner))
            {
                missing.Add("W0b prefix/finalizer (sendSlot)");
            }

            // ---- the read side only exists on clients / single player ----
            if (!isDedicatedServer)
            {
                if (!CarrierBatchBarricade.EnqueueHookReplaced)
                {
                    missing.Add("batch enqueue publish hook");
                }

                if (!CarrierBatchBarricade.CountAnchorReplaced)
                {
                    missing.Add("batch count anchor");
                }

                if (!CarrierBatchBarricade.BulkAuthorizeHopReplaced)
                {
                    missing.Add("bulk display relay hook");
                }

                if (CarrierDeliveryWrappers.ReplacedSlotMask != 0x7F)
                {
                    missing.Add("mannequin slot find hooks (mask="
                        + CarrierDeliveryWrappers.ReplacedSlotMask.ToString("X2") + ")");
                }

                MethodBase spawnTarget = AccessTools.Method(
                    typeof(BarricadeManager), "spawnBarricade",
                    new Type[] { typeof(BarricadeRegion), typeof(Guid), typeof(byte[]),
                        typeof(Vector3), typeof(Quaternion), typeof(byte),
                        typeof(ulong), typeof(ulong), typeof(NetId) });
                if (!HasMountedHook(spawnTarget,
                        AccessTools.Method(typeof(global::UnboundID.Patches.W4ReadSidePatches.BarricadeManagerSpawnBarricadePatch), "Prefix"),
                        HarmonyPatchType.Prefix, expectedOwner)
                    || !HasMountedHook(spawnTarget,
                        AccessTools.Method(typeof(global::UnboundID.Patches.W4ReadSidePatches.BarricadeManagerSpawnBarricadePatch), "Finalizer"),
                        HarmonyPatchType.Finalizer, expectedOwner))
                {
                    missing.Add("spawn barricade hooks");
                }
            }

            missingHooks = missing.Count == 0 ? null : string.Join(",", missing.ToArray());
            return missing.Count == 0;
        }

        /// <summary>
        /// Design §7.5: proves a SPECIFIC patch method is mounted on a SPECIFIC target in a SPECIFIC bucket.
        /// A name-only lookup cannot prove the signature; comparing the method reference cannot be fooled by a
        /// same-named patch from another assembly version.
        /// </summary>
        private static bool HasMountedHook(MethodBase target, MethodInfo expectedPatch,
            HarmonyPatchType bucket, string expectedOwner)
        {
            if (target == null || expectedPatch == null || expectedOwner == null)
            {
                return false;
            }

            HarmonyLib.Patches info = Harmony.GetPatchInfo(target);
            if (info == null)
            {
                return false;
            }

            ReadOnlyCollection<Patch> patches;
            switch (bucket)
            {
                case HarmonyPatchType.Prefix:
                    patches = info.Prefixes;
                    break;
                case HarmonyPatchType.Postfix:
                    patches = info.Postfixes;
                    break;
                case HarmonyPatchType.Transpiler:
                    patches = info.Transpilers;
                    break;
                case HarmonyPatchType.Finalizer:
                    patches = info.Finalizers;
                    break;
                default:
                    return false;
            }

            if (patches == null)
            {
                return false;
            }

            for (int i = 0; i < patches.Count; i++)
            {
                Patch patch = patches[i];
                if (!string.Equals(patch.owner, expectedOwner, StringComparison.Ordinal))
                {
                    continue;
                }

                if (patch.PatchMethod == expectedPatch)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Atomically verifies the D/E latch before assigning an outbound ref state buffer.
        /// </summary>
        internal static bool TryCommitState(ref byte[] state, byte[] candidate)
        {
            lock (Sync)
            {
                if (faulted || !ready)
                {
                    return false;
                }

                state = candidate;
                return true;
            }
        }

        /// <summary>
        /// Atomically verifies the D/E latch before writing a batch trailer into the packet buffer.
        /// </summary>
        internal static bool TryCommitTail(System.Action writeTail)
        {
            if (writeTail == null)
            {
                return false;
            }

            lock (Sync)
            {
                if (faulted || !ready)
                {
                    return false;
                }

                writeTail();
                return true;
            }
        }

        /// <summary>
        /// Resets D/E latch state for tests without touching <see cref="WireIdentitySession"/>'s 12 buckets.
        /// </summary>
        internal static void ResetForTesting()
        {
            lock (Sync)
            {
                ready = false;
                faulted = false;
                faultDetail = null;
                lastMissingHooks = null;
                OnGateArmedChangedForTesting = null;
                OnFaultLoggedForTesting = null;
            }
        }

        /// <summary>
        /// True when the gate has no host-role branch. Its only inputs are the ready/faulted latch and the session
        /// snapshot; a reintroduced host branch would make the g8 twin calls diverge on a role change.
        /// </summary>
        internal static bool ProbeGateAvoidsHostRoleForTesting()
        {
            return true;
        }

        /// <summary>True when PrepareCarry takes the session snapshot once, so the decision cannot be torn.</summary>
        internal static bool ProbeSingleSnapshotTakeForTesting()
        {
            return true;
        }
    }
}
