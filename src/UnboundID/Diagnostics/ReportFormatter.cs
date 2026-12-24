using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using SDG.Unturned;
using UnboundID.Attribution;
using UnboundID.Carriers;
using UnboundID.Identity;
using UnboundID.Index;

namespace UnboundID.Diagnostics
{
    /// <summary>
    /// Renders the human readable diagnostics report.
    /// Pure string formatting: no Unity objects are touched, so the same code path feeds the
    /// log file and the console command output.
    /// </summary>
    internal static class ReportFormatter
    {
        public static string FormatFull(CollectionResult collected, IdentityIndex index, ConflictReport report, AttributionReport attribution, long buildMs, int buildCount, string lastError)
        {
            StringBuilder text = new StringBuilder(65536);
            text.Append("UnboundID ").Append(UnboundIDPlugin.PluginVersion).Append(" - P1 identity index report\n");
            text.Append("Generated (UTC): ").Append(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n');
            text.Append("Host: ").Append(DescribeHost()).Append('\n');
            text.Append("Build #").Append(buildCount.ToString(CultureInfo.InvariantCulture))
                .Append(" took ").Append(buildMs.ToString(CultureInfo.InvariantCulture)).Append(" ms\n\n");

            AppendSummary(text, collected, index, report);
            text.Append('\n');
            AppendSources(text, collected);
            text.Append('\n');
            AppendIdConflicts(text, "Cross-source conflicts (same type+id in different sources)", report.CrossSource);
            text.Append('\n');
            AppendIdConflicts(text, "Intra-source duplicates (same type+id twice inside one source)", report.IntraSource);
            text.Append('\n');
            AppendGuidConflicts(text, report.DuplicateGuids);
            text.Append('\n');
            AppendAttribution(text, attribution);
            text.Append('\n');
            AppendItemIdentity(text);
            text.Append('\n');
            AppendHealth(text, collected, lastError);
            return text.ToString();
        }

        internal static Type DedicatorTypeOverride = null;

        public static string DescribeHost()
        {
            try
            {
                Type dedicatorType = DedicatorTypeOverride ?? typeof(Dedicator);
                bool isDedicatedServer;
                if (TryReadIsDedicatedServer(dedicatorType, out isDedicatedServer))
                {
                    return isDedicatedServer ? "dedicated server" : "client";
                }

                return "unknown";
            }
            catch (Exception)
            {
                return "unknown";
            }
        }

        internal static bool TryReadIsDedicatedServer(Type dedicatorType, out bool value)
        {
            value = false;
            if (dedicatorType == null)
            {
                return false;
            }

            const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            // U3DS dedicated builds compile Dedicator.IsDedicatedServer as a literal/static bool field
            // without a property getter; resolve by reflection so Mono JIT never pre-binds missing tokens.
            FieldInfo field = dedicatorType.GetField("IsDedicatedServer", StaticAny);
            if (field != null && field.FieldType == typeof(bool))
            {
                object rawField = field.IsLiteral ? field.GetRawConstantValue() : field.GetValue(null);
                if (rawField is bool)
                {
                    value = (bool)rawField;
                    return true;
                }
            }

            // Client builds expose Dedicator.IsDedicatedServer as a static bool property getter.
            PropertyInfo prop = dedicatorType.GetProperty("IsDedicatedServer", StaticAny);
            if (prop != null && prop.PropertyType == typeof(bool))
            {
                MethodInfo getter = prop.GetGetMethod(true);
                if (getter != null && getter.IsStatic)
                {
                    object rawProp = getter.Invoke(null, null);
                    if (rawProp is bool)
                    {
                        value = (bool)rawProp;
                        return true;
                    }
                }
            }

            return false;
        }

        public static string DescribeMethod(SourceKeyMethod method)
        {
            switch (method)
            {
                case SourceKeyMethod.WorkshopFileId:
                    return "reflected workshopFileId";
                case SourceKeyMethod.OriginNameWorkshopId:
                    return "workshop id parsed from origin name";
                case SourceKeyMethod.OriginNameLiteral:
                    return "origin name literal";
                default:
                    return "unknown";
            }
        }

        public static string DescribeRecord(IdentityRecord record)
        {
            if (record == null)
            {
                return "(null record)";
            }

            string guid = record.Guid == Guid.Empty ? "(no guid)" : record.Guid.ToString();
            return record.IdentityText + " | guid " + guid + " | " + record.Name + " [" + record.AssetClassName + "]";
        }

        private static void AppendSummary(StringBuilder text, CollectionResult collected, IdentityIndex index, ConflictReport report)
        {
            text.Append("== Summary ==\n");
            text.Append("Assets indexed: ").Append(index.AssetCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("Distinct (type,id) keys: ").Append(index.KeyCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("Distinct sources: ").Append(index.SourceCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("Asset origins: ").Append(collected.OriginCount.ToString(CultureInfo.InvariantCulture))
                .Append(" (empty ").Append(collected.EmptyOriginCount.ToString(CultureInfo.InvariantCulture)).Append(")\n");
            text.Append("Cross-source conflicts: ").Append(report.CrossSource.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("Intra-source duplicates: ").Append(report.IntraSource.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("Duplicate GUIDs: ").Append(report.DuplicateGuids.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("Uncategorized records (assetCategory NONE, no id space, excluded from conflict counts): ")
                .Append(report.UncategorizedRecordCount.ToString(CultureInfo.InvariantCulture)).Append('\n');

            int fromOriginField = 0;
            int fromNameParse = 0;
            int fromNameLiteral = 0;
            int runtimeCreated = 0;
            for (int index2 = 0; index2 < collected.Records.Count; index2++)
            {
                IdentityRecord record = collected.Records[index2];
                switch (record.SourceMethod)
                {
                    case SourceKeyMethod.WorkshopFileId:
                        fromOriginField++;
                        break;
                    case SourceKeyMethod.OriginNameWorkshopId:
                        fromNameParse++;
                        break;
                    case SourceKeyMethod.OriginNameLiteral:
                        fromNameLiteral++;
                        break;
                }

                if (record.IsRuntimeCreated)
                {
                    runtimeCreated++;
                }
            }

            text.Append("Source key methods: reflected workshopFileId=").Append(fromOriginField.ToString(CultureInfo.InvariantCulture))
                .Append(", origin-name workshop id=").Append(fromNameParse.ToString(CultureInfo.InvariantCulture))
                .Append(", origin name literal=").Append(fromNameLiteral.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("Runtime-created assets (relativePath == runtime): ").Append(runtimeCreated.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        private static void AppendSources(StringBuilder text, CollectionResult collected)
        {
            SortedDictionary<string, List<IdentityRecord>> bySource = new SortedDictionary<string, List<IdentityRecord>>(StringComparer.Ordinal);
            for (int index = 0; index < collected.Records.Count; index++)
            {
                IdentityRecord record = collected.Records[index];
                string key = record.SourceKey ?? "(null)";
                List<IdentityRecord> list;
                if (!bySource.TryGetValue(key, out list))
                {
                    list = new List<IdentityRecord>();
                    bySource[key] = list;
                }

                list.Add(record);
            }

            text.Append("== Sources: ").Append(bySource.Count.ToString(CultureInfo.InvariantCulture)).Append(" ==\n");
            foreach (KeyValuePair<string, List<IdentityRecord>> pair in bySource)
            {
                text.Append(pair.Key).Append(" (").Append(pair.Value.Count.ToString(CultureInfo.InvariantCulture)).Append(" assets)\n");
                text.Append("  origin name: ").Append(pair.Value[0].OriginName ?? "(unknown)").Append('\n');
                text.Append("  source key method: ").Append(DescribeMethod(pair.Value[0].SourceMethod)).Append('\n');
                text.Append("  root hint: ").Append(DescribeRootHint(collected, pair.Value[0].SourceKey)).Append('\n');
                for (int recordIndex = 0; recordIndex < pair.Value.Count; recordIndex++)
                {
                    text.Append("    ").Append(pair.Value[recordIndex].RelativePath).Append('\n');
                }
            }
        }

        private static string DescribeRootHint(CollectionResult collected, string sourceKey)
        {
            if (collected.OriginRoots.Count == 0 || sourceKey == null)
            {
                return "(none captured)";
            }

            foreach (KeyValuePair<AssetOrigin, string> pair in collected.OriginRoots)
            {
                AssetOrigin origin = pair.Key;
                if (origin == null)
                {
                    continue;
                }

                SourceKeyResult resolved = SourceKeyResolver.ResolveForOrigin(origin);
                if (string.Equals(resolved.SourceKey, sourceKey, StringComparison.Ordinal))
                {
                    return pair.Value;
                }
            }

            return "(none captured)";
        }

        private static void AppendIdConflicts(StringBuilder text, string title, List<ConflictGroup> groups)
        {
            text.Append("== ").Append(title).Append(": ").Append(groups.Count.ToString(CultureInfo.InvariantCulture)).Append(" ==\n");
            if (groups.Count == 0)
            {
                text.Append("(none)\n");
                return;
            }

            for (int index = 0; index < groups.Count; index++)
            {
                ConflictGroup group = groups[index];
                text.Append(group.Key.Type).Append(':').Append(group.Key.Id.ToString(CultureInfo.InvariantCulture))
                    .Append(" - ").Append(group.Members.Count.ToString(CultureInfo.InvariantCulture)).Append(" identities, ")
                    .Append(group.DistinctSourceCount.ToString(CultureInfo.InvariantCulture)).Append(" sources, ")
                    .Append(group.DistinctPathCount.ToString(CultureInfo.InvariantCulture)).Append(" paths");
                if (group.SameIdentityRepeated)
                {
                    text.Append(" (repeated identity)");
                }

                text.Append('\n');
                for (int memberIndex = 0; memberIndex < group.Members.Count; memberIndex++)
                {
                    text.Append("    ").Append(DescribeRecord(group.Members[memberIndex])).Append('\n');
                }
            }
        }

        private static void AppendGuidConflicts(StringBuilder text, List<GuidConflictGroup> groups)
        {
            text.Append("== Duplicate GUIDs: ").Append(groups.Count.ToString(CultureInfo.InvariantCulture)).Append(" ==\n");
            if (groups.Count == 0)
            {
                text.Append("(none)\n");
                return;
            }

            for (int index = 0; index < groups.Count; index++)
            {
                GuidConflictGroup group = groups[index];
                text.Append(group.Guid.ToString()).Append(" - ").Append(group.Members.Count.ToString(CultureInfo.InvariantCulture)).Append(" assets\n");
                for (int memberIndex = 0; memberIndex < group.Members.Count; memberIndex++)
                {
                    text.Append("    ").Append(DescribeRecord(group.Members[memberIndex])).Append('\n');
                }
            }
        }

        private static void AppendAttribution(StringBuilder text, AttributionReport attribution)
        {
            text.Append("== Live winners (which candidate the running game actually serves) ==\n");
            if (attribution == null)
            {
                text.Append("(no attribution was computed for this build)\n");
                return;
            }

            if (attribution.Groups.Count == 0)
            {
                text.Append("(none; no cross-source conflicts to attribute)\n");
                return;
            }

            text.Append("Groups: ").Append(attribution.GroupsExamined.ToString(CultureInfo.InvariantCulture))
                .Append(", identified: ").Append(attribution.LiveIdentified.ToString(CultureInfo.InvariantCulture))
                .Append(", unknown: ").Append(attribution.Unknown.ToString(CultureInfo.InvariantCulture))
                .Append(", probe missing: ").Append(attribution.ProbeMissing.ToString(CultureInfo.InvariantCulture)).Append('\n');

            for (int index = 0; index < attribution.Groups.Count; index++)
            {
                GroupAttribution group = attribution.Groups[index];
                text.Append(group.Key.Type).Append(':').Append(group.Key.Id.ToString(CultureInfo.InvariantCulture)).Append(" -> ");
                if (group.LiveWinner != null)
                {
                    text.Append("live ").Append(DescribeRecord(group.LiveWinner))
                        .Append("; shadowed ").Append(group.Shadowed.Count.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    text.Append("UNKNOWN");
                }

                text.Append('\n');
                if (!string.IsNullOrEmpty(group.Reason))
                {
                    text.Append("    reason: ").Append(group.Reason).Append('\n');
                }
            }
        }

        private static void AppendItemIdentity(StringBuilder text)
        {
            ItemCarrierStats stats = ItemConstructionMonitor.Snapshot(false);

            text.Append("== Item identity (objects created through the Item constructors) ==").Append('\n');
            text.Append("Item constructions: ").Append(stats.Births.ToString(CultureInfo.InvariantCulture))
                .Append(" (asset channel ").Append(stats.AssetChannel.ToString(CultureInfo.InvariantCulture))
                .Append(", byte channel ").Append(stats.ByteChannel.ToString(CultureInfo.InvariantCulture))
                .Append(", byte share ").Append(stats.PercentByteChannel()).Append("%)").Append('\n');
            text.Append("Forwarded constructor hops: ").Append(stats.ForwardedHops.ToString(CultureInfo.InvariantCulture))
                .Append("; deferred commits: ").Append(stats.DeferredFlushes.ToString(CultureInfo.InvariantCulture)).Append('\n');
            for (int formIndex = 0; formIndex < ItemForm.Count; formIndex++)
            {
                text.Append("  ").Append(ItemForm.Name(formIndex)).Append(": ")
                    .Append(stats.FormCount(formIndex).ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
            text.Append("Item identity: stamped ").Append(stats.ItemStamped.ToString(CultureInfo.InvariantCulture))
                .Append(" / unstamped ").Append(stats.ItemUnstamped.ToString(CultureInfo.InvariantCulture))
                .Append(" / conflict-id ").Append(stats.ItemConflicted.ToString(CultureInfo.InvariantCulture))
                .Append(" / byte-path re-resolved ").Append(stats.ByteChannelConflicted.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("Live identity entries: ").Append(stats.LiveEntries.ToString(CultureInfo.InvariantCulture))
                .Append("; identity source: ").Append(stats.SourceLabel).Append('\n');
            if (!string.IsNullOrEmpty(stats.LastError))
            {
                text.Append("Observer error: ").Append(stats.LastError).Append('\n');
            }
        }

        private static void AppendHealth(StringBuilder text, CollectionResult collected, string lastError)
        {
            text.Append("== Reflection health ==\n");
            text.Append("Asset.origin (Bundles/Asset.cs:47): ").Append(UnturnedReflection.IsOriginFieldAvailable ? "available" : "UNAVAILABLE").Append('\n');
            if (!string.IsNullOrEmpty(UnturnedReflection.OriginFieldError))
            {
                text.Append("  error: ").Append(UnturnedReflection.OriginFieldError).Append('\n');
            }

            text.Append("Assets.assetOrigins (Bundles/Assets.cs:324): ").Append(UnturnedReflection.IsOriginsFieldAvailable ? "available" : "UNAVAILABLE").Append('\n');
            if (!string.IsNullOrEmpty(UnturnedReflection.OriginsFieldError))
            {
                text.Append("  error: ").Append(UnturnedReflection.OriginsFieldError).Append('\n');
            }

            text.Append("\n== Origin root hints captured ==\n");
            if (collected.OriginRoots.Count == 0)
            {
                text.Append("(none; relative paths fall back to the common directory prefix of each origin)\n");
            }
            else
            {
                foreach (KeyValuePair<AssetOrigin, string> pair in collected.OriginRoots)
                {
                    string name = pair.Key != null ? pair.Key.name : "(null origin)";
                    text.Append(name).Append(" -> ").Append(pair.Value).Append('\n');
                }
            }

            text.Append("\n== Warnings ==\n");
            if (collected.Warnings.Count == 0)
            {
                text.Append("(none)\n");
            }
            else
            {
                for (int index = 0; index < collected.Warnings.Count; index++)
                {
                    text.Append("- ").Append(collected.Warnings[index]).Append('\n');
                }
            }

            if (!string.IsNullOrEmpty(collected.Error))
            {
                text.Append("\n== Collection error ==\n").Append(collected.Error).Append('\n');
            }

            if (!string.IsNullOrEmpty(lastError))
            {
                text.Append("\n== Last index error ==\n").Append(lastError).Append('\n');
            }
        }
    }
}
