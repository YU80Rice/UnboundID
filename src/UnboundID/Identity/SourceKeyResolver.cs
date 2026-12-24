using System;
using System.Globalization;
using SDG.Unturned;

namespace UnboundID.Identity
{
    internal readonly struct SourceKeyResult
    {
        public readonly string SourceKey;
        public readonly string OriginName;
        public readonly SourceKeyMethod Method;

        public SourceKeyResult(string sourceKey, string originName, SourceKeyMethod method)
        {
            SourceKey = sourceKey;
            OriginName = originName;
            Method = method;
        }
    }

    /// <summary>
    /// Derives the stable per-origin half of an identity.
    /// Priority (as specified for P1):
    ///   1. reflected Asset.origin + AssetOrigin.workshopFileId (Bundles/Asset.cs:47, Bundles/AssetOrigin.cs:33)
    ///   2. numeric workshop id parsed out of Asset.GetOriginName() (Bundles/Asset.cs:91)
    ///   3. the origin name string itself
    /// Workshop origins are named "Workshop File ({id})" by Bundles/Assets.cs FindOrAddWorkshopFileOrigin,
    /// so strategy 2 repairs the identity even if the internal field is ever renamed.
    /// </summary>
    internal static class SourceKeyResolver
    {
        public static SourceKeyResult Resolve(Asset asset)
        {
            AssetOrigin origin;
            if (UnturnedReflection.TryGetAssetOrigin(asset, out origin))
            {
                return ResolveForOrigin(origin);
            }

            string originName = null;
            try
            {
                originName = asset != null ? asset.GetOriginName() : null;
            }
            catch (Exception)
            {
                originName = null;
            }
            return ResolveFromOriginName(originName);
        }

        public static SourceKeyResult ResolveForOrigin(AssetOrigin origin)
        {
            if (origin == null)
            {
                return ResolveFromOriginName(null);
            }

            string name = origin.name ?? string.Empty;
            ulong workshopFileId = origin.workshopFileId;
            if (workshopFileId != 0UL)
            {
                return new SourceKeyResult("workshop:" + workshopFileId.ToString(CultureInfo.InvariantCulture), name, SourceKeyMethod.WorkshopFileId);
            }

            return new SourceKeyResult("origin:" + NormalizeName(name), name, SourceKeyMethod.OriginNameLiteral);
        }

        public static SourceKeyResult ResolveFromOriginName(string originName)
        {
            ulong workshopFileId;
            if (WorkshopIdParser.TryParse(originName, out workshopFileId))
            {
                return new SourceKeyResult("workshop:" + workshopFileId.ToString(CultureInfo.InvariantCulture), originName, SourceKeyMethod.OriginNameWorkshopId);
            }

            return new SourceKeyResult("origin:" + NormalizeName(originName), originName ?? "Unknown", SourceKeyMethod.OriginNameLiteral);
        }

        /// <summary>
        /// Human-readable workshop package name from the recorded origin root. Observed roots in the live
        /// game logs:
        ///   ...\workshop\content\304930\2617687827\中国南方\Bundles -&gt; 中国南方
        ///   ...\workshop\content\304930\2683620106\Arid\Bundles     -&gt; Arid
        ///   ...\workshop\content\304930\2450493125                  -&gt; empty (caller falls back to OriginName)
        /// The segment immediately after the numeric workshop id is the mod folder; a trailing Bundles body
        /// is the asset search root, not the package name. Returns empty when no safe folder segment exists.
        /// </summary>
        public static string DeriveDisplayName(string sourceKey, string originRoot)
        {
            const string WorkshopPrefix = "workshop:";
            if (string.IsNullOrEmpty(sourceKey)
                || !sourceKey.StartsWith(WorkshopPrefix, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(originRoot))
            {
                return string.Empty;
            }

            string workshopId = sourceKey.Substring(WorkshopPrefix.Length);
            if (workshopId.Length == 0)
            {
                return string.Empty;
            }

            string normalized = originRoot.Replace('\\', '/').TrimEnd('/');
            if (normalized.Length == 0)
            {
                return string.Empty;
            }

            string[] segments = normalized.Split('/');
            int idIndex = -1;
            for (int i = segments.Length - 1; i >= 0; i--)
            {
                if (string.Equals(segments[i], workshopId, StringComparison.Ordinal))
                {
                    idIndex = i;
                    break;
                }
            }

            if (idIndex < 0 || idIndex + 1 >= segments.Length)
            {
                return string.Empty;
            }

            string candidate = segments[idIndex + 1].Trim();
            if (candidate.Length == 0 || IsAllDigits(candidate))
            {
                return string.Empty;
            }

            if (string.Equals(candidate, "Bundles", StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate, "Content", StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate, "Maps", StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate, "Map", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            return candidate;
        }

        private static bool IsAllDigits(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] < '0' || value[i] > '9')
                {
                    return false;
                }
            }

            return true;
        }

        internal static string NormalizeName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return "unknown";
            }

            string trimmed = name.Trim();
            return trimmed.Length == 0 ? "unknown" : trimmed;
        }
    }
}
