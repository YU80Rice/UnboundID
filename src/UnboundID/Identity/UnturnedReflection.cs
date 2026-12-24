using System;
using System.Collections.Generic;
using System.Reflection;
using SDG.Unturned;

namespace UnboundID.Identity
{
    /// <summary>
    /// The single place in UnboundID that touches internal game members.
    /// Everything else uses public API only.
    /// Verified against U3-SDK source:
    ///   Asset.origin        internal AssetOrigin            Bundles/Asset.cs:47
    ///   Assets.assetOrigins internal static List&lt;AssetOrigin&gt; Bundles/Assets.cs:324
    /// AssetOrigin.workshopFileId, AssetOrigin.name and AssetOrigin.GetAssets() are public
    /// (Bundles/AssetOrigin.cs:23,:28,:33) and are read without reflection.
    /// Failures are recorded as text so the diagnostics report can show exactly what broke.
    /// </summary>
    internal static class UnturnedReflection
    {
        private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly object Sync = new object();

        private static bool originFieldResolved;
        private static FieldInfo originField;
        private static string originFieldError;

        private static bool originsFieldResolved;
        private static FieldInfo originsField;
        private static string originsFieldError;

        private static bool mappingFieldResolved;
        private static FieldInfo currentMappingField;
        private static FieldInfo assetDictionaryField;
        private static FieldInfo assetListField;
        private static FieldInfo legacyAssetsTableField;
        private static string mappingFieldError;

        public static string OriginFieldError
        {
            get { EnsureOriginField(); return originFieldError; }
        }

        public static string OriginsFieldError
        {
            get { EnsureOriginsField(); return originsFieldError; }
        }

        public static bool IsOriginFieldAvailable
        {
            get { EnsureOriginField(); return originField != null; }
        }

        /// <summary>
        /// Read-only diagnostic exit for mappingFieldError (same style as OriginFieldError /
        /// OriginsFieldError). Ensures the reflection fields have been resolved once, then returns the
        /// last error text (null when capture can work). Does not throw and does not change capture.
        /// </summary>
        public static string CurrentMappingFieldError
        {
            get { EnsureCurrentMappingFields(); return mappingFieldError; }
        }

        /// <summary>
        /// Captures the CURRENT original asset mapping without following redirectors. Reads
        /// Assets.currentAssetMapping (private static), its public fields assetDictionary, assetList and
        /// legacyAssetsTable (Assets.cs:18-34), and public Assets.isLoading (Assets.cs:203). Any missing
        /// field, wrong type, null mapping, or exception returns false; callers must not take over then.
        /// NOTE: the body reads Assets.isLoading; offline harness must never call this method.
        /// </summary>
        public static bool TryCaptureCurrentAssetMapping(out AssetMappingObservation observation)
        {
            observation = null;
            EnsureCurrentMappingFields();
            if (currentMappingField == null || assetDictionaryField == null || assetListField == null || legacyAssetsTableField == null)
            {
                return false;
            }

            try
            {
                object mapping = currentMappingField.GetValue(null);
                if (mapping == null)
                {
                    return false;
                }

                Dictionary<Guid, Asset> assetDictionary = assetDictionaryField.GetValue(mapping) as Dictionary<Guid, Asset>;
                List<Asset> assetList = assetListField.GetValue(mapping) as List<Asset>;
                Dictionary<EAssetType, Dictionary<ushort, Asset>> legacyAssetsTable =
                    legacyAssetsTableField.GetValue(mapping) as Dictionary<EAssetType, Dictionary<ushort, Asset>>;
                if (assetDictionary == null || assetList == null || legacyAssetsTable == null)
                {
                    return false;
                }

                bool loading = Assets.isLoading;
                observation = new AssetMappingObservation
                {
                    Mapping = mapping,
                    AssetDictionary = assetDictionary,
                    AssetList = assetList,
                    LegacyAssetsTable = legacyAssetsTable,
                    IsLoading = loading,
                    IsUsable = !loading && assetDictionary.Count > 0 && assetList.Count > 0
                };
                return true;
            }
            catch (Exception exception)
            {
                mappingFieldError = "Reading Assets.currentAssetMapping failed: " + exception;
                return false;
            }
        }

        private static void EnsureCurrentMappingFields()
        {
            if (mappingFieldResolved)
            {
                return;
            }

            lock (Sync)
            {
                if (mappingFieldResolved)
                {
                    return;
                }

                mappingFieldResolved = true;
                try
                {
                    currentMappingField = typeof(Assets).GetField("currentAssetMapping", StaticAny);
                    if (currentMappingField == null)
                    {
                        mappingFieldError = "Field Assets.currentAssetMapping was not found; expected private static AssetMapping per Assets.cs:86.";
                        return;
                    }

                    Type mappingType = currentMappingField.FieldType;
                    assetDictionaryField = mappingType.GetField("assetDictionary", InstanceAny);
                    assetListField = mappingType.GetField("assetList", InstanceAny);
                    legacyAssetsTableField = mappingType.GetField("legacyAssetsTable", InstanceAny);
                    if (assetDictionaryField == null || assetDictionaryField.FieldType != typeof(Dictionary<Guid, Asset>)
                        || assetListField == null || assetListField.FieldType != typeof(List<Asset>)
                        || legacyAssetsTableField == null || legacyAssetsTableField.FieldType != typeof(Dictionary<EAssetType, Dictionary<ushort, Asset>>))
                    {
                        mappingFieldError = "AssetMapping fields assetDictionary/assetList/legacyAssetsTable did not match expected types.";
                        assetDictionaryField = null;
                        assetListField = null;
                        legacyAssetsTableField = null;
                    }
                }
                catch (Exception exception)
                {
                    mappingFieldError = "Resolving Assets.currentAssetMapping fields failed: " + exception;
                }
            }
        }

        public static bool IsOriginsFieldAvailable
        {
            get { EnsureOriginsField(); return originsField != null; }
        }

        public static bool TryGetAssetOrigin(Asset asset, out AssetOrigin origin)
        {
            origin = null;
            if (asset == null)
            {
                return false;
            }

            EnsureOriginField();
            FieldInfo field = originField;
            if (field == null)
            {
                return false;
            }

            try
            {
                origin = field.GetValue(asset) as AssetOrigin;
                return origin != null;
            }
            catch (Exception exception)
            {
                originFieldError = "Reading Asset.origin failed: " + exception;
                return false;
            }
        }

        public static bool TryGetAssetOrigins(out List<AssetOrigin> origins)
        {
            origins = null;
            EnsureOriginsField();
            FieldInfo field = originsField;
            if (field == null)
            {
                return false;
            }

            try
            {
                origins = field.GetValue(null) as List<AssetOrigin>;
                if (origins == null)
                {
                    originsFieldError = "Assets.assetOrigins was null (expected a List<AssetOrigin>).";
                    return false;
                }
                return true;
            }
            catch (Exception exception)
            {
                originsFieldError = "Reading Assets.assetOrigins failed: " + exception;
                return false;
            }
        }

        private static void EnsureOriginField()
        {
            if (originFieldResolved)
            {
                return;
            }

            lock (Sync)
            {
                if (originFieldResolved)
                {
                    return;
                }

                originFieldResolved = true;
                try
                {
                    originField = typeof(Asset).GetField("origin", InstanceAny);
                    if (originField == null)
                    {
                        originFieldError = "Field Asset.origin was not found; expected internal AssetOrigin per Bundles/Asset.cs:47.";
                    }
                    else if (originField.FieldType != typeof(AssetOrigin))
                    {
                        originFieldError = "Field Asset.origin has unexpected type " + originField.FieldType.FullName + ".";
                        originField = null;
                    }
                }
                catch (Exception exception)
                {
                    originFieldError = "Resolving Asset.origin failed: " + exception;
                }
            }
        }

        private static void EnsureOriginsField()
        {
            if (originsFieldResolved)
            {
                return;
            }

            lock (Sync)
            {
                if (originsFieldResolved)
                {
                    return;
                }

                originsFieldResolved = true;
                try
                {
                    originsField = typeof(Assets).GetField("assetOrigins", StaticAny);
                    if (originsField == null)
                    {
                        originsFieldError = "Field Assets.assetOrigins was not found; expected internal static List<AssetOrigin> per Bundles/Assets.cs:324.";
                    }
                }
                catch (Exception exception)
                {
                    originsFieldError = "Resolving Assets.assetOrigins failed: " + exception;
                }
            }
        }
    }

    internal sealed class AssetMappingObservation
    {
        internal object Mapping;
        internal Dictionary<Guid, Asset> AssetDictionary;
        internal List<Asset> AssetList;
        internal Dictionary<EAssetType, Dictionary<ushort, Asset>> LegacyAssetsTable;
        internal bool IsLoading;
        internal bool IsUsable;
    }
}
