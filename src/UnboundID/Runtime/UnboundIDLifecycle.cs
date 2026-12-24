using System;

namespace UnboundID.Runtime
{
    internal sealed class LifecycleCallbacks
    {
        public Func<int> ApplyAllPatches = null;
        public Func<int> CountActivePatches = null;
        public Action UnpatchAllPatches = null;
        public Action SubscribeStaticEvents = null;
        public Action UnsubscribeStaticEvents = null;
        public Action<string> LogInfo = null;
        public Action<string> LogWarning = null;
    }

    /// <summary>
    /// Pure managed D2 lifecycle policy and coordinator shared by UnboundIDPlugin, UnboundIDSurvivor,
    /// and offline unit checks without requiring UnityEngine mocks.
    /// </summary>
    internal sealed class UnboundIDLifecycleCoordinator
    {
        public bool PatchesInstalled { get; private set; }
        public bool StaticEventsSubscribed { get; private set; }
        public bool HasSurvivor { get; private set; }
        public bool IsQuitting { get; private set; }
        public int PatchInstallCount { get; private set; }
        public int StaticSubscribeCount { get; private set; }
        public int UnpatchCount { get; private set; }
        public int ReapplyCount { get; private set; }

        /// <summary>
        /// True only when a genuine scene (non-empty name and non-zero root objects) has loaded
        /// and no UnboundIDSurvivor has been attached yet. Filters out BepInEx's transient bootstrap placeholder.
        /// </summary>
        public static bool ShouldInstallSurvivorForScene(string sceneName, int rootCount, bool hasSurvivor)
        {
            return !hasSurvivor && !string.IsNullOrEmpty(sceneName) && rootCount > 0;
        }

        /// <summary>
        /// The BepInEx_Manager plugin shell must never unpatch Harmony hooks on placeholder-scene unload or
        /// mid-run destruction. Only if no Survivor ever attached AND the process is genuinely quitting should
        /// Plugin.OnDestroy clean up patches and static event subscriptions.
        /// </summary>
        public static bool ShouldUnpatchOnPluginDestroy(bool hasSurvivor, bool isQuitting)
        {
            return !hasSurvivor && isQuitting;
        }

        /// <summary>
        /// Only unpatch from Survivor.OnDestroy when the application is actually shutting down; if someone
        /// destroys the Survivor object mid-session, allow recovery instead of silently stripping patches.
        /// </summary>
        public static bool ShouldUnpatchOnSurvivorDestroy(bool isQuitting)
        {
            return isQuitting;
        }

        /// <summary>
        /// Re-apply Harmony patches only if premature destruction/external unpatch left 0 active targets.
        /// </summary>
        public static bool ShouldReapplyPatchesOnSurvivorInstall(bool patchesInstalled, int activePatchCount)
        {
            return !patchesInstalled || activePatchCount <= 0;
        }

        /// <summary>
        /// Idempotent runtime initialization: installs Harmony patches and static event subscriptions
        /// at most once across repeated calls from Awake and Survivor.
        /// </summary>
        public bool EnsureInstalled(LifecycleCallbacks callbacks)
        {
            bool changed = false;

            if (!PatchesInstalled)
            {
                if (callbacks != null && callbacks.ApplyAllPatches != null)
                {
                    callbacks.ApplyAllPatches();
                }

                PatchesInstalled = true;
                PatchInstallCount++;
                changed = true;
            }

            if (!StaticEventsSubscribed)
            {
                if (callbacks != null && callbacks.SubscribeStaticEvents != null)
                {
                    callbacks.SubscribeStaticEvents();
                }

                StaticEventsSubscribed = true;
                StaticSubscribeCount++;
                changed = true;
            }

            return changed;
        }

        public bool OnSurvivorInstalled(string sceneName, int frameCount, LifecycleCallbacks callbacks)
        {
            if (HasSurvivor)
            {
                return false;
            }

            int active = callbacks != null && callbacks.CountActivePatches != null
                ? callbacks.CountActivePatches()
                : (PatchesInstalled ? 1 : 0);

            if (ShouldReapplyPatchesOnSurvivorInstall(PatchesInstalled, active))
            {
                int reapplied = 0;
                if (callbacks != null && callbacks.ApplyAllPatches != null)
                {
                    reapplied = callbacks.ApplyAllPatches();
                }

                PatchesInstalled = true;
                ReapplyCount++;
                if (callbacks != null && callbacks.LogWarning != null)
                {
                    callbacks.LogWarning("UnboundID re-applied " + reapplied + " patch target(s) after premature destroy");
                }
            }

            HasSurvivor = true;
            if (callbacks != null && callbacks.LogInfo != null)
            {
                callbacks.LogInfo("UnboundID survivor installed in scene " + sceneName + " at frame " + frameCount);
            }

            return true;
        }

        /// <summary>
        /// Called from UnboundIDPlugin.OnDestroy(). Always clears the disposable shell Instance reference,
        /// and unpatches/unsubscribes ONLY when ShouldUnpatchOnPluginDestroy approves (process exit before
        /// Survivor attached).
        /// </summary>
        public bool OnPluginShellDestroyed(LifecycleCallbacks callbacks, Action clearShellInstance)
        {
            if (clearShellInstance != null)
            {
                clearShellInstance();
            }

            if (!ShouldUnpatchOnPluginDestroy(HasSurvivor, IsQuitting))
            {
                return false;
            }

            TeardownRuntime(callbacks);
            return true;
        }

        public void MarkQuitting()
        {
            IsQuitting = true;
        }

        public bool OnSurvivorDestroyed(LifecycleCallbacks callbacks)
        {
            HasSurvivor = false;

            if (!ShouldUnpatchOnSurvivorDestroy(IsQuitting))
            {
                return false;
            }

            TeardownRuntime(callbacks);
            return true;
        }

        private void TeardownRuntime(LifecycleCallbacks callbacks)
        {
            if (StaticEventsSubscribed)
            {
                if (callbacks != null && callbacks.UnsubscribeStaticEvents != null)
                {
                    callbacks.UnsubscribeStaticEvents();
                }

                StaticEventsSubscribed = false;
            }

            if (PatchesInstalled)
            {
                if (callbacks != null && callbacks.UnpatchAllPatches != null)
                {
                    callbacks.UnpatchAllPatches();
                }

                PatchesInstalled = false;
                UnpatchCount++;
            }
        }

        public void ResetForTesting()
        {
            PatchesInstalled = false;
            StaticEventsSubscribed = false;
            HasSurvivor = false;
            IsQuitting = false;
            PatchInstallCount = 0;
            StaticSubscribeCount = 0;
            UnpatchCount = 0;
            ReapplyCount = 0;
        }
    }
}
