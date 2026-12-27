using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using SDG.Unturned;
using Steamworks;
using UnboundID.Commands;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Resolution;

namespace UnboundID.Patches
{
    /// <summary>
    /// RC8 /give Prefix (blueprint D). Non-RC8 parameters return true so vanilla CommandGive runs
    /// verbatim. Numeric/selector candidates are gated by Rc8IndexReadiness; conflicts never call
    /// vanilla giveItem/GiveAsset. Exact grants open a generation frame with the exact live asset
    /// reference, verify the resolved asset by reference, then invoke GiveAsset reflectively.
    /// </summary>
    [HarmonyPatch(typeof(CommandGive), "execute")]
    internal static class CommandGiveRc8Patch
    {
        private static readonly object ReflectionSync = new object();
        private static MethodInfo giveAssetMethod;
        private static bool giveAssetMethodResolved;

        [HarmonyPrefix]
        internal static bool Prefix(CommandGive __instance, CSteamID executorID, string parameter)
        {
            if (!Provider.isServer || !Provider.hasCheats)
            {
                return true;
            }

            Rc8ParseResult parsed;
            try
            {
                parsed = Rc8Input.ParseGive(parameter, executorID.m_SteamID.ToString(CultureInfo.InvariantCulture), delegate(string token)
                {
                    SteamPlayer resolved;
                    return Rc8RuntimeSupport.TryResolveTarget(token, out resolved);
                });
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("RC8 parse failed; passing through vanilla: " + exception.Message);
                return true;
            }

            if (parsed == null || parsed.Kind == Rc8ParseKind.PassThrough)
            {
                return true;
            }

            // PassThrough for console/UnityEvent with no explicit target: vanilla reports NoPlayer.
            SteamPlayer selfPlayer = null;
            if (parsed.Kind == Rc8ParseKind.Give && parsed.Parsed != null && parsed.Parsed.TargetMode == Rc8TargetMode.Self)
            {
                if (!Rc8RuntimeSupport.IsPlayerExecutor(executorID))
                {
                    return true;
                }
                try { selfPlayer = PlayerTool.getSteamPlayer(executorID); }
                catch (Exception) { selfPlayer = null; }
                if (selfPlayer == null)
                {
                    return true;
                }
            }

            try
            {
                if (parsed.Kind == Rc8ParseKind.Error)
                {
                    Rc8ReadySnapshot errorReady = Rc8RuntimeSupport.AcquireReadySnapshot();
                    if (errorReady == null || errorReady.Readiness == null || !errorReady.Readiness.Ready)
                    {
                        Rc8RuntimeSupport.ReportReadyFailure(executorID);
                        return false;
                    }
                    Rc8RuntimeSupport.ReportError(executorID, parsed.ErrorMessage ?? "来源选择器格式无效", null);
                    return false;
                }

                if (parsed.Kind != Rc8ParseKind.Give || parsed.Parsed == null)
                {
                    return true;
                }

                Rc8ParsedGive give = parsed.Parsed;
                Rc8ReadySnapshot snapshot = Rc8RuntimeSupport.AcquireReadySnapshot();
                if (snapshot == null || snapshot.Readiness == null || !snapshot.Readiness.Ready)
                {
                    Rc8RuntimeSupport.ReportReadyFailure(executorID);
                    return false;
                }

                Rc8SourceNumberView numbers;
                Rc8AliasView aliases;
                bool storeHealthy;
                bool storeCorrupted;
                string sourceError;
                Rc8SourceRuntime.TryGetViews(snapshot.Index, out numbers, out aliases, out storeHealthy, out storeCorrupted, out sourceError);

                SteamPlayer target;
                string targetSteamId64 = null;
                bool targetPlayerAvailable;
                if (give.TargetMode == Rc8TargetMode.Explicit)
                {
                    if (!Rc8RuntimeSupport.TryResolveTarget(give.TargetToken, out target) || target == null)
                    {
                        Rc8RuntimeSupport.ReportError(executorID, "目标玩家不可用", null);
                        return false;
                    }
                    targetSteamId64 = Rc8RuntimeSupport.SteamId64Of(target);
                    targetPlayerAvailable = target.player != null && !string.IsNullOrEmpty(targetSteamId64);
                }
                else
                {
                    target = selfPlayer;
                    targetPlayerAvailable = target != null && target.player != null;
                }

                List<IdentityRecord> records;
                Rc8RuntimeSupport.TryGetRecords(snapshot.Index, give.ItemId, out records);
                string currentMapSourceKey = Rc8RuntimeSupport.GetCurrentMapSourceKey();
                Rc8CandidateSet all = Rc8RuntimeSupport.BuildCandidateSet(
                    records,
                    snapshot.Live,
                    numbers,
                    aliases,
                    targetPlayerAvailable,
                    give.TargetMode,
                    targetSteamId64,
                    give.HasQuantity,
                    give.Quantity,
                    currentMapSourceKey);

                bool storeUnhealthy = !storeHealthy || storeCorrupted || numbers == null || numbers.Corrupted || !numbers.Healthy;

                if (give.IsBareNumeric)
                {
                    // RC9: pure decision table controls ASCII PassThrough vs fullwidth-normalized own
                    // numeric handling. Keep the literal count checks for the existing glue contract.
                    IdentityRecord uniqueRecord = null;
                    bool uniqueCandidateAvailable = false;
                    string uniqueUnavailableReason = null;
                    if (all.Count == 0)
                    {
                        uniqueRecord = null;
                    }
                    if (all.Count == 1)
                    {
                        uniqueRecord = FirstNonNullRecord(records);
                        uniqueCandidateAvailable = CheckUniqueBareCandidate(uniqueRecord, give, snapshot, out uniqueUnavailableReason);
                    }

                    Rc8OwnNumericDecision decision = Rc8Input.DecideOwnNumericGive(
                        give.RequiresOwnNumericGive,
                        all.Count,
                        uniqueCandidateAvailable,
                        targetPlayerAvailable,
                        storeUnhealthy);
                    if (decision == Rc8OwnNumericDecision.PassThrough)
                    {
                        // ASCII bare 0/1 keeps vanilla behavior; no RC8 message and no zero-give.
                        return true;
                    }
                    if (decision == Rc8OwnNumericDecision.SilentZero)
                    {
                        // Fullwidth-normalized bare with 0 candidates: silent zero (no RC8 message,
                        // never falls back to vanilla for the fullwidth raw parameter).
                        return false;
                    }
                    if (decision == Rc8OwnNumericDecision.ConflictPrompt)
                    {
                        Rc8RenderedMessage conflict = Rc8ChatRenderer.RenderGiveCandidates(
                            all,
                            give.ItemId,
                            give.TargetMode,
                            targetSteamId64,
                            give.HasQuantity,
                            give.Quantity,
                            Rc8RuntimeSupport.IsPlayerExecutor(executorID));
                        Rc8RuntimeSupport.SendRendered(conflict, executorID, Rc8RuntimeSupport.IsPlayerExecutor(executorID));
                        return false;
                    }
                    if (decision == Rc8OwnNumericDecision.Error)
                    {
                        string errorReason;
                        if (!targetPlayerAvailable) errorReason = "目标玩家不可用";
                        else errorReason = string.IsNullOrEmpty(uniqueUnavailableReason) ? "无法确定精确身份" : uniqueUnavailableReason;
                        Rc8RuntimeSupport.ReportError(executorID, "无法发放：" + errorReason, null);
                        return false;
                    }

                    // OwnUniqueExact: in-plugin exact give; never falls back to default winner/raw ID/vanilla.
                    if (uniqueRecord == null)
                    {
                        Rc8RuntimeSupport.ReportError(executorID, "无法发放：无法确定精确身份", null);
                        return false;
                    }
                    string uniqueGiveError;
                    bool uniquePartial;
                    if (!Rc8ExactGiveExecutor.TryGive(__instance, target, uniqueRecord, give, snapshot, storeHealthy && !storeCorrupted, false, out uniqueGiveError, out uniquePartial))
                    {
                        if (uniquePartial)
                        {
                            Rc8RuntimeSupport.SendSimple(executorID, "[无界ID] " + (string.IsNullOrEmpty(uniqueGiveError) ? "可能已部分发放，请检查背包；不会自动重试。" : uniqueGiveError));
                        }
                        else
                        {
                            Rc8RuntimeSupport.ReportError(executorID, uniqueGiveError ?? "无法精确发放", null);
                        }
                    }
                    return false;
                }

                if (!give.HasSource)
                {
                    return true;
                }

                if (storeUnhealthy)
                {
                    Rc8RuntimeSupport.ReportError(executorID, "来源编号未就绪或存储损坏，请管理员修复", null);
                    return false;
                }

                List<IdentityRecord> matchedRecords = new List<IdentityRecord>();
                bool vanillaOnly = string.Equals(give.SourceToken, "0", StringComparison.Ordinal);
                if (vanillaOnly)
                {
                    if (records != null)
                    {
                        for (int index = 0; index < records.Count; index++)
                        {
                            IdentityRecord record = records[index];
                            if (record != null && Rc8CandidatePolicy.IsVanillaSourceKey(record.SourceKey)) matchedRecords.Add(record);
                        }
                    }
                }
                else
                {
                    string resolvedSourceKey;
                    bool ambiguous;
                    string resolveError;
                    if (!Rc8SourceRuntime.TryResolveSelectorLocked(give.SourceToken, out resolvedSourceKey, out ambiguous, out resolveError))
                    {
                        if (ambiguous)
                        {
                            Rc8RuntimeSupport.ReportError(executorID, "来源简称或编号存在歧义，请使用更明确的来源", all);
                        }
                        else
                        {
                            Rc8RuntimeSupport.ReportError(executorID, "未找到来源 " + Rc8ChatRenderer.SanitizeForInline(give.SourceToken, 24), all);
                        }
                        return false;
                    }
                    if (records != null)
                    {
                        for (int index = 0; index < records.Count; index++)
                        {
                            IdentityRecord record = records[index];
                            if (record != null && string.Equals(record.SourceKey, resolvedSourceKey, StringComparison.Ordinal))
                            {
                                matchedRecords.Add(record);
                            }
                        }
                    }
                }

                if (matchedRecords.Count == 0)
                {
                    Rc8RuntimeSupport.ReportError(executorID, "编号 " + give.ItemId.ToString(CultureInfo.InvariantCulture) + " 在该来源没有物品", all);
                    return false;
                }

                Rc8CandidateSet filtered = Rc8RuntimeSupport.BuildCandidateSet(
                    matchedRecords,
                    snapshot.Live,
                    numbers,
                    aliases,
                    targetPlayerAvailable,
                    give.TargetMode,
                    targetSteamId64,
                    give.HasQuantity,
                    give.Quantity,
                    currentMapSourceKey);

                if (filtered.Count > 1 && !give.HasOrdinal)
                {
                    Rc8RuntimeSupport.ReportError(executorID, "同源存在多个身份，请使用 @来源号.序号 或逐条完整指令", all);
                    return false;
                }

                int chosenOrdinal = give.HasOrdinal ? give.SourceOrdinal : 1;
                if (give.HasOrdinal && (chosenOrdinal <= 0 || chosenOrdinal > matchedRecords.Count))
                {
                    Rc8RuntimeSupport.ReportError(executorID, "来源序号无效或超出范围", all);
                    return false;
                }
                if (!give.HasOrdinal && matchedRecords.Count == 1)
                {
                    chosenOrdinal = 1;
                }
                if (give.HasOrdinal && matchedRecords.Count == 1 && chosenOrdinal != 1)
                {
                    Rc8RuntimeSupport.ReportError(executorID, "来源序号无效或超出范围", all);
                    return false;
                }

                IdentityRecord chosenRecord = matchedRecords[chosenOrdinal - 1];
                Rc8CandidateView chosenView = null;
                for (int index = 0; index < filtered.Candidates.Count; index++)
                {
                    Rc8CandidateView candidate = filtered.Candidates[index];
                    if (candidate != null && candidate.IdentityOrdinal == chosenOrdinal
                        && string.Equals(candidate.SourceKey, chosenRecord.SourceKey, StringComparison.Ordinal))
                    {
                        chosenView = candidate;
                        break;
                    }
                }
                if (chosenView == null)
                {
                    Rc8RuntimeSupport.ReportError(executorID, "无法确定精确身份", all);
                    return false;
                }
                if (!chosenView.IsGiveable)
                {
                    string reason = string.IsNullOrEmpty(chosenView.UnavailableReason) ? "不可得" : chosenView.UnavailableReason;
                    Rc8RuntimeSupport.ReportError(executorID, "无法发放：" + reason, all);
                    return false;
                }
                string giveError;
                bool partial;
                if (!Rc8ExactGiveExecutor.TryGive(__instance, target, chosenRecord, give, snapshot, storeHealthy && !storeCorrupted, true, out giveError, out partial))
                {
                    if (partial)
                    {
                        Rc8RuntimeSupport.SendSimple(executorID, "[无界ID] " + (string.IsNullOrEmpty(giveError) ? "可能已部分发放，请检查背包；不会自动重试。" : giveError));
                    }
                    else
                    {
                        Rc8RuntimeSupport.ReportError(executorID, giveError ?? "无法精确发放", null);
                    }
                }
                return false;
            }
            catch (Exception exception)
            {
                try { UnboundIDPlugin.SafeLogWarning("RC8 give handling failed: " + exception.Message); } catch (Exception) { }
                try { Rc8RuntimeSupport.ReportError(executorID, "处理指令失败", null); } catch (Exception) { }
                return false;
            }
        }

        private static IdentityRecord FirstNonNullRecord(List<IdentityRecord> records)
        {
            if (records == null) return null;
            for (int index = 0; index < records.Count; index++)
            {
                if (records[index] != null) return records[index];
            }
            return null;
        }

        /// <summary>
        /// Lightweight unique-bare availability check used only for the pure decision table:
        /// record/asset must be live, the right type/id, and not Pro. Store/source-number health is
        /// deliberately ignored (unique fullwidth bare does not require the source registry).
        /// </summary>
        private static bool CheckUniqueBareCandidate(IdentityRecord record, Rc8ParsedGive give, Rc8ReadySnapshot snapshot, out string reason)
        {
            reason = null;
            if (record == null)
            {
                reason = "无法确定精确身份";
                return false;
            }
            if (record.Type != EAssetType.ITEM || record.Id != give.ItemId)
            {
                reason = "精确身份不匹配";
                return false;
            }
            try
            {
                Asset asset;
                if (snapshot == null || snapshot.Live == null || !snapshot.Live.TryGetAsset(record, out asset) || !(asset is ItemAsset))
                {
                    reason = "资产缺失";
                    return false;
                }
                ItemAsset item = (ItemAsset)asset;
                if (item.isPro)
                {
                    reason = "Pro 物品不可发放";
                    return false;
                }
                if (item.id != give.ItemId)
                {
                    reason = "精确资产编号不匹配";
                    return false;
                }
            }
            catch (Exception)
            {
                reason = "无法读取精确资产";
                return false;
            }
            return true;
        }

        internal static bool TryExactGive(
            CommandGive instance,
            SteamPlayer target,
            IdentityRecord record,
            Rc8ParsedGive parsed,
            Rc8ReadySnapshot snapshot,
            bool storeHealthy,
            bool requireSourceNumberStore,
            out string error,
            out bool partialPossible)
        {
            error = null;
            partialPossible = false;
            if (instance == null || record == null || parsed == null || snapshot == null || snapshot.Live == null || snapshot.Index == null)
            {
                error = "无法精确发放：上下文不完整";
                return false;
            }
            if (snapshot.Readiness == null || !snapshot.Readiness.Ready)
            {
                error = Rc8RuntimeSupport.ReadyFailureText;
                return false;
            }
            // Store liveness was judged under Rc8SourceRuntime.SyncRoot by the caller; this method
            // must never touch the live SourceNumberStore after the lock has been released.
            if (requireSourceNumberStore && !storeHealthy)
            {
                error = "来源编号未就绪或存储损坏";
                return false;
            }
            if (target == null || target.player == null)
            {
                error = "目标玩家不可用";
                return false;
            }
            if (record.Type != EAssetType.ITEM || record.Id != parsed.ItemId)
            {
                error = "精确身份不匹配";
                return false;
            }

            Asset asset;
            ItemAsset exact;
            try
            {
                if (!snapshot.Live.TryGetAsset(record, out asset) || !(asset is ItemAsset))
                {
                    error = "资产缺失";
                    return false;
                }
                exact = (ItemAsset)asset;
            }
            catch (Exception)
            {
                error = "无法读取精确资产";
                return false;
            }

            if (exact.isPro)
            {
                error = "无法发放：Pro 物品不可发放";
                return false;
            }
            if (exact.id != parsed.ItemId)
            {
                error = "精确资产编号不匹配";
                return false;
            }
            MethodInfo method = ResolveGiveAsset();
            if (method == null)
            {
                error = "精确发放方法不可用";
                return false;
            }

            bool frameState = false;
            try
            {
                frameState = GenEntryScope.OpenFromAsset(exact, GenEntryScope.SiteGiveAsset);
                if (!frameState)
                {
                    error = "无法打开精确生成帧";
                    return false;
                }

                Asset resolved = Assets.find(EAssetType.ITEM, exact.id);
                if (!ReferenceEquals(resolved, exact))
                {
                    error = "无法确认精确资产";
                    return false;
                }

                try
                {
                    method.Invoke(instance, new object[] { target, exact, parsed.Quantity });
                    return true;
                }
                catch (Exception)
                {
                    // The method may have already mutated the inventory. Never retry and never let the
                    // vanilla path run a second time; report the partial-grant possibility.
                    partialPossible = true;
                    error = "可能已部分发放，请检查背包；不会自动重试。";
                    return false;
                }
            }
            finally
            {
                if (frameState)
                {
                    try { GenEntryScope.Close(true); }
                    catch (Exception exception) { UnboundIDPlugin.SafeLogWarning("RC8 exact frame close failed: " + exception.Message); }
                }
            }
        }

        internal static bool TryExactGive(
            CommandGive instance,
            SteamPlayer target,
            IdentityRecord record,
            Rc8ParsedGive parsed,
            Rc8ReadySnapshot snapshot,
            bool storeHealthy,
            out string error,
            out bool partialPossible)
        {
            return TryExactGive(instance, target, record, parsed, snapshot, storeHealthy, true, out error, out partialPossible);
        }

        internal static MethodInfo ResolveGiveAsset()
        {
            lock (ReflectionSync)
            {
                if (giveAssetMethodResolved) return giveAssetMethod;
                giveAssetMethodResolved = true;
                try
                {
                    giveAssetMethod = typeof(CommandGive).GetMethod(
                        "GiveAsset",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                        null,
                        new Type[] { typeof(SteamPlayer), typeof(Asset), typeof(uint) },
                        null);
                }
                catch (Exception)
                {
                    giveAssetMethod = null;
                }
                return giveAssetMethod;
            }
        }
    }

    /// <summary>
    /// Exact-give seam (blueprint C item 5): preflight, generation frame with exact identity hint,
    /// in-frame ReferenceEquals check, reflective GiveAsset, and partial-grant error policy.
    /// </summary>
    internal static class Rc8ExactGiveExecutor
    {
        internal static bool TryExactGive(
            CommandGive instance,
            SteamPlayer target,
            IdentityRecord record,
            Rc8ParsedGive parsed,
            Rc8ReadySnapshot snapshot,
            bool storeHealthy,
            bool requireSourceNumberStore,
            out string error,
            out bool partialPossible)
        {
            return CommandGiveRc8Patch.TryExactGive(instance, target, record, parsed, snapshot, storeHealthy, requireSourceNumberStore, out error, out partialPossible);
        }

        internal static bool TryGive(
            CommandGive instance,
            SteamPlayer target,
            IdentityRecord record,
            Rc8ParsedGive parsed,
            Rc8ReadySnapshot snapshot,
            bool storeHealthy,
            bool requireSourceNumberStore,
            out string error,
            out bool partialPossible)
        {
            return CommandGiveRc8Patch.TryExactGive(instance, target, record, parsed, snapshot, storeHealthy, requireSourceNumberStore, out error, out partialPossible);
        }

        // Compatibility overloads: old callers default to requiring a healthy source-number store;
        // the unique fullwidth bare path must call the explicit false overload above.
        internal static bool TryExactGive(
            CommandGive instance,
            SteamPlayer target,
            IdentityRecord record,
            Rc8ParsedGive parsed,
            Rc8ReadySnapshot snapshot,
            bool storeHealthy,
            out string error,
            out bool partialPossible)
        {
            return CommandGiveRc8Patch.TryExactGive(instance, target, record, parsed, snapshot, storeHealthy, true, out error, out partialPossible);
        }

        internal static bool TryGive(
            CommandGive instance,
            SteamPlayer target,
            IdentityRecord record,
            Rc8ParsedGive parsed,
            Rc8ReadySnapshot snapshot,
            bool storeHealthy,
            out string error,
            out bool partialPossible)
        {
            return CommandGiveRc8Patch.TryExactGive(instance, target, record, parsed, snapshot, storeHealthy, true, out error, out partialPossible);
        }
    }

}
