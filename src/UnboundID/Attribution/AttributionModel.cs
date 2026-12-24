using System;
using System.Collections.Generic;
using SDG.Unturned;
using UnboundID.Identity;

namespace UnboundID.Attribution
{
    /// <summary>
    /// 运行时对某个 (type,id) 的实际查询结果。纯数据，不持有任何 Unity 对象，
    /// 这样离线自测可以注入合成事实，匹配逻辑不需要游戏进程也能验证。
    /// </summary>
    internal struct LiveAssetFacts
    {
        /// <summary>游戏是否真的返回了该 (type,id) 的资产。</summary>
        public bool Found;

        /// <summary>游戏报告的资产 GUID（资产没有 GUID 时为 Guid.Empty）。</summary>
        public Guid Guid;

        /// <summary>游戏报告的资产显示名。</summary>
        public string Name;

        /// <summary>生效资产的来源标识，例如 workshop:2617687827。</summary>
        public string SourceKey;

        /// <summary>生效资产在包内的相对路径（根目录未知时退化为文件名）。</summary>
        public string RelativePath;
    }

    /// <summary>
    /// 读取某个 (type,id) 的运行时事实。以委托注入，归因逻辑因此保持离线可测。
    /// </summary>
    /// <remarks>
    /// 这里刻意使用自定义委托而不是 System.Action：同时引入 System 与 SDG.Unturned 时
    /// Action 会二义，自定义委托没有这个风险。
    /// </remarks>
    internal delegate LiveAssetFacts LiveAssetProbe(EAssetType type, ushort id);

    /// <summary>
    /// 单个冲突键的归因结果。
    /// </summary>
    internal sealed class GroupAttribution
    {
        public AssetIdKey Key;

        /// <summary>该键的全部候选，保持 IdentityIndex 的既有顺序。</summary>
        public List<IdentityRecord> Candidates = new List<IdentityRecord>();

        /// <summary>探针返回的运行时事实（探针未运行或抛异常时为默认值）。</summary>
        public LiveAssetFacts Live;

        /// <summary>探针是否成功执行过（即使没有找到资产也算执行过）。</summary>
        public bool ProbeRan;

        /// <summary>游戏实际生效的候选；无法判定时为 null，绝不猜测。</summary>
        public IdentityRecord LiveWinner;

        /// <summary>游戏未生效的候选，保持 IdentityIndex 顺序；未判定时为空。</summary>
        public List<IdentityRecord> Shadowed = new List<IdentityRecord>();

        /// <summary>判定依据（哪一级信号命中，或为什么无法判定）。</summary>
        public string Reason = string.Empty;

        /// <summary>探针跑过但游戏里没有该 (type,id) 的资产。</summary>
        public bool ProbeMissing
        {
            get { return ProbeRan && !Live.Found; }
        }

        /// <summary>是否唯一确定了一个生效候选。</summary>
        public bool Identified
        {
            get { return LiveWinner != null; }
        }
    }

    /// <summary>
    /// 整份冲突报告的归因结果：每个跨来源冲突组恰好一条，不多不少。
    /// </summary>
    internal sealed class AttributionReport
    {
        public List<GroupAttribution> Groups = new List<GroupAttribution>();

        public int GroupsExamined
        {
            get { return Groups.Count; }
        }

        public int LiveIdentified
        {
            get
            {
                int count = 0;
                for (int i = 0; i < Groups.Count; i++)
                {
                    if (Groups[i] != null && Groups[i].Identified)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        public int Unknown
        {
            get
            {
                int count = 0;
                for (int i = 0; i < Groups.Count; i++)
                {
                    if (Groups[i] != null && !Groups[i].Identified)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        public int ProbeMissing
        {
            get
            {
                int count = 0;
                for (int i = 0; i < Groups.Count; i++)
                {
                    if (Groups[i] != null && Groups[i].ProbeMissing)
                    {
                        count++;
                    }
                }
                return count;
            }
        }
    }
}
