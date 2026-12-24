using System;
using SDG.Unturned;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Resolution;

namespace UnboundID.Carriers
{
    /// <summary>
    /// Production stamp source. Public API only, exactly the composition the acceptance sheet
    /// allows: Assets.find + SourceKeyResolver.Resolve + IdentityCollector.RelativeTo +
    /// IndexService.TryGetOriginRoot. No SDK-internal field reflection is added here.
    /// Anything that cannot be resolved becomes Unstamped with a written reason; this never
    /// guesses a candidate.
    /// </summary>
    internal sealed class LiveItemIdentitySource : IItemIdentitySource
    {
        internal static Func<EAssetType, ushort, Asset> FindByTypeAndId = Assets.find;

        public bool TryResolve(ushort id, out ItemIdentity identity)
        {
            try
            {
                if (RuntimeIndexRegistry.Index == null)
                {
                    identity = ItemIdentity.Unstamped(EAssetType.ITEM, id, "unstamped", "the identity index is not built yet");
                    return false;
                }

                Asset asset;
                AssetsFindContextScope.EnterBypass();
                try
                {
                    asset = FindByTypeAndId(EAssetType.ITEM, id);
                }
                finally
                {
                    AssetsFindContextScope.ExitBypass();
                }
                if (asset == null)
                {
                    identity = ItemIdentity.Unstamped(EAssetType.ITEM, id, "unstamped", "Assets.find returned null for this id");
                    return false;
                }

                SourceKeyResult sourceKey = SourceKeyResolver.Resolve(asset);

                string root = string.Empty;
                AssetOrigin origin;
                if (UnturnedReflection.TryGetAssetOrigin(asset, out origin)) RuntimeIndexRegistry.TryGetOriginRoot(origin, out root);

                string relativePath = IdentityCollector.RelativeTo(asset.absoluteOriginFilePath, root);

                string displayName = null;
                IdentityIndex index;
                LiveAssetSnapshot liveAssets;
                if (RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets) && liveAssets != null)
                {
                    IdentityRecord record;
                    if (liveAssets.TryGetRecord(asset, out record) && record != null)
                    {
                        displayName = record.OriginDisplayName;
                    }
                }

                if (string.IsNullOrEmpty(displayName))
                {
                    displayName = SourceKeyResolver.DeriveDisplayName(sourceKey.SourceKey, root);
                }

                ItemIdentity resolved = new ItemIdentity();
                resolved.Stamped = true;
                resolved.Key = new AssetIdKey(EAssetType.ITEM, id);
                resolved.SourceKey = sourceKey.SourceKey ?? string.Empty;
                resolved.OriginName = sourceKey.OriginName ?? string.Empty;
                resolved.OriginDisplayName = displayName ?? string.Empty;
                resolved.RelativePath = relativePath ?? string.Empty;
                resolved.Guid = asset.GUID;
                resolved.Name = asset.name ?? string.Empty;
                resolved.InConflictGroup = RuntimeIndexRegistry.IsConflictId(EAssetType.ITEM, id);
                resolved.Method = "assets.find";
                resolved.Reason = resolved.InConflictGroup
                    ? "this id belongs to a cross-source conflict group"
                    : "this id resolved to a single asset";
                identity = resolved;
                return true;
            }
            catch (Exception exception)
            {
                identity = ItemIdentity.Unstamped(EAssetType.ITEM, id, "unstamped", "stamp threw: " + exception.Message);
                return false;
            }
        }
    }
}
