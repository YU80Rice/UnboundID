using System;
using System.Collections.Generic;
using System.Globalization;
using SDG.Unturned;
using Steamworks;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Resolution;
using UnboundID.Sources;
using UnityEngine;

namespace UnboundID.Commands
{
    internal sealed class Rc8ReadySnapshot
    {
        internal IdentityIndex Index;
        internal LiveAssetSnapshot Live;
        internal Rc8Readiness Readiness;
    }

    internal static class Rc8RuntimeSupport
    {
        internal const string ReadyFailureText = "物品索引尚未就绪，请稍后重试";
        internal const string CorruptedAlertText = "来源编号存储损坏，需管理员修复；@ 选择器已禁用";

        internal static Rc8ReadySnapshot AcquireReadySnapshot()
        {
            Rc8ReadySnapshot snapshot = new Rc8ReadySnapshot();
            bool built = false;
            string note = null;
            try
            {
                built = IndexService.EnsureBuilt(out note);
            }
            catch (Exception exception)
            {
                built = false;
                note = "EnsureBuilt threw: " + exception.Message;
            }

            IdentityIndex index = null;
            LiveAssetSnapshot live = null;
            bool snapOk = false;
            try
            {
                snapOk = RuntimeIndexRegistry.TryGetSnapshot(out index, out live) && index != null && live != null;
            }
            catch (Exception)
            {
                snapOk = false;
                index = null;
                live = null;
            }

            bool loading = ReadAssetsIsLoading();
            bool isDirty = true;
            try { isDirty = IndexService.IsDirty; } catch (Exception) { isDirty = true; }
            string lastError = null;
            try { lastError = IndexService.LastError; } catch (Exception) { lastError = "IndexService.LastError unavailable"; }
            int indexAssetCount = index != null ? index.AssetCount : 0;
            int liveCount = 0;
            try { liveCount = live != null ? live.Count : 0; } catch (Exception) { liveCount = 0; }

            snapshot.Index = index;
            snapshot.Live = live;
            snapshot.Readiness = Rc8IndexReadiness.Evaluate(built, note, loading, isDirty, snapOk && index != null && live != null, indexAssetCount, liveCount, lastError);
            return snapshot;
        }

        internal static bool TryGetRecords(IdentityIndex index, ushort id, out List<IdentityRecord> records)
        {
            records = null;
            if (index == null) return false;
            try
            {
                return index.TryGet(new AssetIdKey(EAssetType.ITEM, id), out records) && records != null;
            }
            catch (Exception)
            {
                records = null;
                return false;
            }
        }

        internal static Rc8CandidateSet BuildCandidateSet(
            List<IdentityRecord> records,
            LiveAssetSnapshot live,
            Rc8SourceNumberView numbers,
            Rc8AliasView aliases,
            bool targetPlayerAvailable,
            Rc8TargetMode targetMode,
            string targetSteamId64,
            bool hasQuantity,
            uint quantity,
            string currentMapSourceKey)
        {
            List<Rc8CandidateSource> sources = new List<Rc8CandidateSource>();
            Dictionary<string, int> sourceCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            if (records != null)
            {
                for (int index = 0; index < records.Count; index++)
                {
                    IdentityRecord record = records[index];
                    if (record == null) continue;
                    string sourceKey = record.SourceKey ?? string.Empty;
                    int count;
                    sourceCounts.TryGetValue(sourceKey, out count);
                    sourceCounts[sourceKey] = count + 1;
                }
            }
            Dictionary<string, int> ordinalBySource = new Dictionary<string, int>(StringComparer.Ordinal);
            if (records != null)
            {
                for (int index = 0; index < records.Count; index++)
                {
                    IdentityRecord record = records[index];
                    if (record == null) continue;
                    string sourceKey = record.SourceKey ?? string.Empty;
                    int ordinal;
                    ordinalBySource.TryGetValue(sourceKey, out ordinal);
                    ordinal++;
                    ordinalBySource[sourceKey] = ordinal;
                    Asset asset;
                    ItemAsset item = null;
                    bool hasLive = false;
                    try
                    {
                        if (live != null && live.TryGetAsset(record, out asset) && asset is ItemAsset)
                        {
                            item = (ItemAsset)asset;
                            hasLive = true;
                        }
                    }
                    catch (Exception)
                    {
                        item = null;
                        hasLive = false;
                    }
                    bool isVanilla = Rc8CandidatePolicy.IsVanillaSourceKey(sourceKey);
                    bool registryHealthy = numbers != null && numbers.Healthy && !numbers.Corrupted;
                    int storedNumber;
                    bool sourceNumberAvailable = registryHealthy && (isVanilla || (numbers != null && numbers.TryGetNumber(sourceKey, out storedNumber)));
                    Rc8CandidateSource source = new Rc8CandidateSource
                    {
                        Id = record.Id,
                        Guid = record.Guid,
                        Name = item != null && !string.IsNullOrEmpty(item.FriendlyName) ? item.FriendlyName : record.Name,
                        OriginName = record.OriginName,
                        OriginDisplayName = record.OriginDisplayName,
                        SourceKey = sourceKey,
                        CurrentMapSource = !string.IsNullOrEmpty(currentMapSourceKey) && string.Equals(sourceKey, currentMapSourceKey, StringComparison.Ordinal),
                        IsPro = item != null && item.isPro,
                        HasLiveAsset = hasLive,
                        SourceNumberAvailable = sourceNumberAvailable,
                        SourceRegistryHealthy = registryHealthy,
                        SameSourceIdentityCount = sourceCounts.ContainsKey(sourceKey) ? sourceCounts[sourceKey] : 1,
                        IdentityOrdinal = ordinal,
                        Loaded = true,
                        RelativePath = record.RelativePath,
                        ItemClassName = record.AssetClassName
                    };
                    sources.Add(source);
                }
            }
            return Rc8CandidatePolicy.Build(sources, currentMapSourceKey, numbers, aliases, targetPlayerAvailable, targetMode, targetSteamId64, hasQuantity, quantity);
        }

        internal static Rc8IdTableData BuildIdTableData(IdentityIndex index, Rc8SourceNumberView numbers, Rc8AliasView aliases, string currentMapSourceKey)
        {
            Rc8IdTableData table = new Rc8IdTableData();
            if (numbers != null)
            {
                table.StoreCorrupted = numbers.Corrupted;
                table.StoreHealthy = numbers.Healthy;
            }
            HashSet<string> loadedSources = new HashSet<string>(StringComparer.Ordinal);
            Dictionary<string, string> loadedHints = new Dictionary<string, string>(StringComparer.Ordinal);
            if (index != null)
            {
                try
                {
                    foreach (KeyValuePair<AssetIdKey, List<IdentityRecord>> entry in index.EntriesInOrder())
                    {
                        List<IdentityRecord> members = entry.Value;
                        if (members == null) continue;
                        for (int indexMember = 0; indexMember < members.Count; indexMember++)
                        {
                            IdentityRecord record = members[indexMember];
                            if (record == null || string.IsNullOrEmpty(record.SourceKey)) continue;
                            loadedSources.Add(record.SourceKey);
                            string liveHint = !string.IsNullOrEmpty(record.OriginDisplayName) ? record.OriginDisplayName : record.OriginName;
                            if (!string.IsNullOrEmpty(liveHint) && !loadedHints.ContainsKey(record.SourceKey)) loadedHints[record.SourceKey] = liveHint;
                        }
                    }
                }
                catch (Exception)
                {
                }
            }
            if (numbers != null)
            {
                foreach (KeyValuePair<string, int> pair in numbers.BySource)
                {
                    string sourceKey = pair.Key;
                    int number = pair.Value;
                    if (number <= 0 || string.IsNullOrEmpty(sourceKey)) continue;
                    Rc8IdTableRow row = new Rc8IdTableRow();
                    row.Number = number;
                    row.SourceKey = sourceKey;
                    string hint;
                    numbers.DisplayNames.TryGetValue(sourceKey, out hint);
                    row.SourceDisplayName = !string.IsNullOrEmpty(hint) ? hint : FallbackSourceName(sourceKey);
                    if (sourceKey.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
                    {
                        row.WorkshopId = sourceKey.Substring("workshop:".Length);
                    }
                    row.IsVanilla = Rc8CandidatePolicy.IsVanillaSourceKey(sourceKey);
                    row.IsCurrentMap = !string.IsNullOrEmpty(currentMapSourceKey) && string.Equals(sourceKey, currentMapSourceKey, StringComparison.Ordinal);
                    row.Loaded = loadedSources.Contains(sourceKey);
                    row.Aliases = aliases != null ? aliases.GetAliases(sourceKey) : new List<string>();
                    table.Rows.Add(row);
                }
            }
            // F.1: a loaded source that could not be persisted (store healthy but save failed) or is
            // absent from a readable backup is still shown as unnumbered; no @N code is invented.
            List<string> unnumbered = new List<string>();
            foreach (string sourceKey in loadedSources)
            {
                if (string.IsNullOrEmpty(sourceKey)) continue;
                if (numbers != null && numbers.BySource.ContainsKey(sourceKey)) continue;
                if (Rc8CandidatePolicy.IsVanillaSourceKey(sourceKey)) continue;
                if (!SourceNumberStore.IsEligibleSourceKey(sourceKey)) continue;
                unnumbered.Add(sourceKey);
            }
            unnumbered.Sort(StringComparer.Ordinal);
            for (int indexSource = 0; indexSource < unnumbered.Count; indexSource++)
            {
                string sourceKey = unnumbered[indexSource];
                Rc8IdTableRow row = new Rc8IdTableRow();
                row.Number = 0;
                row.SourceKey = sourceKey;
                string hint;
                loadedHints.TryGetValue(sourceKey, out hint);
                row.SourceDisplayName = !string.IsNullOrEmpty(hint) ? hint : FallbackSourceName(sourceKey);
                if (sourceKey.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase)) row.WorkshopId = sourceKey.Substring("workshop:".Length);
                row.IsVanilla = false;
                row.IsCurrentMap = !string.IsNullOrEmpty(currentMapSourceKey) && string.Equals(sourceKey, currentMapSourceKey, StringComparison.Ordinal);
                row.Loaded = true;
                row.Aliases = aliases != null ? aliases.GetAliases(sourceKey) : new List<string>();
                table.Rows.Add(row);
            }
            table.Rows.Sort(delegate(Rc8IdTableRow a, Rc8IdTableRow b)
            {
                bool aUnnumbered = a.Number == 0;
                bool bUnnumbered = b.Number == 0;
                if (aUnnumbered != bUnnumbered) return aUnnumbered ? 1 : -1;
                int byNumber = a.Number.CompareTo(b.Number);
                if (byNumber != 0) return byNumber;
                return string.CompareOrdinal(a.SourceKey, b.SourceKey);
            });
            return table;
        }

        internal static string GetCurrentMapSourceKey()
        {
            try
            {
                return GenerationContext.TryGetCurrentMapSourceKey();
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static bool TryResolveTarget(string token, out SteamPlayer player)
        {
            player = null;
            if (string.IsNullOrEmpty(token)) return false;
            try
            {
                return PlayerTool.tryGetSteamPlayer(token, out player) && player != null;
            }
            catch (Exception)
            {
                player = null;
                return false;
            }
        }

        internal static string SteamId64Of(SteamPlayer player)
        {
            if (player == null || player.playerID == null) return null;
            try
            {
                return player.playerID.steamID.m_SteamID.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static bool IsPlayerExecutor(CSteamID executorID)
        {
            try
            {
                if (executorID.m_SteamID == 0) return false;
                return PlayerTool.getSteamPlayer(executorID) != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void SendRendered(Rc8RenderedMessage message, CSteamID executorID, bool rich)
        {
            if (message == null || message.Pages == null || message.Pages.Count == 0) return;
            bool player = IsPlayerExecutor(executorID);
            for (int index = 0; index < message.Pages.Count; index++)
            {
                string page = message.Pages[index];
                if (string.IsNullOrEmpty(page)) continue;
                if (player)
                {
                    try
                    {
                        ChatManager.say(executorID, page, Color.white, rich);
                    }
                    catch (Exception exception)
                    {
                        UnboundIDPlugin.SafeLogWarning("RC8 chat delivery failed: " + exception.Message);
                    }
                }
                else
                {
                    try
                    {
                        CommandWindow.Log(page);
                    }
                    catch (Exception exception)
                    {
                        UnboundIDPlugin.SafeLogWarning("RC8 console delivery failed: " + exception.Message);
                    }
                }
            }
        }

        internal static void SendSimple(CSteamID executorID, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            bool player = IsPlayerExecutor(executorID);
            if (player)
            {
                try { ChatManager.say(executorID, text, Color.white, false); }
                catch (Exception exception) { UnboundIDPlugin.SafeLogWarning("RC8 chat delivery failed: " + exception.Message); }
            }
            else
            {
                try { CommandWindow.Log(text); }
                catch (Exception exception) { UnboundIDPlugin.SafeLogWarning("RC8 console delivery failed: " + exception.Message); }
            }
        }

        internal static void ReportReadyFailure(CSteamID executorID)
        {
            ReportError(executorID, ReadyFailureText, null);
        }

        internal static void ReportError(CSteamID executorID, string reason, Rc8CandidateSet candidates)
        {
            bool rich = IsPlayerExecutor(executorID);
            try
            {
                Rc8RenderedMessage message = Rc8ChatRenderer.RenderError(reason, candidates, rich);
                SendRendered(message, executorID, rich);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("RC8 error render failed: " + exception.Message);
                try
                {
                    // Renderer exception fallback keeps the same sanitize->strip->empty->truncate
                    // order and emits the footer phrase exactly once.
                    SendSimple(executorID, Rc8ChatRenderer.RenderErrorFallbackText(reason));
                }
                catch (Exception fallbackException)
                {
                    UnboundIDPlugin.SafeLogWarning("RC8 error fallback failed: " + fallbackException.Message);
                    SendSimple(executorID, "[无界ID] 操作失败；本次未发放。");
                }
            }
        }

        internal static void ReportStoreCorrupted(CSteamID executorID)
        {
            ReportError(executorID, CorruptedAlertText, null);
        }

        private static bool ReadAssetsIsLoading()
        {
            try
            {
                return Assets.isLoading;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static string FallbackSourceName(string sourceKey)
        {
            if (sourceKey != null && sourceKey.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
            {
                return "工坊包 " + sourceKey.Substring("workshop:".Length);
            }
            return "本地来源";
        }
    }
}
