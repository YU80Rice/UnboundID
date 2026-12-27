using System;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Index;
using UnboundID.Resolution;

namespace UnboundID.Patches
{
    internal static class DialogueTarget
    {
        // Explicit GUIDs stay on the game's GUID route. Never substitute a different NPC subtype.
        internal static bool UseOriginal<T>(object element, Guid guid, ushort id, ref T result, EAssetType type = EAssetType.NPC) where T : Asset
        {
            if (guid != Guid.Empty || id == 0) return true;
            IdentityIndex index;
            LiveAssetSnapshot live;
            string source;
            if (!RuntimeIndexRegistry.TryGetSnapshot(out index, out live)
                || live == null || !live.TryGetDialogueSource(element, out source)) return true;

            var choice = ContextResolver.Resolve(index, type, id, new ResolveContext
            {
                CallerSourceKey = source,
                Dependencies = AssetsQueryInterceptor.DefaultDependencyProvider
            });
            Asset asset;
            if (!choice.IsConfirmed || !live.TryGetAsset(choice.Resolved, out asset) || !(asset is T))
                return true;
            result = (T)asset;
            return false;
        }
    }

    [HarmonyPatch(typeof(DialogueResponse), "FindVendorAsset")]
    internal static class ResolveVendorRefPatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(DialogueResponse __instance, ref VendorAsset __result)
        {
#pragma warning disable 612
            return DialogueTarget.UseOriginal(__instance, __instance.vendorGuid, __instance.vendor, ref __result);
#pragma warning restore 612
        }
    }

    [HarmonyPatch(typeof(DialogueResponse), "FindQuestAsset")]
    internal static class ResolveQuestRefPatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(DialogueResponse __instance, ref QuestAsset __result)
        {
#pragma warning disable 612
            return DialogueTarget.UseOriginal(__instance, __instance.questGuid, __instance.quest, ref __result);
#pragma warning restore 612
        }
    }

    [HarmonyPatch(typeof(DialogueResponse), "FindDialogueAsset")]
    internal static class ResolveDialogueRefPatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(DialogueResponse __instance, ref DialogueAsset __result)
        {
#pragma warning disable 612
            return DialogueTarget.UseOriginal(__instance, __instance.dialogueGuid, __instance.dialogue, ref __result);
#pragma warning restore 612
        }
    }

    [HarmonyPatch(typeof(DialogueMessage), "FindPrevDialogueAsset")]
    internal static class ResolvePrevDialogueRefPatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(DialogueMessage __instance, ref DialogueAsset __result)
        {
#pragma warning disable 612
            return DialogueTarget.UseOriginal(__instance, __instance.prevGuid, __instance.prev, ref __result);
#pragma warning restore 612
        }
    }

    [HarmonyPatch(typeof(NPCQuestCondition), "GetQuestAsset")]
    internal static class NPCQuestConditionSourcePatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(NPCQuestCondition __instance, ref QuestAsset __result)
        {
            var reference = __instance.QuestAssetRef;
            return DialogueTarget.UseOriginal(__instance, reference.Guid, reference.LegacyId, ref __result);
        }
    }

    [HarmonyPatch(typeof(NPCQuestReward), "GetQuestAsset")]
    internal static class NPCQuestRewardSourcePatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(NPCQuestReward __instance, ref QuestAsset __result)
        {
            var reference = __instance.QuestAssetRef;
            return DialogueTarget.UseOriginal(__instance, reference.Guid, reference.LegacyId, ref __result);
        }
    }
}
