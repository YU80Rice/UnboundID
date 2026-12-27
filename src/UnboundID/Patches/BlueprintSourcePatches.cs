using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Index;
using UnboundID.Identity;
using UnboundID.Resolution;

namespace UnboundID.Patches
{
    // The menu and the server inspect supplies before HandleCraftRequestInternal.
    // Do not mutate the shared asset or trust an ID-only cache populated by another mod.
    [HarmonyPatch]
    internal static class BlueprintSourcePatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in new[] { typeof(BlueprintSupply), typeof(BlueprintOutput) })
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    if (method.Name == "FindItemAsset" && !method.IsGenericMethod && method.GetParameters().Length == 0)
                        yield return method;
        }

        internal static ItemAsset Resolve(object element, CachingBcAssetRef reference)
        {
            if (reference.Guid != Guid.Empty || reference.LegacyId == 0) return null;
            IdentityIndex index;
            LiveAssetSnapshot live;
            string source;
            if (!RuntimeIndexRegistry.TryGetSnapshot(out index, out live) || live == null
                || !index.IsCrossSourceConflict(new AssetIdKey(EAssetType.ITEM, reference.LegacyId))
                || !live.TryGetDialogueSource(element, out source)) return null;
            var choice = ContextResolver.Resolve(index, EAssetType.ITEM, reference.LegacyId,
                new ResolveContext { CallerSourceKey = source, Dependencies = AssetsQueryInterceptor.DefaultDependencyProvider });
            Asset asset;
            return choice.IsConfirmed && live.TryGetAsset(choice.Resolved, out asset) ? asset as ItemAsset : null;
        }

        [HarmonyPrefix]
        static bool Prefix(object __instance, CachingBcAssetRef ____itemRef, ref ItemAsset __result)
        {
            var asset = Resolve(__instance, ____itemRef);
            if (asset == null) return true;
            __result = asset;
            return false;
        }
    }

    // SearchContents matches the reference itself, not the icon returned above.
    [HarmonyPatch(typeof(BlueprintSupply), "ItemRef", MethodType.Getter)]
    internal static class BlueprintInputRefPatch
    {
        [HarmonyPostfix]
        static void Postfix(BlueprintSupply __instance, ref CachingBcAssetRef __result)
        {
            var asset = BlueprintSourcePatch.Resolve(__instance, __result);
            if (asset != null) __result = new CachingBcAssetRef(asset);
        }
    }

    [HarmonyPatch]
    internal static class BlueprintMatchPatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(BlueprintSupply), "IsItem");
            yield return AccessTools.Method(typeof(BlueprintOutput), "IsItem");
        }

        [HarmonyPrefix]
        static bool Prefix(object __instance, CachingBcAssetRef ____itemRef, ItemAsset __0, ref bool __result)
        {
            var asset = BlueprintSourcePatch.Resolve(__instance, ____itemRef);
            if (asset == null) return true;
            __result = asset == __0;
            return false;
        }
    }
}
