using System;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Resolution;

namespace UnboundID.Patches
{
    /// <summary>
    /// B2: reload-path context injection at the five server RPC entry points only.
    /// The global Item.GetAsset&lt;T&gt; patch is intentionally gone; UI/planner generic context
    /// coverage is a known degradation (KNOWN_DEGRADATION_UI_PLANNER, B1-prime follow-up).
    /// </summary>
    internal static class GenericAssetContextHelper
    {
        internal static bool PushForJar(UseableGun gun, byte page, byte x, byte y, string siteLabel)
        {
            try
            {
                if (gun == null || gun.player == null || gun.player.inventory == null)
                {
                    return false;
                }

                if (page == byte.MaxValue)
                {
                    return false;
                }

                byte index = gun.player.inventory.getIndex(page, x, y);
                if (index == byte.MaxValue)
                {
                    return false;
                }

                ItemJar jar = gun.player.inventory.getItem(page, index);
                if (jar == null || jar.item == null)
                {
                    return false;
                }

                return ItemGetAssetContextHelper.PushForItem(jar.item, siteLabel);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B2 Reload context PushForJar failed (" + siteLabel + ") - " + exception.Message);
                return false;
            }
        }
    }

    [HarmonyPatch(typeof(UseableGun), "ReceiveAttachSight")]
    internal static class UseableGunReceiveAttachSightContextPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(UseableGun __instance, byte page, byte x, byte y, out bool __state)
        {
            __state = false;
            try
            {
                __state = GenericAssetContextHelper.PushForJar(__instance, page, x, y, "UseableGun.ReceiveAttachSight");
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B2 ReceiveAttachSight context prefix failed - " + exception.Message);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            try
            {
                AssetsFindContextScope.PopContext(__state);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B2 ReceiveAttachSight context finalizer failed - " + exception.Message);
            }
        }
    }

    [HarmonyPatch(typeof(UseableGun), "ReceiveAttachTactical")]
    internal static class UseableGunReceiveAttachTacticalContextPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(UseableGun __instance, byte page, byte x, byte y, out bool __state)
        {
            __state = false;
            try
            {
                __state = GenericAssetContextHelper.PushForJar(__instance, page, x, y, "UseableGun.ReceiveAttachTactical");
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B2 ReceiveAttachTactical context prefix failed - " + exception.Message);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            try
            {
                AssetsFindContextScope.PopContext(__state);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B2 ReceiveAttachTactical context finalizer failed - " + exception.Message);
            }
        }
    }

    [HarmonyPatch(typeof(UseableGun), "ReceiveAttachGrip")]
    internal static class UseableGunReceiveAttachGripContextPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(UseableGun __instance, byte page, byte x, byte y, out bool __state)
        {
            __state = false;
            try
            {
                __state = GenericAssetContextHelper.PushForJar(__instance, page, x, y, "UseableGun.ReceiveAttachGrip");
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B2 ReceiveAttachGrip context prefix failed - " + exception.Message);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            try
            {
                AssetsFindContextScope.PopContext(__state);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B2 ReceiveAttachGrip context finalizer failed - " + exception.Message);
            }
        }
    }

    [HarmonyPatch(typeof(UseableGun), "ReceiveAttachBarrel")]
    internal static class UseableGunReceiveAttachBarrelContextPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(UseableGun __instance, byte page, byte x, byte y, out bool __state)
        {
            __state = false;
            try
            {
                __state = GenericAssetContextHelper.PushForJar(__instance, page, x, y, "UseableGun.ReceiveAttachBarrel");
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B2 ReceiveAttachBarrel context prefix failed - " + exception.Message);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            try
            {
                AssetsFindContextScope.PopContext(__state);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B2 ReceiveAttachBarrel context finalizer failed - " + exception.Message);
            }
        }
    }

    [HarmonyPatch(typeof(UseableGun), "ReceiveAttachMagazine")]
    internal static class UseableGunReceiveAttachMagazineContextPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(UseableGun __instance, byte page, byte x, byte y, out bool __state)
        {
            __state = false;
            try
            {
                __state = GenericAssetContextHelper.PushForJar(__instance, page, x, y, "UseableGun.ReceiveAttachMagazine");
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B2 ReceiveAttachMagazine context prefix failed - " + exception.Message);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            try
            {
                AssetsFindContextScope.PopContext(__state);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B2 ReceiveAttachMagazine context finalizer failed - " + exception.Message);
            }
        }
    }
}
