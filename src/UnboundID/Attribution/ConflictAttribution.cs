using System;
using System.Collections.Generic;
using UnboundID.Identity;
using UnboundID.Index;

namespace UnboundID.Attribution
{
    /// <summary>
    /// 把一份冲突报告与运行时事实对照，判断每个冲突键当前真正生效的是哪一个候选。
    /// 只做判定与取证，不修改任何游戏状态，也不改变索引。
    /// </summary>
    internal static class ConflictAttribution
    {
        /// <summary>
        /// 为每个跨来源冲突组生成一条归因结果。probe 为 null（离线运行）时全部记为 Unknown。
        /// 该方法不抛异常：单组失败只影响该组，并在 Reason 里留下原因。
        /// </summary>
        public static AttributionReport Attribute(IdentityIndex index, ConflictReport report, LiveAssetProbe probe)
        {
            AttributionReport result = new AttributionReport();
            if (report == null || report.CrossSource == null)
            {
                return result;
            }

            for (int i = 0; i < report.CrossSource.Count; i++)
            {
                GroupAttribution group = new GroupAttribution();
                try
                {
                    AttributeGroup(index, report.CrossSource[i], probe, group);
                }
                catch (Exception exception)
                {
                    group.LiveWinner = null;
                    group.Shadowed.Clear();
                    group.Reason = "归因过程抛出异常：" + exception.Message;
                }
                result.Groups.Add(group);
            }

            return result;
        }

        private static void AttributeGroup(IdentityIndex index, ConflictGroup source, LiveAssetProbe probe, GroupAttribution target)
        {
            if (source != null)
            {
                target.Key = source.Key;
            }

            List<IdentityRecord> candidates = source == null ? null : source.Members;
            if ((candidates == null || candidates.Count == 0) && index != null)
            {
                List<IdentityRecord> indexed;
                if (index.TryGet(target.Key, out indexed))
                {
                    candidates = indexed;
                }
            }
            if (candidates == null)
            {
                candidates = new List<IdentityRecord>();
            }

            // 直接复用索引里那份已按 IdentityComparer 排序的列表，绝不重新排序。
            target.Candidates = candidates;

            if (candidates.Count == 0)
            {
                target.Reason = "该键没有任何候选，无法归因";
                return;
            }

            if (probe == null)
            {
                target.Reason = "没有 live probe（离线运行或未注入探针），无法判断谁真正生效";
                return;
            }

            LiveAssetFacts facts;
            try
            {
                facts = probe(target.Key.Type, target.Key.Id);
            }
            catch (Exception exception)
            {
                target.Reason = "live probe 抛出异常：" + exception.Message;
                return;
            }

            target.Live = facts;
            target.ProbeRan = true;

            if (!facts.Found)
            {
                target.Reason = "live probe 在游戏里没有找到该 (type,id) 的资产";
                return;
            }

            string reason;
            IdentityRecord winner = Match(candidates, facts, out reason);
            target.Reason = reason;
            target.LiveWinner = winner;

            if (winner != null)
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (!ReferenceEquals(candidates[i], winner))
                    {
                        target.Shadowed.Add(candidates[i]);
                    }
                }
            }
        }

        private static IdentityRecord Match(List<IdentityRecord> candidates, LiveAssetFacts facts, out string reason)
        {
            string liveSource = facts.SourceKey ?? string.Empty;
            string livePath = facts.RelativePath ?? string.Empty;

            // 第一级：来源 + 相对路径。作者挪动文件后这一级会失效，所以后面还有兜底。
            if (liveSource.Length > 0 && livePath.Length > 0)
            {
                List<IdentityRecord> hits = new List<IdentityRecord>();
                for (int i = 0; i < candidates.Count; i++)
                {
                    IdentityRecord candidate = candidates[i];
                    if (candidate == null)
                    {
                        continue;
                    }
                    if (!string.Equals(candidate.SourceKey ?? string.Empty, liveSource, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (!string.Equals(candidate.RelativePath ?? string.Empty, livePath, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    hits.Add(candidate);
                }

                if (hits.Count == 1)
                {
                    reason = "命中「来源 + 相对路径」：" + liveSource + " :: " + livePath;
                    return hits[0];
                }
                if (hits.Count > 1)
                {
                    reason = hits.Count + " 个候选共享同一「来源 + 相对路径」，无法据此判定谁真正生效";
                    return null;
                }
            }

            // 第二级：GUID。Guid.Empty 不参与判定，避免无 GUID 的资产互相误判。
            if (facts.Guid != Guid.Empty)
            {
                List<IdentityRecord> hits = new List<IdentityRecord>();
                for (int i = 0; i < candidates.Count; i++)
                {
                    IdentityRecord candidate = candidates[i];
                    if (candidate != null && candidate.Guid == facts.Guid)
                    {
                        hits.Add(candidate);
                    }
                }

                if (hits.Count == 1)
                {
                    reason = "命中 GUID：" + facts.Guid;
                    return hits[0];
                }
                if (hits.Count > 1)
                {
                    reason = hits.Count + " 个候选共享同一 GUID，无法据此判定谁真正生效";
                    return null;
                }
            }

            // 第三级：显示名。只在候选内唯一时才算数。
            string liveName = facts.Name ?? string.Empty;
            if (liveName.Length > 0)
            {
                List<IdentityRecord> hits = new List<IdentityRecord>();
                for (int i = 0; i < candidates.Count; i++)
                {
                    IdentityRecord candidate = candidates[i];
                    if (candidate != null && string.Equals(candidate.Name ?? string.Empty, liveName, StringComparison.Ordinal))
                    {
                        hits.Add(candidate);
                    }
                }

                if (hits.Count == 1)
                {
                    reason = "命中显示名：" + liveName;
                    return hits[0];
                }
                if (hits.Count > 1)
                {
                    reason = hits.Count + " 个候选共享同一显示名，无法据此判定谁真正生效";
                    return null;
                }
            }

            reason = "live 资产的来源/相对路径/GUID/名称都无法区分这 " + candidates.Count + " 个候选，保持 Unknown";
            return null;
        }
    }
}
