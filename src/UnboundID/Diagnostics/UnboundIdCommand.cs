using System;
using System.Collections.Generic;
using System.Text;
using SDG.Unturned;
using Steamworks;
using UnboundID.Attribution;
using UnboundID.Carriers;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Resolution;

namespace UnboundID.Diagnostics
{
    /// <summary>
    /// Console command registered through Commander.register. Read only: every subcommand either
    /// formats index state or rebuilds the index from already loaded assets.
    /// </summary>
    internal sealed class UnboundIdCommand : Command
    {
        private const int MaxConsoleLines = 60;

        private static readonly char[] Separators = new char[] { ' ', '\t' };

        private int printedLines;

        public UnboundIdCommand()
        {
            _command = "unboundid";
            _info = "Inspect the UnboundID asset identity index";
            _help = "unboundid status | sources [text] | conflicts [type] [id] | attribution [type] [id] | items | lookup <guid|type:id|id> | resolve <type>:<id> [from <sourceKey>] | selftest | rebuild | help";
        }

        protected override void execute(CSteamID executorID, string parameter)
        {
            printedLines = 0;
            try
            {
                Execute(parameter);
            }
            catch (Exception exception)
            {
                Print("unboundid failed: " + exception.Message);
                UnboundIDPlugin.SafeLogWarning("unboundid command failed: " + exception);
            }
        }

        private void Execute(string parameter)
        {
            string argument = (parameter ?? string.Empty).Trim();
            if (argument.Length == 0)
            {
                PrintHelp();
                return;
            }

            int space = argument.IndexOfAny(Separators);
            string verb = (space < 0 ? argument : argument.Substring(0, space)).ToLowerInvariant();
            string rest = space < 0 ? string.Empty : argument.Substring(space + 1).Trim();

            switch (verb)
            {
                case "status":
                    PrintStatus();
                    break;
                case "sources":
                    PrintSources(rest);
                    break;
                case "conflicts":
                    PrintConflicts(rest);
                    break;
                case "attribution":
                    PrintAttribution(rest);
                    break;
                case "items":
                    PrintItems(rest);
                    break;
                case "lookup":
                    PrintLookup(rest);
                    break;
                case "resolve":
                    PrintResolve(rest);
                    break;
                case "selftest":
                    RunSelfTest();
                    break;
                case "rebuild":
                    RebuildNow();
                    break;
                case "help":
                case "?":
                    PrintHelp();
                    break;
                default:
                    Print("Unknown unboundid subcommand: " + verb);
                    PrintHelp();
                    break;
            }
        }

        private bool EnsureIndex()
        {
            string note;
            IndexService.EnsureBuilt(out note);
            if (!string.IsNullOrEmpty(note))
            {
                Print("Note: " + note);
            }

            if (IndexService.Index == null)
            {
                Print("The identity index has not been built yet.");
                if (!string.IsNullOrEmpty(IndexService.LastError))
                {
                    Print("Last error: " + IndexService.LastError);
                }

                return false;
            }

            return true;
        }

        private void PrintStatus()
        {
            EnsureIndex();
            Print("UnboundID " + UnboundIDPlugin.PluginVersion + " - identity index status");
            Print("Known degradation: KNOWN_DEGRADATION_UI_PLANNER (UI/planner generic context coverage disabled (B2))");
            Print("Asset.origin reflection: " + (UnturnedReflection.IsOriginFieldAvailable ? "available" : "UNAVAILABLE"));
            Print("Assets.assetOrigins reflection: " + (UnturnedReflection.IsOriginsFieldAvailable ? "available" : "UNAVAILABLE"));
            Print("Index dirty: " + IndexService.IsDirty + (string.IsNullOrEmpty(IndexService.DirtyReason) ? string.Empty : " (" + IndexService.DirtyReason + ")"));
            if (!string.IsNullOrEmpty(IndexService.LastError))
            {
                Print("Last error: " + IndexService.LastError);
            }

            IdentityIndex index = IndexService.Index;
            if (index != null)
            {
                Print("Assets indexed: " + index.AssetCount + " in " + index.KeyCount + " (type,id) keys across " + index.SourceCount + " sources");
                Print("Build #" + IndexService.BuildCount + " took " + IndexService.LastBuildMs + " ms (" + IndexService.LastBuildUtc.ToString("yyyy-MM-dd HH:mm:ss") + " UTC)");
            }

            ConflictReport conflicts = IndexService.Conflicts;
            if (conflicts != null)
            {
                Print("Cross-source conflicts: " + conflicts.CrossSource.Count);
                Print("Intra-source duplicates: " + conflicts.IntraSource.Count);
                Print("Duplicate GUIDs: " + conflicts.DuplicateGuids.Count);
                Print("Uncategorized records (assetCategory NONE, no id space): " + conflicts.UncategorizedRecordCount);
            }

            AttributionReport attribution = IndexService.Attribution;
            if (attribution != null)
            {
                Print("Live attribution: identified " + attribution.LiveIdentified + " / unknown " + attribution.Unknown + " / groups " + attribution.GroupsExamined);
            }

            ItemCarrierStats itemStats = ItemConstructionMonitor.Snapshot(true);
            Print("Item construction: " + itemStats.Births + " births, byte channel " + itemStats.ByteChannel + "/" + (itemStats.AssetChannel + itemStats.ByteChannel) + " (" + itemStats.PercentByteChannel() + "%)");
            Print("Item identity: stamped " + itemStats.ItemStamped + " / total " + (itemStats.ItemStamped + itemStats.ItemUnstamped) + " / conflict-id " + itemStats.ItemConflicted + " / byte-path re-resolved " + itemStats.ByteChannelConflicted);

            Resolution.AssetsQueryStatsSnapshot queryStats = Resolution.AssetsQueryInterceptor.SnapshotStats();
            Print("Native query takeover: E1=" + queryStats.TotalByTypeIdOverridden + "/" + queryStats.TotalByTypeIdLookups
                + " (fallback " + queryStats.TotalByTypeIdFallbackAmbiguous + "), E2=" + queryStats.TotalByGuidOverridden + "/" + queryStats.TotalByGuidLookups
                + ", ctor=" + queryStats.TotalCtorBindingsCaptured + ", bypassed=" + queryStats.TotalBypassed
                + ", deferred=" + queryStats.TotalDeferredBeforeIndex);

            CollectionResult collected = IndexService.Collected;
            if (collected != null)
            {
                int workshopAssets = 0;
                for (int index2 = 0; index2 < collected.Records.Count; index2++)
                {
                    SourceKeyMethod method = collected.Records[index2].SourceMethod;
                    if (method == SourceKeyMethod.WorkshopFileId || method == SourceKeyMethod.OriginNameWorkshopId)
                    {
                        workshopAssets++;
                    }
                }

                Print("Asset origins: " + collected.OriginCount + " (empty " + collected.EmptyOriginCount + ", warnings " + collected.Warnings.Count + ")");
                Print("Workshop-origin assets: " + workshopAssets);
            }

            Print("Workshop dependencies: " + Resolution.WorkshopDependencyProvider.Instance.DescribeForStatus()
                + " generationDependencyResolved=" + queryStats.TotalGenerationDependencyResolved);
            Print("Log file: " + DescribeLogPath());
        }

        private static string DescribeLogPath()
        {
            if (!string.IsNullOrEmpty(IndexService.LastLogPath))
            {
                return IndexService.LastLogPath;
            }

            if (!string.IsNullOrEmpty(IndexService.LastLogError))
            {
                return "not written: " + IndexService.LastLogError;
            }

            return "not written yet";
        }

        private void PrintSources(string filter)
        {
            if (!EnsureIndex())
            {
                return;
            }

            CollectionResult collected = IndexService.Collected;
            if (collected == null)
            {
                Print("No collection result available.");
                return;
            }

            SortedDictionary<string, List<IdentityRecord>> bySource = new SortedDictionary<string, List<IdentityRecord>>(StringComparer.Ordinal);
            for (int index = 0; index < collected.Records.Count; index++)
            {
                IdentityRecord record = collected.Records[index];
                if (filter.Length > 0 && (record.SourceKey == null || record.SourceKey.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0))
                {
                    continue;
                }

                string key = record.SourceKey ?? "(null)";
                List<IdentityRecord> list;
                if (!bySource.TryGetValue(key, out list))
                {
                    list = new List<IdentityRecord>();
                    bySource[key] = list;
                }

                list.Add(record);
            }

            Print("Sources: " + bySource.Count + (filter.Length > 0 ? " matching \"" + filter + "\"" : string.Empty));
            foreach (KeyValuePair<string, List<IdentityRecord>> pair in bySource)
            {
                SourceKeyMethod method = pair.Value[0].SourceMethod;
                Print(pair.Key + " - " + pair.Value.Count + " assets, origin \"" + pair.Value[0].OriginName + "\", key via " + ReportFormatter.DescribeMethod(method));
            }
        }

        private void PrintConflicts(string rest)
        {
            if (!EnsureIndex())
            {
                return;
            }

            ConflictReport conflicts = IndexService.Conflicts;
            if (conflicts == null)
            {
                Print("No conflict report available.");
                return;
            }

            string[] tokens = rest.Length == 0 ? new string[0] : rest.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            EAssetType? typeFilter = null;
            ushort idFilter = 0;
            bool hasIdFilter = false;

            if (tokens.Length >= 1)
            {
                EAssetType parsedType;
                if (!Enum.TryParse(tokens[0], true, out parsedType))
                {
                    Print("Unknown asset type \"" + tokens[0] + "\".");
                    return;
                }

                typeFilter = parsedType;
            }

            if (tokens.Length >= 2)
            {
                if (!ushort.TryParse(tokens[1], out idFilter))
                {
                    Print("Item id must be a number between 0 and 65535.");
                    return;
                }

                hasIdFilter = true;
            }

            Print("Cross-source conflicts: " + conflicts.CrossSource.Count + "; intra-source duplicates: " + conflicts.IntraSource.Count + "; duplicate GUIDs: " + conflicts.DuplicateGuids.Count);
            int shown = 0;
            for (int index = 0; index < conflicts.CrossSource.Count; index++)
            {
                ConflictGroup group = conflicts.CrossSource[index];
                if (typeFilter.HasValue && group.Key.Type != typeFilter.Value)
                {
                    continue;
                }

                if (hasIdFilter && group.Key.Id != idFilter)
                {
                    continue;
                }

                PrintGroup(group);
                shown++;
            }

            if (shown == 0)
            {
                Print("No cross-source conflicts matched the filter.");
            }
        }

        private void PrintGroup(ConflictGroup group)
        {
            Print(group.Key.Type + ":" + group.Key.Id + " - " + group.Members.Count + " identities across " + group.DistinctSourceCount + " sources");
            for (int index = 0; index < group.Members.Count; index++)
            {
                Print("  " + ReportFormatter.DescribeRecord(group.Members[index]));
            }

            GroupAttribution attribution = FindAttribution(group.Key);
            if (attribution == null)
            {
                Print("  live: not attributed in this build");
                return;
            }

            Print("  live: " + (attribution.LiveWinner != null ? ReportFormatter.DescribeRecord(attribution.LiveWinner) : "NOT FOUND"));
            Print("  shadowed: " + attribution.Shadowed.Count);
        }

        /// <summary>
        /// Finds the attribution of one conflict key. Attribution is computed once per index rebuild,
        /// so the command only reads it; a missing entry means this build never saw the group.
        /// </summary>
        private static GroupAttribution FindAttribution(AssetIdKey key)
        {
            AttributionReport attribution = IndexService.Attribution;
            if (attribution == null)
            {
                return null;
            }

            for (int index = 0; index < attribution.Groups.Count; index++)
            {
                GroupAttribution group = attribution.Groups[index];
                if (group != null && group.Key.Type == key.Type && group.Key.Id == key.Id)
                {
                    return group;
                }
            }

            return null;
        }

        private void PrintAttribution(string rest)
        {
            if (!EnsureIndex())
            {
                return;
            }

            AttributionReport attribution = IndexService.Attribution;
            if (attribution == null)
            {
                Print("No attribution report available.");
                return;
            }

            string[] tokens = rest.Length == 0 ? new string[0] : rest.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            EAssetType? typeFilter = null;
            ushort idFilter = 0;
            bool hasIdFilter = false;

            if (tokens.Length >= 1)
            {
                EAssetType parsedType;
                if (!Enum.TryParse(tokens[0], true, out parsedType))
                {
                    Print("Unknown asset type \"" + tokens[0] + "\".");
                    return;
                }

                typeFilter = parsedType;
            }

            if (tokens.Length >= 2)
            {
                if (!ushort.TryParse(tokens[1], out idFilter))
                {
                    Print("Item id must be a number between 0 and 65535.");
                    return;
                }

                hasIdFilter = true;
            }

            Print("Live attribution: groups " + attribution.GroupsExamined + ", identified " + attribution.LiveIdentified + ", unknown " + attribution.Unknown + ", probe missing " + attribution.ProbeMissing);
            int shown = 0;
            for (int index = 0; index < attribution.Groups.Count; index++)
            {
                GroupAttribution group = attribution.Groups[index];
                if (group == null)
                {
                    continue;
                }

                if (typeFilter.HasValue && group.Key.Type != typeFilter.Value)
                {
                    continue;
                }

                if (hasIdFilter && group.Key.Id != idFilter)
                {
                    continue;
                }

                PrintAttributionGroup(group);
                shown++;
            }

            if (shown == 0)
            {
                Print("No attribution groups matched the filter.");
            }
        }

        private void PrintAttributionGroup(GroupAttribution group)
        {
            Print(group.Key.Type + ":" + group.Key.Id + " - live: " + (group.Identified ? ReportFormatter.DescribeRecord(group.LiveWinner) : "NOT FOUND") + " / shadowed: " + group.Shadowed.Count);
            if (!string.IsNullOrEmpty(group.Reason))
            {
                Print("  reason: " + group.Reason);
            }

            for (int index = 0; index < group.Candidates.Count; index++)
            {
                Print("    " + ReportFormatter.DescribeRecord(group.Candidates[index]));
            }
        }

        private void PrintItems(string rest)
        {
            if (rest.Length != 0)
            {
                Print("unboundid items takes no arguments; the counters below are global for this session.");
            }

            // flushPending: a directly invoked terminal constructor cannot announce its own
            // completion (postfixes run innermost first, and only a forwarding constructor is the
            // last hop of a chain), so the newest construction is still pending inside the monitor.
            // Flushing here makes the numbers include it instead of showing a stale birth count.
            ItemCarrierStats stats = ItemConstructionMonitor.Snapshot(true);

            int identified = stats.AssetChannel + stats.ByteChannel;
            Print("Item constructions: " + stats.Births + " (forwarded hops: " + stats.ForwardedHops + ", deferred flushes: " + stats.DeferredFlushes + ")");
            Print("Asset channel: " + stats.AssetChannel + " / byte channel: " + stats.ByteChannel + " (" + stats.PercentByteChannel() + "% of " + identified + ")");
            Print("Byte-channel births on a cross-source conflict id: " + stats.ByteChannelConflicted);
            for (int form = 0; form < ItemForm.Count; form++)
            {
                Print("  " + ItemForm.Name(form) + ": " + stats.FormCount(form));
            }

            Print("Identity side table: stamped " + stats.ItemStamped + " / unstamped " + stats.ItemUnstamped + " / conflict-id " + stats.ItemConflicted + " / live entries " + stats.LiveEntries);
            Print("Identity source: " + ItemIdentityTable.DescribeSource());
            if (!string.IsNullOrEmpty(stats.LastError))
            {
                Print("Last observer error: " + stats.LastError);
            }
        }

        private void PrintLookup(string rest)
        {
            if (!EnsureIndex())
            {
                return;
            }

            if (rest.Length == 0)
            {
                Print("Usage: unboundid lookup <guid | type:id | id>");
                return;
            }

            IdentityIndex index = IndexService.Index;
            if (index == null)
            {
                return;
            }

            Guid guid;
            if (Guid.TryParse(rest, out guid))
            {
                List<IdentityRecord> byGuid = index.FindByGuid(guid, 20);
                Print("GUID " + guid + " -> " + byGuid.Count + " identity(ies)");
                for (int i = 0; i < byGuid.Count; i++)
                {
                    Print("  " + ReportFormatter.DescribeRecord(byGuid[i]));
                }

                return;
            }

            EAssetType? typeOnly = null;
            ushort idOnly = 0;
            int colon = rest.IndexOf(':');
            if (colon > 0)
            {
                EAssetType parsedType;
                if (!Enum.TryParse(rest.Substring(0, colon), true, out parsedType))
                {
                    Print("Unknown asset type \"" + rest.Substring(0, colon) + "\".");
                    return;
                }

                typeOnly = parsedType;
                if (!ushort.TryParse(rest.Substring(colon + 1).Trim(), out idOnly))
                {
                    Print("Item id must be a number between 0 and 65535.");
                    return;
                }
            }
            else
            {
                if (!ushort.TryParse(rest, out idOnly))
                {
                    Print("Usage: unboundid lookup <guid | type:id | id>");
                    return;
                }
            }

            int matches = 0;
            for (int index2 = 0; index2 < index.SortedKeys.Count; index2++)
            {
                AssetIdKey key = index.SortedKeys[index2];
                if (key.Id != idOnly)
                {
                    continue;
                }

                if (typeOnly.HasValue && key.Type != typeOnly.Value)
                {
                    continue;
                }

                List<IdentityRecord> members;
                if (!index.TryGet(key, out members))
                {
                    continue;
                }

                matches++;
                Print(key.Type + ":" + key.Id + " -> " + members.Count + " identities");
                for (int memberIndex = 0; memberIndex < members.Count; memberIndex++)
                {
                    Print("  " + ReportFormatter.DescribeRecord(members[memberIndex]));
                }
            }

            if (matches == 0)
            {
                Print("No identity with id " + idOnly + (typeOnly.HasValue ? " of type " + typeOnly.Value : string.Empty) + ".");
            }
        }

        private void PrintResolve(string rest)
        {
            if (!EnsureIndex())
            {
                return;
            }

            if (rest.Length == 0)
            {
                Print("Usage: unboundid resolve <type>:<id> [from <sourceKey>]");
                return;
            }

            string target = rest;
            string callerSourceKey = null;
            int fromIndex = rest.IndexOf(" from ", StringComparison.OrdinalIgnoreCase);
            if (fromIndex >= 0)
            {
                target = rest.Substring(0, fromIndex).Trim();
                callerSourceKey = rest.Substring(fromIndex + " from ".Length).Trim();
                if (callerSourceKey.Length == 0)
                {
                    Print("Note: \"from\" needs a source key after it (for example workshop:123); continuing without a caller source.");
                    callerSourceKey = null;
                }
            }

            int colon = target.IndexOf(':');
            if (colon <= 0 || colon == target.Length - 1)
            {
                Print("Usage: unboundid resolve <type>:<id> [from <sourceKey>]");
                return;
            }

            string typeText = target.Substring(0, colon).Trim();
            EAssetType parsedType;
            if (!Enum.TryParse(typeText, true, out parsedType))
            {
                Print("Unknown asset type \"" + typeText + "\".");
                return;
            }

            ushort parsedId;
            if (!ushort.TryParse(target.Substring(colon + 1).Trim(), out parsedId))
            {
                Print("Item id must be a number between 0 and 65535.");
                return;
            }

            IdentityIndex index = IndexService.Index;
            if (index == null)
            {
                return;
            }

            ResolveContext context = new ResolveContext();
            context.CallerSourceKey = callerSourceKey;
            context.CallerIsMap = false;
            context.Dependencies = NullDependencyProvider.Instance;

            ResolutionResult result = ContextResolver.Resolve(index, parsedType, parsedId, context);

            Print("Resolve " + parsedType + ":" + parsedId
                + (string.IsNullOrEmpty(callerSourceKey) ? " (no caller source)" : " from " + callerSourceKey));
            Print("  Dependencies: stub provider (no Steam children query in this phase)");
            Print("  Kind: " + result.Kind + (result.IsConfirmed ? " (confirmed)" : " (not confirmed)"));
            Print("  Reason: " + result.Reason);
            if (result.Resolved != null)
            {
                Print("  Resolved: " + ReportFormatter.DescribeRecord(result.Resolved));
            }

            Print("  Candidates: " + result.Candidates.Count);
            for (int index2 = 0; index2 < result.Candidates.Count; index2++)
            {
                Print("    " + ReportFormatter.DescribeRecord(result.Candidates[index2]));
            }
        }

        private void RunSelfTest()
        {
            SelfTestReport report = SelfTest.Run();
            Print("UnboundID self test: " + (report.Passed ? "PASS" : "FAIL") + " (" + (report.Checks - report.Failures) + "/" + report.Checks + " checks)");
            for (int index = 0; index < report.Lines.Count; index++)
            {
                Print(report.Lines[index]);
            }

            string error;
            report.LogPath = DiagnosticLog.Write("selftest", report.Text + "\n", out error);
            report.LogError = error;
            Print(string.IsNullOrEmpty(report.LogPath) ? "Self test log not written: " + report.LogError : "Self test log: " + report.LogPath);
        }

        private void RebuildNow()
        {
            bool built = IndexService.Rebuild();
            if (built)
            {
                Print("Index rebuilt: build #" + IndexService.BuildCount + " took " + IndexService.LastBuildMs + " ms.");
                Print("Log file: " + DescribeLogPath());
                return;
            }

            Print("Index rebuild failed: " + (IndexService.LastError ?? "unknown reason"));
        }

        private void PrintHelp()
        {
            Print("UnboundID " + UnboundIDPlugin.PluginVersion + " - read only identity index for assets whose vanilla id collides");
            Print("unboundid status - index size, conflict counts, reflection health, log path");
            Print("unboundid sources [text] - list sources (sourceKey -> asset count)");
            Print("unboundid conflicts [type] [id] - cross-source conflicts, optionally filtered");
            Print("unboundid attribution [type] [id] - which candidate the running game actually serves, and why");
            Print("unboundid items - item birth counts by constructor shape, asset/byte channel split, side table size");
            Print("unboundid lookup <guid | type:id | id> - resolve a GUID or a vanilla id to identities");
            Print("unboundid resolve <type>:<id> [from <sourceKey>] - resolve one vanilla id for the referencing source");
            Print("unboundid selftest - run the pure logic self test");
            Print("unboundid rebuild - rebuild the index from currently loaded assets");
        }

        private void Print(string text)
        {
            if (printedLines > MaxConsoleLines)
            {
                return;
            }

            if (printedLines == MaxConsoleLines)
            {
                printedLines++;
                SafeWrite("(output truncated at " + MaxConsoleLines + " lines; see the UnboundID log file)");
                return;
            }

            printedLines++;
            SafeWrite(text);
        }

        private static void SafeWrite(string text)
        {
            try
            {
                CommandWindow.Log(text);
            }
            catch (Exception)
            {
            }
        }
    }
}
