using System;
using System.Collections.Generic;
using SDG.Unturned;
using UnboundID.Index;

namespace UnboundID.Identity
{
    internal sealed class CollectionResult
    {
        public List<IdentityRecord> Records = new List<IdentityRecord>();
        public Dictionary<IdentityRecord, Asset> LiveAssets = new Dictionary<IdentityRecord, Asset>(ReferenceEqualityComparer<IdentityRecord>.Instance);
        public Dictionary<AssetOrigin, string> OriginRoots = new Dictionary<AssetOrigin, string>();
        public List<string> Warnings = new List<string>();
        public string Error;
        public int OriginCount;
        public int EmptyOriginCount;
    }

    /// <summary>
    /// Snapshots every registered asset into identity records.
    /// Source of truth is Assets.assetOrigins + AssetOrigin.GetAssets() rather than the current
    /// asset mapping, because the mapping only keeps the winning asset per (type,id) and differs
    /// between client and server contexts (Bundles/Assets.cs:895-925 drops later duplicates).
    /// </summary>
    internal static class IdentityCollector
    {
        public static CollectionResult Collect(IReadOnlyDictionary<AssetOrigin, string> originRootHints)
        {
            CollectionResult result = new CollectionResult();

            List<AssetOrigin> origins;
            if (!UnturnedReflection.TryGetAssetOrigins(out origins))
            {
                result.Error = UnturnedReflection.OriginsFieldError ?? "Assets.assetOrigins is unavailable.";
                return result;
            }

            result.OriginCount = origins.Count;
            Dictionary<AssetOrigin, SourceKeyResult> originCache = new Dictionary<AssetOrigin, SourceKeyResult>();
            Dictionary<string, SourceKeyResult> nameCache = new Dictionary<string, SourceKeyResult>(StringComparer.Ordinal);

            for (int originIndex = 0; originIndex < origins.Count; originIndex++)
            {
                AssetOrigin origin = origins[originIndex];
                if (origin == null)
                {
                    result.Warnings.Add("Assets.assetOrigins contained a null entry.");
                    continue;
                }

                string root = ResolveOriginRoot(origin, originRootHints, result);

                IReadOnlyList<Asset> assets = origin.GetAssets();
                if (assets == null)
                {
                    result.Warnings.Add("Origin '" + SafeOriginName(origin) + "' returned a null asset list.");
                    continue;
                }

                if (assets.Count == 0)
                {
                    result.EmptyOriginCount++;
                    continue;
                }

                for (int assetIndex = 0; assetIndex < assets.Count; assetIndex++)
                {
                    Asset asset = assets[assetIndex];
                    if (asset == null)
                    {
                        result.Warnings.Add("Origin '" + SafeOriginName(origin) + "' contained a null asset entry.");
                        continue;
                    }

                    SourceKeyResult source = ResolveSourceKey(asset, originCache, nameCache);
                    IdentityRecord record = new IdentityRecord
                    {
                        Type = asset.assetCategory,
                        Id = asset.id,
                        Guid = asset.GUID,
                        Name = asset.name ?? string.Empty,
                        AssetClassName = asset.GetType().Name,
                        SourceKey = source.SourceKey,
                        OriginName = source.OriginName,
                        OriginDisplayName = SourceKeyResolver.DeriveDisplayName(source.SourceKey, root),
                        RelativePath = RelativeTo(asset.absoluteOriginFilePath, root),
                        SourceMethod = source.Method
                    };
                    result.Records.Add(record);
                    result.LiveAssets[record] = asset;
                }
            }

            return result;
        }

        /// <summary>
        /// Very cheap asset count used by the stability watchdog: reads the origin lists only,
        /// it does not build identity records.
        /// </summary>
        public static bool TryCountAssets(out int assetCount)
        {
            assetCount = 0;
            List<AssetOrigin> origins;
            if (!UnturnedReflection.TryGetAssetOrigins(out origins))
            {
                return false;
            }

            for (int index = 0; index < origins.Count; index++)
            {
                AssetOrigin origin = origins[index];
                if (origin == null)
                {
                    continue;
                }

                IReadOnlyList<Asset> assets = origin.GetAssets();
                if (assets != null)
                {
                    assetCount += assets.Count;
                }
            }

            return true;
        }

        public static string NormalizeSlashes(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return path;
            }

            return path.Replace('\\', '/');
        }

        public static string NormalizeRoot(string path)
        {
            string normalized = NormalizeSlashes(path);
            if (string.IsNullOrEmpty(normalized))
            {
                return string.Empty;
            }

            return normalized.TrimEnd('/');
        }

        /// <summary>
        /// Removes the origin root prefix. Empty paths mean the asset was created at runtime
        /// (Bundles/Asset.cs:96-99), which is stored as the literal "runtime".
        /// </summary>
        public static string RelativeTo(string absolutePath, string normalizedRoot)
        {
            if (string.IsNullOrEmpty(absolutePath))
            {
                return IdentityRecord.RuntimePath;
            }

            string normalized = NormalizeSlashes(absolutePath);
            if (!string.IsNullOrEmpty(normalizedRoot))
            {
                string prefix = normalizedRoot.EndsWith("/", StringComparison.Ordinal) ? normalizedRoot : normalizedRoot + "/";
                if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return normalized.Substring(prefix.Length);
                }

                if (string.Equals(normalized, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    int lastSlash = normalized.LastIndexOf('/');
                    return lastSlash >= 0 ? normalized.Substring(lastSlash + 1) : normalized;
                }
            }

            int slash = normalized.LastIndexOf('/');
            return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
        }

        private static string ResolveOriginRoot(AssetOrigin origin, IReadOnlyDictionary<AssetOrigin, string> originRootHints, CollectionResult result)
        {
            string hint;
            if (originRootHints != null && originRootHints.TryGetValue(origin, out hint) && !string.IsNullOrEmpty(hint))
            {
                return NormalizeRoot(hint);
            }

            string derived = NormalizeRoot(ComputeCommonDirectoryPrefix(origin));
            if (derived.Length == 0)
            {
                result.Warnings.Add("Origin '" + SafeOriginName(origin) + "' has no search-location root hint and no common directory prefix; falling back to file names for relative paths.");
            }
            return derived;
        }

        private static SourceKeyResult ResolveSourceKey(Asset asset, Dictionary<AssetOrigin, SourceKeyResult> originCache, Dictionary<string, SourceKeyResult> nameCache)
        {
            AssetOrigin origin;
            if (UnturnedReflection.TryGetAssetOrigin(asset, out origin))
            {
                SourceKeyResult cached;
                if (!originCache.TryGetValue(origin, out cached))
                {
                    cached = SourceKeyResolver.ResolveForOrigin(origin);
                    originCache[origin] = cached;
                }
                return cached;
            }

            string originName;
            try
            {
                originName = asset.GetOriginName();
            }
            catch (Exception)
            {
                originName = null;
            }

            string cacheKey = originName ?? string.Empty;
            SourceKeyResult fromName;
            if (!nameCache.TryGetValue(cacheKey, out fromName))
            {
                fromName = SourceKeyResolver.ResolveFromOriginName(originName);
                nameCache[cacheKey] = fromName;
            }
            return fromName;
        }

        private static string SafeOriginName(AssetOrigin origin)
        {
            try
            {
                return origin != null ? (origin.name ?? "(unnamed)") : "(null)";
            }
            catch (Exception)
            {
                return "(unreadable)";
            }
        }

        private static string ComputeCommonDirectoryPrefix(AssetOrigin origin)
        {
            IReadOnlyList<Asset> assets = origin.GetAssets();
            if (assets == null || assets.Count == 0)
            {
                return string.Empty;
            }

            string[] firstSegments = null;
            int common = 0;

            for (int index = 0; index < assets.Count; index++)
            {
                Asset asset = assets[index];
                if (asset == null)
                {
                    continue;
                }

                string path = NormalizeSlashes(asset.absoluteOriginFilePath);
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }

                int slash = path.LastIndexOf('/');
                if (slash <= 0)
                {
                    continue;
                }

                string[] segments = path.Substring(0, slash).Split('/');
                if (firstSegments == null)
                {
                    firstSegments = segments;
                    common = segments.Length;
                    continue;
                }

                int limit = Math.Min(common, segments.Length);
                int matched = 0;
                while (matched < limit && string.Equals(firstSegments[matched], segments[matched], StringComparison.OrdinalIgnoreCase))
                {
                    matched++;
                }

                common = matched;
                if (common == 0)
                {
                    break;
                }
            }

            if (firstSegments == null || common <= 0)
            {
                return string.Empty;
            }

            return string.Join("/", firstSegments, 0, common);
        }
    }
}
