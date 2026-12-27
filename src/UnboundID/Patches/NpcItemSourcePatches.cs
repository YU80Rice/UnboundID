using HarmonyLib;
using SDG.Unturned;

namespace UnboundID.Patches
{
    // The UI requests the icon directly from Assets; vendor text and transactions use FindItemAsset.
    internal static class VendorItemScope
    {
        internal static bool Begin(VendorElement offer)
        {
            if (!(offer is VendorSellingItem) && !(offer is VendorBuying)) return false;
            string source;
            var record = GenEntryScope.ResolveVendorRecord(offer, out source);
            return GenEntryScope.OpenFromReferencer(source, record, "Vendor item lookup");
        }
    }

    [HarmonyPatch(typeof(VendorBuying), "FindItemAsset")]
    internal static class VendorBuyingSourcePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(VendorBuying __instance, out bool __state)
        {
            __state = VendorItemScope.Begin(__instance);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    [HarmonyPatch(typeof(VendorSellingItem), "FindItemAsset")]
    internal static class VendorSellingItemSourcePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(VendorSellingItem __instance, out bool __state)
        {
            __state = VendorItemScope.Begin(__instance);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    [HarmonyPatch(typeof(SleekVendor), MethodType.Constructor, new System.Type[] { typeof(VendorElement) })]
    internal static class SleekVendorSourcePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(VendorElement __0, out bool __state)
        {
            __state = VendorItemScope.Begin(__0);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    [HarmonyPatch(typeof(NPCItemReward), "GetItemAsset")]
    internal static class NPCItemRewardSourcePatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(NPCItemReward __instance, ref ItemAsset __result)
        {
            var reference = __instance.ItemAssetRef;
            return DialogueTarget.UseOriginal(__instance, reference.Guid, reference.LegacyId, ref __result, EAssetType.ITEM);
        }
    }

    [HarmonyPatch(typeof(NPCItemCondition), "GetItemAsset")]
    internal static class NPCItemConditionSourcePatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(NPCItemCondition __instance, ref ItemAsset __result)
        {
            var reference = __instance.ItemAssetRef;
            return DialogueTarget.UseOriginal(__instance, reference.Guid, reference.LegacyId, ref __result, EAssetType.ITEM);
        }
    }

    [HarmonyPatch(typeof(NPCRandomItemReward), "FindSpawnAsset")]
    internal static class NPCRandomItemRewardSourcePatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(NPCRandomItemReward __instance, ref SpawnAsset __result)
        {
            var reference = __instance.SpawnAssetRef;
            return DialogueTarget.UseOriginal(__instance, reference.Guid, reference.LegacyId, ref __result, EAssetType.SPAWN);
        }
    }
}
