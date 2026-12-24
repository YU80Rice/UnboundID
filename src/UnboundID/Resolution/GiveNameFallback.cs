using System;
using System.Collections.Generic;
using SDG.Unturned;
using UnboundID.Identity;
using UnboundID.Index;

namespace UnboundID.Resolution
{
    internal static class GiveNameFallback
    {
        internal static bool TryFindUnregistered(
            string input,
            IdentityIndex index,
            LiveAssetSnapshot liveAssets,
            AssetMappingObservation observation,
            out ItemAsset match)
        {
            match = null;
            if (index == null || liveAssets == null || observation == null || string.IsNullOrEmpty(input))
            {
                return false;
            }

            // A snapshot from an older mapping generation is never consumed by a newer mapping.
            if (!AssetsQueryInterceptor.IsMappingObservationCurrent(liveAssets, observation))
            {
                return false;
            }

            string text = input.Trim();
            if (text.Length == 0)
            {
                return false;
            }

            List<ItemAsset> candidates = CollectCandidates(index, liveAssets, observation);
            if (candidates.Count == 0)
            {
                return false;
            }

            if (TryUniqueRound(candidates, text, NameEquals, out match))
            {
                return true;
            }

            if (AnyRoundMatch(candidates, text, NameEquals))
            {
                return false;
            }

            if (TryUniqueRound(candidates, text, ItemNameEquals, out match))
            {
                return true;
            }

            if (AnyRoundMatch(candidates, text, ItemNameEquals))
            {
                return false;
            }

            if (TryUniqueRound(candidates, text, NameContains, out match))
            {
                return true;
            }

            if (AnyRoundMatch(candidates, text, NameContains))
            {
                return false;
            }

            if (TryUniqueRound(candidates, text, ItemNameContains, out match))
            {
                return true;
            }

            return false;
        }

        private static List<ItemAsset> CollectCandidates(
            IdentityIndex index,
            LiveAssetSnapshot liveAssets,
            AssetMappingObservation observation)
        {
            List<ItemAsset> candidates = new List<ItemAsset>();
            HashSet<ItemAsset> seen = new HashSet<ItemAsset>(ReferenceEqualityComparer<ItemAsset>.Instance);
            foreach (KeyValuePair<AssetIdKey, List<IdentityRecord>> entry in index.EntriesInOrder())
            {
                if (entry.Key.Type != EAssetType.ITEM)
                {
                    continue;
                }

                List<IdentityRecord> members = entry.Value;
                if (members == null)
                {
                    continue;
                }

                for (int i = 0; i < members.Count; i++)
                {
                    IdentityRecord record = members[i];
                    if (record == null || !liveAssets.IsHiddenFromVanillaMapping(record))
                    {
                        continue;
                    }

                    Asset asset;
                    if (!liveAssets.TryGetAsset(record, out asset) || asset == null)
                    {
                        continue;
                    }

                    ItemAsset itemAsset = asset as ItemAsset;
                    if (itemAsset == null || itemAsset.isPro)
                    {
                        continue;
                    }

                    ushort id;
                    try
                    {
                        id = itemAsset.id;
                    }
                    catch
                    {
                        continue;
                    }

                    if (id == 0)
                    {
                        continue;
                    }

                    if (!AssetsQueryInterceptor.IsUnregisteredInMapping(itemAsset, record.Guid, liveAssets, observation))
                    {
                        continue;
                    }

                    if (!AssetsQueryInterceptor.IsReachableByGiveAsset(itemAsset, index, liveAssets, observation))
                    {
                        continue;
                    }

                    if (seen.Add(itemAsset))
                    {
                        candidates.Add(itemAsset);
                    }
                }
            }

            return candidates;
        }

        private static bool TryUniqueRound(
            List<ItemAsset> candidates,
            string text,
            Func<ItemAsset, string, bool> predicate,
            out ItemAsset match)
        {
            match = null;
            int count = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (!predicate(candidates[i], text))
                {
                    continue;
                }

                count++;
                if (count == 1)
                {
                    match = candidates[i];
                }
                else
                {
                    match = null;
                }
            }

            return count == 1;
        }

        private static bool AnyRoundMatch(
            List<ItemAsset> candidates,
            string text,
            Func<ItemAsset, string, bool> predicate)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (predicate(candidates[i], text))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool NameEquals(ItemAsset asset, string text)
        {
            return string.Equals(text, asset.name, StringComparison.InvariantCultureIgnoreCase);
        }

        private static bool ItemNameEquals(ItemAsset asset, string text)
        {
            return string.Equals(text, asset.itemName, StringComparison.InvariantCultureIgnoreCase);
        }

        private static bool NameContains(ItemAsset asset, string text)
        {
            return asset.name != null && asset.name.IndexOf(text, StringComparison.InvariantCultureIgnoreCase) >= 0;
        }

        private static bool ItemNameContains(ItemAsset asset, string text)
        {
            return asset.itemName != null && asset.itemName.IndexOf(text, StringComparison.InvariantCultureIgnoreCase) >= 0;
        }
    }
}
