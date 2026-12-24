using System;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Carriers;

namespace UnboundID.Patches
{
    /// <summary>
    /// Shared entry point for the seven Item constructor postfixes.
    ///
    /// Observation only: the postfix reads __instance.id, hands it to ItemConstructionMonitor
    /// (which only writes the weak identity side table and counters) and returns. No argument,
    /// return value or game object field is touched, and no exception is allowed to escape into
    /// the constructor.
    /// </summary>
    internal static class ItemConstructorObserver
    {
        internal static void Record(Item instance, int form)
        {
            try
            {
                ushort id = instance != null ? instance.id : (ushort)0;
                ItemConstructionMonitor.OnConstructed(instance, id, form);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("Item constructor observer (" + ItemForm.Name(form) + ") failed - " + exception.Message);
            }
        }
    }

    /// <summary>Item.cs:77  public Item(ushort newID, bool full)</summary>
    [HarmonyPatch(typeof(Item), MethodType.Constructor, new Type[] { typeof(ushort), typeof(bool) })]
    internal static class ItemCtorIdFullPatch
    {
        [HarmonyPostfix]
        internal static void Postfix(Item __instance)
        {
            ItemConstructorObserver.Record(__instance, ItemForm.IdAndFull);
        }
    }

    /// <summary>Item.cs:83  public Item(ItemAsset asset, EItemOrigin origin)</summary>
    [HarmonyPatch(typeof(Item), MethodType.Constructor, new Type[] { typeof(ItemAsset), typeof(EItemOrigin) })]
    internal static class ItemCtorAssetOriginPatch
    {
        [HarmonyPostfix]
        internal static void Postfix(Item __instance)
        {
            ItemConstructorObserver.Record(__instance, ItemForm.AssetAndOrigin);
        }
    }

    /// <summary>Item.cs:86  public Item(ushort newID, EItemOrigin origin)</summary>
    [HarmonyPatch(typeof(Item), MethodType.Constructor, new Type[] { typeof(ushort), typeof(EItemOrigin) })]
    internal static class ItemCtorIdOriginPatch
    {
        [HarmonyPostfix]
        internal static void Postfix(Item __instance)
        {
            ItemConstructorObserver.Record(__instance, ItemForm.IdAndOrigin);
        }
    }

    /// <summary>Item.cs:119 public Item(ushort newID, bool full, byte newQuality)</summary>
    [HarmonyPatch(typeof(Item), MethodType.Constructor, new Type[] { typeof(ushort), typeof(bool), typeof(byte) })]
    internal static class ItemCtorIdFullQualityPatch
    {
        [HarmonyPostfix]
        internal static void Postfix(Item __instance)
        {
            ItemConstructorObserver.Record(__instance, ItemForm.IdAndFullAndQuality);
        }
    }

    /// <summary>Item.cs:122 public Item(ushort newID, EItemOrigin origin, byte newQuality)</summary>
    [HarmonyPatch(typeof(Item), MethodType.Constructor, new Type[] { typeof(ushort), typeof(EItemOrigin), typeof(byte) })]
    internal static class ItemCtorIdOriginQualityPatch
    {
        [HarmonyPostfix]
        internal static void Postfix(Item __instance)
        {
            ItemConstructorObserver.Record(__instance, ItemForm.IdAndOriginAndQuality);
        }
    }

    /// <summary>Item.cs:147 public Item(ushort newID, byte newAmount, byte newQuality)</summary>
    [HarmonyPatch(typeof(Item), MethodType.Constructor, new Type[] { typeof(ushort), typeof(byte), typeof(byte) })]
    internal static class ItemCtorIdAmountQualityPatch
    {
        [HarmonyPostfix]
        internal static void Postfix(Item __instance)
        {
            ItemConstructorObserver.Record(__instance, ItemForm.IdAmountQuality);
        }
    }

    /// <summary>
    /// Item.cs:164 public Item(ushort newID, byte newAmount, byte newQuality, byte[] newState)
    /// The save/network read-back constructor: its body never calls Assets.find.
    /// </summary>
    [HarmonyPatch(typeof(Item), MethodType.Constructor, new Type[] { typeof(ushort), typeof(byte), typeof(byte), typeof(byte[]) })]
    internal static class ItemCtorIdAmountQualityStatePatch
    {
        [HarmonyPostfix]
        internal static void Postfix(Item __instance)
        {
            ItemConstructorObserver.Record(__instance, ItemForm.IdAmountQualityState);
        }
    }
}
