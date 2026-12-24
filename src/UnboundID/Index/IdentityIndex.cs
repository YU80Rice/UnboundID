using System;
using System.Collections.Generic;
using SDG.Unturned;
using UnboundID.Identity;

namespace UnboundID.Index
{
    /// <summary>
    /// Candidate-set index: every registered asset is kept under its (type,id) slot.
    /// Unlike the vanilla mapping (Bundles/Assets.cs:895-925 keeps only the first asset for a
    /// non-overriding slot and drops the rest) this list never discards a duplicate, which is
    /// the entire point of the P1 candidate index.
    /// </summary>
    internal sealed class IdentityIndex
    {
        private readonly Dictionary<AssetIdKey, List<IdentityRecord>> byId;
        private readonly List<AssetIdKey> sortedKeys;

        private IdentityIndex(Dictionary<AssetIdKey, List<IdentityRecord>> byId, int assetCount, int sourceCount)
        {
            this.byId = byId;
            AssetCount = assetCount;
            SourceCount = sourceCount;
            sortedKeys = new List<AssetIdKey>(byId.Keys);
            sortedKeys.Sort(AssetIdKey.Compare);
        }

        public int AssetCount { get; private set; }
        public int KeyCount { get { return byId.Count; } }
        public int SourceCount { get; private set; }
        public IReadOnlyList<AssetIdKey> SortedKeys { get { return sortedKeys; } }

        public static IdentityIndex Build(IEnumerable<IdentityRecord> records)
        {
            Dictionary<AssetIdKey, List<IdentityRecord>> map = new Dictionary<AssetIdKey, List<IdentityRecord>>();
            HashSet<string> sources = new HashSet<string>(StringComparer.Ordinal);
            int assetCount = 0;

            if (records != null)
            {
                foreach (IdentityRecord record in records)
                {
                    if (record == null)
                    {
                        continue;
                    }

                    assetCount++;
                    sources.Add(record.SourceKey);

                    AssetIdKey key = new AssetIdKey(record.Type, record.Id);
                    List<IdentityRecord> members;
                    if (!map.TryGetValue(key, out members))
                    {
                        members = new List<IdentityRecord>();
                        map[key] = members;
                    }
                    members.Add(record);
                }
            }

            foreach (List<IdentityRecord> members in map.Values)
            {
                members.Sort(IdentityComparer.Instance);
            }

            return new IdentityIndex(map, assetCount, sources.Count);
        }

        public bool TryGet(AssetIdKey key, out List<IdentityRecord> members)
        {
            return byId.TryGetValue(key, out members);
        }

        /// <summary>
        /// True when at least two distinct source keys claim this (type,id) slot.
        /// Mirrors ConflictDetector's cross-source definition without requiring a full report scan.
        /// </summary>
        public bool IsCrossSourceConflict(AssetIdKey key)
        {
            List<IdentityRecord> members;
            if (!byId.TryGetValue(key, out members) || members == null || members.Count < 2)
            {
                return false;
            }

            string firstSource = null;
            bool hasFirst = false;
            for (int index = 0; index < members.Count; index++)
            {
                IdentityRecord member = members[index];
                if (member == null)
                {
                    continue;
                }

                if (!hasFirst)
                {
                    firstSource = member.SourceKey;
                    hasFirst = true;
                    continue;
                }

                if (!string.Equals(member.SourceKey, firstSource, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        public IEnumerable<KeyValuePair<AssetIdKey, List<IdentityRecord>>> EntriesInOrder()
        {
            for (int index = 0; index < sortedKeys.Count; index++)
            {
                AssetIdKey key = sortedKeys[index];
                yield return new KeyValuePair<AssetIdKey, List<IdentityRecord>>(key, byId[key]);
            }
        }

        public List<IdentityRecord> FindByGuid(Guid guid, int maxResults)
        {
            List<IdentityRecord> found = new List<IdentityRecord>();
            for (int index = 0; index < sortedKeys.Count; index++)
            {
                List<IdentityRecord> members;
                if (!byId.TryGetValue(sortedKeys[index], out members) || members == null)
                {
                    continue;
                }

                for (int memberIndex = 0; memberIndex < members.Count; memberIndex++)
                {
                    IdentityRecord record = members[memberIndex];
                    if (record == null)
                    {
                        continue;
                    }

                    if (record.Guid == guid)
                    {
                        found.Add(record);
                        if (maxResults > 0 && found.Count >= maxResults)
                        {
                            return found;
                        }
                    }
                }
            }
            return found;
        }

        /// <summary>
        /// Filters by (guid, sourceKey, assetType) before enforcing <paramref name="maxResults"/>,
        /// so unrelated sources sharing the same GUID never truncate same-source ambiguity checks.
        /// </summary>
        public List<IdentityRecord> FindByGuid(Guid guid, string sourceKey, EAssetType assetType, int maxResults)
        {
            List<IdentityRecord> found = new List<IdentityRecord>();
            if (guid == Guid.Empty || string.IsNullOrEmpty(sourceKey))
            {
                return found;
            }

            for (int index = 0; index < sortedKeys.Count; index++)
            {
                AssetIdKey key = sortedKeys[index];
                if (key.Type != assetType)
                {
                    continue;
                }

                List<IdentityRecord> members;
                if (!byId.TryGetValue(key, out members) || members == null)
                {
                    continue;
                }

                for (int memberIndex = 0; memberIndex < members.Count; memberIndex++)
                {
                    IdentityRecord record = members[memberIndex];
                    if (record == null)
                    {
                        continue;
                    }

                    if (record.Guid == guid
                        && record.Type == assetType
                        && string.Equals(record.SourceKey, sourceKey, StringComparison.Ordinal))
                    {
                        found.Add(record);
                        if (maxResults > 0 && found.Count >= maxResults)
                        {
                            return found;
                        }
                    }
                }
            }
            return found;
        }
    }
}
