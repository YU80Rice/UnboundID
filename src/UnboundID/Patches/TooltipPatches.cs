using System;
using System.Reflection;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Index;

namespace UnboundID.Patches
{
    /// <summary>
    /// B7 primary hook: appends the stamped source origin line after SleekItem.updateItem writes
    /// the item name to button.TooltipText (Assembly-CSharp SleekItem::updateItem IL_006A).
    /// Covers inventory grids, clothing slots, nearby drops, vehicle trunks, and gun attachments
    /// across all Glazier backends without touching ItemAsset.itemName.
    /// </summary>
    [HarmonyPatch(typeof(SleekItem), "updateItem", new Type[] { typeof(ItemJar) })]
    internal static class SleekItemUpdateItemPatch
    {
        private static readonly FieldInfo ButtonField = AccessTools.Field(typeof(SleekItem), "button");
        private static readonly FieldInfo IsTemporaryField = AccessTools.Field(typeof(SleekItem), "isTemporary");

        [HarmonyPostfix]
        internal static void Postfix(SleekItem __instance, ItemJar newJar)
        {
            try
            {
                if (__instance == null)
                {
                    return;
                }

                if (IsTemporaryField != null)
                {
                    object tempValue = IsTemporaryField.GetValue(__instance);
                    if (tempValue is bool && (bool)tempValue)
                    {
                        return;
                    }
                }

                ItemJar jar = newJar ?? __instance.jar;
                if (jar == null || jar.item == null)
                {
                    return;
                }

                ItemIdentity identity;
                if (!TooltipIdentityResolver.TryResolve(jar.item, out identity))
                {
                    return;
                }

                if (ButtonField == null)
                {
                    return;
                }

                ISleekButton button = ButtonField.GetValue(__instance) as ISleekButton;
                if (button == null)
                {
                    return;
                }

                string currentTooltip = button.TooltipText;
                string augmented;
                if (TooltipSourceFormatter.Format(identity, currentTooltip, out augmented))
                {
                    button.TooltipText = augmented;
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("SleekItem.updateItem tooltip postfix failed: " + exception.Message);
            }
        }
    }

    /// <summary>
    /// B7 secondary hook: appends single-line source attribution to the world crosshair pickup hint
    /// produced by InteractableItem.checkHint (sole caller PlayerInteract.Update IL_02F4).
    /// </summary>
    [HarmonyPatch(typeof(InteractableItem), "checkHint")]
    internal static class InteractableItemCheckHintPatch
    {
        [HarmonyPostfix]
        internal static void Postfix(InteractableItem __instance, ref string text, bool __result)
        {
            try
            {
                if (!__result || __instance == null || string.IsNullOrEmpty(text))
                {
                    return;
                }

                Item item = __instance.item;
                if (item == null && __instance.jar != null)
                {
                    item = __instance.jar.item;
                }

                if (item == null)
                {
                    return;
                }

                ItemIdentity identity;
                if (!TooltipIdentityResolver.TryResolve(item, out identity))
                {
                    return;
                }

                string augmented;
                if (TooltipSourceFormatter.FormatHint(identity, text, out augmented))
                {
                    text = augmented;
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("InteractableItem.checkHint hint postfix failed: " + exception.Message);
            }
        }
    }
}
