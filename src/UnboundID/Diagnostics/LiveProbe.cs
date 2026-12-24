using System;
using SDG.Unturned;
using UnboundID.Attribution;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Resolution;

namespace UnboundID.Diagnostics
{
    /// <summary>
    /// 把 "游戏运行时这个 (type,id) 到底命中哪个 Asset" 探测成纯数据。
    /// 只在 Diagnostics 里使用：归因只读，不改变任何游戏行为。
    /// </summary>
    internal static class LiveProbe
    {
        internal static Func<EAssetType, ushort, Asset> FindByTypeAndId = Assets.find;

        /// <summary>
        /// 探测 Assets.find 实际返回的资产，并换算成来源标识 + 包内相对路径。
        /// 任何失败都返回 Found == false（并记一条警告），绝不抛出。
        /// </summary>
        public static LiveAssetFacts Probe(EAssetType type, ushort id)
        {
            LiveAssetFacts facts = new LiveAssetFacts();
            Asset asset = null;
            AssetsFindContextScope.EnterBypass();
            try
            {
                asset = FindByTypeAndId(type, id);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("LiveProbe: Assets.find(" + type + ":" + id + ") failed - " + exception.Message);
                return facts;
            }
            finally
            {
                AssetsFindContextScope.ExitBypass();
            }

            if (asset == null)
            {
                return facts;
            }

            facts.Found = true;
            try
            {
                facts.Guid = asset.GUID;
                facts.Name = asset.name ?? string.Empty;

                SourceKeyResult source = SourceKeyResolver.Resolve(asset);
                facts.SourceKey = source.SourceKey;

                string rootHint = null;
                AssetOrigin origin;
                if (UnturnedReflection.TryGetAssetOrigin(asset, out origin))
                {
                    RuntimeIndexRegistry.TryGetOriginRoot(origin, out rootHint);
                }

                facts.RelativePath = IdentityCollector.RelativeTo(asset.absoluteOriginFilePath, rootHint);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("LiveProbe: reading live asset fields for " + type + ":" + id + " failed - " + exception.Message);
            }

            return facts;
        }
    }
}
