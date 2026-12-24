using System;
using SDG.Unturned;
using UnboundID.Identity;
using UnboundID.Index;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnboundID.Runtime
{
    /// <summary>
    /// Long-lived MonoBehaviour hosted on a dedicated DontDestroyOnLoad GameObject created only after
    /// the first genuine Unity scene loads. Survives BepInEx_Manager placeholder-scene destruction,
    /// runs the asset stability watchdog, and unpatches Harmony only when the process quits.
    /// </summary>
    internal sealed class UnboundIDSurvivor : MonoBehaviour
    {
        private const string SurvivorObjectName = "UnboundID.Survivor";
        private const float StableAssetWindowTimeoutSeconds = 20f;

        private static UnboundIDSurvivor instance;
        private static bool creatingSurvivor;

        private static int lastObservedAssetCount = -1;
        private static int stableAssetCountObservations;
        private static float watchdogStartedAt;

        internal static UnboundIDSurvivor Instance
        {
            get { return instance; }
        }

        internal static void ResetWatchdogTimer()
        {
            watchdogStartedAt = Time.realtimeSinceStartup;
        }

        /// <summary>
        /// Idempotent entry point: guarantees patches and static subscriptions are active and, when a
        /// real scene is active, ensures the persistent Survivor GameObject is attached.
        /// </summary>
        internal static void EnsureInstalled()
        {
            UnboundIDPlugin.EnsureLifecycleInstalled();
            Scene active = SceneManager.GetActiveScene();
            EnsureInstalled(active);
        }

        internal static void EnsureInstalled(Scene scene)
        {
            UnboundIDPlugin.EnsureLifecycleInstalled();

            if (instance != null
                || creatingSurvivor
                || !UnboundIDLifecycleCoordinator.ShouldInstallSurvivorForScene(
                    scene.name,
                    scene.rootCount,
                    UnboundIDPlugin.Lifecycle.HasSurvivor))
            {
                return;
            }

            creatingSurvivor = true;
            try
            {
                GameObject go = new GameObject(SurvivorObjectName);
                DontDestroyOnLoad(go);
                instance = go.AddComponent<UnboundIDSurvivor>();
                UnboundIDPlugin.Lifecycle.OnSurvivorInstalled(
                    scene.name,
                    Time.frameCount,
                    UnboundIDPlugin.CreateLifecycleCallbacks());
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogError("UnboundIDSurvivor install failed in scene '" + scene.name + "': " + exception);
            }
            finally
            {
                creatingSurvivor = false;
            }
        }

        private void Update()
        {
            try
            {
                Resolution.WorkshopDependencyProvider.Instance.PumpQueuedRequests();
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("workshop dependency queue pump failed: " + exception.Message);
            }

            try
            {
                Watchdog();
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogError("UnboundID watchdog failed: " + exception);
            }
        }

        private void OnApplicationQuit()
        {
            UnboundIDPlugin.Lifecycle.MarkQuitting();
        }

        private void OnDestroy()
        {
            if (instance == this)
            {
                instance = null;
            }

            try
            {
                UnboundIDPlugin.Lifecycle.OnSurvivorDestroyed(UnboundIDPlugin.CreateLifecycleCallbacks());
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("UnboundIDSurvivor.OnDestroy failed: " + exception);
            }
        }

        /// <summary>
        /// The index is built only after the asset count stops changing: assets load from a worker
        /// thread (Bundles/Assets.cs:2100-2105, :2122-2128) and onAssetsRefreshed does not fire for
        /// single-location reloads, so a count based stability window is the reliable trigger.
        /// </summary>
        private static void Watchdog()
        {
            if (!IndexService.IsDirty)
            {
                lastObservedAssetCount = -1;
                stableAssetCountObservations = 0;
                return;
            }

            if (Assets.isLoading)
            {
                return;
            }

            int assetCount;
            if (!IdentityCollector.TryCountAssets(out assetCount))
            {
                IndexService.Rebuild();
                return;
            }

            if (assetCount != lastObservedAssetCount)
            {
                lastObservedAssetCount = assetCount;
                stableAssetCountObservations = 0;
                return;
            }

            stableAssetCountObservations++;

            float now = Time.realtimeSinceStartup;
            bool timedOut = now - watchdogStartedAt > StableAssetWindowTimeoutSeconds;
            if ((assetCount > 0 && stableAssetCountObservations >= 2) || timedOut)
            {
                bool built = IndexService.Rebuild();
                lastObservedAssetCount = -1;
                stableAssetCountObservations = 0;
                watchdogStartedAt = now;
                if (built)
                {
                    UnboundIDPlugin.SafeLog("UnboundID index build #" + IndexService.BuildCount + " finished in " + IndexService.LastBuildMs + " ms.");
                }
            }
        }
    }
}
