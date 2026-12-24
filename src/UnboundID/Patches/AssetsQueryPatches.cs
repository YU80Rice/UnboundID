using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Resolution;

namespace UnboundID.Patches
{
    /// <summary>
    /// E1 leaf prefix: Assets.find(EAssetType type, ushort id).
    /// Read-only disambiguation against immutable RuntimeIndexRegistry snapshots when multiple mods
    /// share the same Item ID; passes through immediately when bypassed, before index ready, on
    /// non-ITEM types, on single-candidate IDs, or when caller context is absent/ambiguous.
    /// </summary>
    [HarmonyPatch(typeof(Assets), "find", new Type[] { typeof(EAssetType), typeof(ushort) })]
    internal static class AssetsFindByTypeIdPatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(EAssetType type, ushort id, ref Asset __result)
        {
            try
            {
                IdentityIndex index;
                LiveAssetSnapshot liveAssets;
                RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets);

                bool shouldOverride;
                Asset resolvedAsset;
                IdentityRecord ignoredRecord;
                bool ignoredConflict;
                if (AssetsQueryInterceptor.TryResolveByTypeAndId(
                        type,
                        id,
                        index,
                        liveAssets,
                        AssetsQueryInterceptor.DefaultDependencyProvider,
                        out shouldOverride,
                        out resolvedAsset,
                        out ignoredRecord,
                        out ignoredConflict)
                    && shouldOverride)
                {
                    __result = resolvedAsset;
                    return false;
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B3 Assets.find(type,id) prefix failed - " + exception.Message);
            }

            return true;
        }
    }

    /// <summary>
    /// E2 leaf prefix: Assets.find(Guid GUID).
    /// Disambiguates duplicate cross-source GUIDs only when an unambiguous caller context is active.
    ///
    /// D3 fix (live U3DS LogOutput): Assets carries TWO single-Guid-argument overloads —
    ///   public static Asset find(Guid GUID)   (non-generic leaf, dump-assets.txt:114)
    ///   public static T     find<T>(Guid guid) (generic wrapper, dump-assets.txt:115)
    /// They differ only in return type / generic-ness, so the attribute form
    ///   [HarmonyPatch(typeof(Assets), "find", new Type[] { typeof(Guid) })]
    /// makes Harmony's own reflection lookup throw AmbiguousMatchException and the patch never applies.
    /// Binding via [HarmonyTargetMethod] below instead: we walk Public|Static methods named "find",
    /// require exactly one Guid parameter AND !IsGenericMethodDefinition, so only the non-generic leaf
    /// matches. The generic find<T>(Guid) (E3) needs no separate patch: its IL_0001 calls find(Guid)
    /// (il-find-guid.txt), i.e. it is a pure wrapper of the leaf we now hook, so E3 is covered transitively.
    /// GetMethod("find", new[]{ typeof(Guid) }) is deliberately NOT used — it throws the same
    /// AmbiguousMatchException. If no non-generic overload is found we return null so Harmony reports
    /// loudly instead of silently binding a wrong overload.
    /// </summary>
    [HarmonyPatch(typeof(Assets))]
    internal static class AssetsFindByGuidPatch
    {
        [HarmonyTargetMethod]
        internal static MethodBase TargetMethod()
        {
            MethodInfo[] methods = typeof(Assets).GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo method = methods[i];
                if (!string.Equals(method.Name, "find", StringComparison.Ordinal)
                    || method.IsGenericMethodDefinition)
                {
                    continue;
                }

                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length == 1 && parameters[0].ParameterType == typeof(Guid))
                {
                    return method;
                }
            }

            return null;
        }

        [HarmonyPrefix]
        internal static bool Prefix(Guid GUID, ref Asset __result)
        {
            try
            {
                IdentityIndex index;
                LiveAssetSnapshot liveAssets;
                RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets);

                bool shouldOverride;
                Asset resolvedAsset;
                IdentityRecord ignoredRecord;
                if (AssetsQueryInterceptor.TryResolveByGuid(
                        GUID,
                        index,
                        liveAssets,
                        AssetsQueryInterceptor.DefaultDependencyProvider,
                        out shouldOverride,
                        out resolvedAsset,
                        out ignoredRecord)
                    && shouldOverride)
                {
                    __result = resolvedAsset;
                    return false;
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B3 Assets.find(Guid) prefix failed - " + exception.Message);
            }

            return true;
        }
    }

    internal static class ItemGetAssetContextHelper
    {
        internal static bool PushForItem(Item item, string siteLabel)
        {
            ItemIdentity identity;
            if (item == null
                || !ItemIdentityTable.TryGet(item, out identity)
                || identity == null
                || !identity.Stamped
                || string.IsNullOrEmpty(identity.SourceKey))
            {
                return false;
            }

            return AssetsFindContextScope.PushContext(
                new ResolveContext
                {
                    CallerSourceKey = identity.SourceKey,
                    Dependencies = AssetsQueryInterceptor.DefaultDependencyProvider
                },
                identity,
                siteLabel);
        }
    }

    /// <summary>
    /// Context injection on non-generic Item.GetAsset().
    /// Uses TargetMethod to avoid AmbiguousMatchException with generic Item.GetAsset<T>().
    /// </summary>
    [HarmonyPatch(typeof(Item))]
    internal static class ItemGetAssetPatch
    {
        [HarmonyTargetMethod]
        internal static MethodBase TargetMethod()
        {
            MethodInfo[] methods = typeof(Item).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            for (int i = 0; i < methods.Length; i++)
            {
                if (string.Equals(methods[i].Name, "GetAsset", StringComparison.Ordinal)
                    && !methods[i].IsGenericMethodDefinition
                    && methods[i].GetParameters().Length == 0)
                {
                    return methods[i];
                }
            }

            return null;
        }

        [HarmonyPrefix]
        internal static void Prefix(Item __instance, out bool __state)
        {
            __state = false;
            try
            {
                __state = ItemGetAssetContextHelper.PushForItem(__instance, "Item.GetAsset");
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B3 Item.GetAsset prefix failed - " + exception.Message);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            AssetsFindContextScope.PopContext(__state);
        }
    }

    internal static class ItemCtorContextHelper
    {
        internal static void Begin(ushort expectedId)
        {
            try
            {
                AssetsFindContextScope.BeginCtorCapture(expectedId);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B3 Item..ctor capture begin failed - " + exception.Message);
            }
        }

        internal static void EndAndStamp(Item instance, Exception exception, string siteLabel)
        {
            try
            {
                IdentityRecord record;
                bool inConflictGroup;
                bool captured = AssetsFindContextScope.EndCtorCapture(out record, out inConflictGroup);
                if (exception == null && captured && instance != null && record != null)
                {
                    ItemIdentityTable.Stamp(
                        instance,
                        ItemIdentity.FromRecord(record, inConflictGroup, "b3-ctor", siteLabel));
                }
            }
            catch (Exception ex)
            {
                UnboundIDPlugin.SafeLogWarning("B3 Item..ctor capture finalize failed - " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Captures context-resolved Assets.find identity inside Item(ushort newID, EItemOrigin origin)
    /// and stamps the Item immediately in Finalizer before outer context pops or delayed monitor flushes.
    /// </summary>
    [HarmonyPatch(typeof(Item), MethodType.Constructor, new Type[] { typeof(ushort), typeof(EItemOrigin) })]
    internal static class ItemCtorIdOriginContextPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(ushort newID)
        {
            ItemCtorContextHelper.Begin(newID);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(Item __instance, Exception __exception)
        {
            ItemCtorContextHelper.EndAndStamp(__instance, __exception, "Item(ushort,EItemOrigin)");
        }
    }

    /// <summary>
    /// Captures context-resolved Assets.find identity inside Item(ushort newID, EItemOrigin origin, byte newQuality).
    /// </summary>
    [HarmonyPatch(typeof(Item), MethodType.Constructor, new Type[] { typeof(ushort), typeof(EItemOrigin), typeof(byte) })]
    internal static class ItemCtorIdOriginQualityContextPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(ushort newID)
        {
            ItemCtorContextHelper.Begin(newID);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(Item __instance, Exception __exception)
        {
            ItemCtorContextHelper.EndAndStamp(__instance, __exception, "Item(ushort,EItemOrigin,byte)");
        }
    }

    /// <summary>
    /// Captures context-resolved Assets.find identity inside Item(ushort newID, byte newAmount, byte newQuality).
    /// </summary>
    [HarmonyPatch(typeof(Item), MethodType.Constructor, new Type[] { typeof(ushort), typeof(byte), typeof(byte) })]
    internal static class ItemCtorIdAmountQualityContextPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(ushort newID)
        {
            ItemCtorContextHelper.Begin(newID);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(Item __instance, Exception __exception)
        {
            ItemCtorContextHelper.EndAndStamp(__instance, __exception, "Item(ushort,byte,byte)");
        }
    }

    /// <summary>
    /// Pushes the weapon asset's source key around Attachments.updateAttachments so sight, tactical,
    /// grip, barrel, and magazine queries disambiguate from the gun's mod (or declared dependencies).
    /// </summary>
    [HarmonyPatch(typeof(Attachments), "updateAttachments", new Type[] { typeof(byte[]), typeof(bool) })]
    internal static class AttachmentsUpdateAttachmentsPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(Attachments __instance, out bool __state)
        {
            __state = false;
            try
            {
                ItemGunAsset gunAsset = __instance != null ? __instance.gunAsset : null;
                if (gunAsset == null)
                {
                    return;
                }

                IdentityIndex index;
                LiveAssetSnapshot liveAssets;
                string gunSourceKey = null;
                if (RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets)
                    && liveAssets != null
                    && liveAssets.TryGetSourceKey(gunAsset, out gunSourceKey)
                    && !string.IsNullOrEmpty(gunSourceKey))
                {
                    __state = AssetsFindContextScope.PushContext(
                        new ResolveContext
                        {
                            CallerSourceKey = gunSourceKey,
                            Dependencies = AssetsQueryInterceptor.DefaultDependencyProvider
                        },
                        null,
                        "Attachments.updateAttachments");
                    return;
                }

                SourceKeyResult resolved = SourceKeyResolver.Resolve(gunAsset);
                if (!string.IsNullOrEmpty(resolved.SourceKey))
                {
                    __state = AssetsFindContextScope.PushContext(
                        new ResolveContext
                        {
                            CallerSourceKey = resolved.SourceKey,
                            Dependencies = AssetsQueryInterceptor.DefaultDependencyProvider
                        },
                        null,
                        "Attachments.updateAttachments");
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("B3 Attachments.updateAttachments prefix failed - " + exception.Message);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            AssetsFindContextScope.PopContext(__state);
        }
    }
}
