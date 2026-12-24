using System;

namespace UnboundID.Carriers
{
    /// <summary>
    /// Formats the UnboundID source attribution suffix appended to item tooltips and world hints.
    /// Visible text:
    ///   tooltip: &lt;name&gt;\n来源：&lt;package&gt;（&lt;workshopId&gt;）[\n⚠ 此物品与其他模组存在 ID 冲突]
    ///   hint:    &lt;hint&gt; 来源：&lt;package&gt;（&lt;workshopId&gt;）[ ⚠ 此物品与其他模组存在 ID 冲突]
    /// Idempotence is decided by the exact suffix generated for this identity, never by a generic
    /// substring such as "来源：" (the original name/hint may legitimately contain it).
    /// </summary>
    internal static class TooltipSourceFormatter
    {
        internal const string MarkerToken = "来源：";
        internal const string MarkerPrefix = "来源：";
        internal const string ConflictLine = "⚠ 此物品与其他模组存在 ID 冲突";
        internal const string ConflictBadge = ConflictLine;

        internal static bool Format(ItemIdentity identity, string currentTooltip, out string augmented)
        {
            augmented = currentTooltip;
            string attributionText;
            if (!TryBuildAttributionText(identity, currentTooltip, out attributionText))
            {
                return false;
            }

            string suffix = identity.InConflictGroup
                ? string.Concat("\n", attributionText, "\n", ConflictLine)
                : string.Concat("\n", attributionText);

            if (currentTooltip.EndsWith(suffix, StringComparison.Ordinal))
            {
                return false;
            }

            augmented = string.Concat(currentTooltip, suffix);
            return true;
        }

        internal static bool FormatHint(ItemIdentity identity, string currentHint, out string augmented)
        {
            augmented = currentHint;
            string attributionText;
            if (!TryBuildAttributionText(identity, currentHint, out attributionText))
            {
                return false;
            }

            string suffix = identity.InConflictGroup
                ? string.Concat(" ", attributionText, " ", ConflictLine)
                : string.Concat(" ", attributionText);

            if (currentHint.EndsWith(suffix, StringComparison.Ordinal))
            {
                return false;
            }

            augmented = string.Concat(currentHint, suffix);
            return true;
        }

        internal static string BuildSourceLabel(ItemIdentity identity)
        {
            if (identity == null)
            {
                return string.Empty;
            }

            string displayName = NormalizeSingleLine(identity.OriginDisplayName);
            string originName = NormalizeSingleLine(identity.OriginName);
            string sourceKey = NormalizeSingleLine(identity.SourceKey);
            string name = displayName.Length > 0 ? displayName : originName;

            if (name.Length == 0)
            {
                return sourceKey;
            }

            string workshopId;
            if (TryGetWorkshopId(sourceKey, out workshopId))
            {
                if (name.IndexOf(workshopId, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return name;
                }

                return string.Concat(name, "（", workshopId, "）");
            }

            if (sourceKey.Length == 0 || string.Equals(name, sourceKey, StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }

            const string OriginPrefix = "origin:";
            if (sourceKey.StartsWith(OriginPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string stripped = sourceKey.Substring(OriginPrefix.Length);
                if (string.Equals(name, stripped, StringComparison.OrdinalIgnoreCase))
                {
                    return name;
                }
            }

            if (name.IndexOf(sourceKey, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return name;
            }

            return string.Concat(name, "（", sourceKey, "）");
        }

        private static bool TryGetWorkshopId(string sourceKey, out string workshopId)
        {
            const string WorkshopPrefix = "workshop:";
            workshopId = string.Empty;
            if (string.IsNullOrEmpty(sourceKey)
                || !sourceKey.StartsWith(WorkshopPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string digits = sourceKey.Substring(WorkshopPrefix.Length);
            if (digits.Length == 0)
            {
                return false;
            }

            for (int i = 0; i < digits.Length; i++)
            {
                if (digits[i] < '0' || digits[i] > '9')
                {
                    return false;
                }
            }

            workshopId = digits;
            return true;
        }

        private static bool TryBuildAttributionText(ItemIdentity identity, string existingText, out string attributionText)
        {
            attributionText = string.Empty;
            if (string.IsNullOrEmpty(existingText) || existingText.Trim().Length == 0)
            {
                return false;
            }

            if (identity == null || !identity.Stamped)
            {
                return false;
            }

            string sourceLabel = BuildSourceLabel(identity);
            if (sourceLabel.Length == 0)
            {
                return false;
            }

            attributionText = string.Concat(MarkerPrefix, sourceLabel);
            return true;
        }

        private static string NormalizeSingleLine(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        }
    }
}
