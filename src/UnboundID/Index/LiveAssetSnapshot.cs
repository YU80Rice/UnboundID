using System;
using System.Collections.Generic;
using SDG.Unturned;
using UnboundID.Identity;

namespace UnboundID.Index
{
    /// <summary>
    /// Reference-equality comparer for object-identity lookup of IdentityRecord and Asset instances.
    /// </summary>
    internal sealed class ReferenceEqualityComparer<T> : IEqualityComparer<T> where T : class
    {
        internal static readonly ReferenceEqualityComparer<T> Instance = new ReferenceEqualityComparer<T>();

        public bool Equals(T x, T y)
        {
            return ReferenceEquals(x, y);
        }

        public int GetHashCode(T obj)
        {
            return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }
    }

    /// <summary>
    /// Immutable snapshot mapping IdentityRecord <-> live SDG.Unturned.Asset and Guid -> candidates.
    /// Built atomically before swapping into RuntimeIndexRegistry alongside IdentityIndex.
    /// </summary>
    internal sealed class LiveAssetSnapshot
    {
        internal static readonly LiveAssetSnapshot Empty = new LiveAssetSnapshot();

        private readonly Dictionary<IdentityRecord, Asset> recordToAsset;
        private readonly Dictionary<Asset, IdentityRecord> assetToRecord;
        private readonly Dictionary<Guid, IReadOnlyList<IdentityRecord>> guidToRecords;
        private readonly HashSet<IdentityRecord> hiddenRecords;
        // A response knows its target number but not the dialogue that declared it.
        // Keep ownership tied to this generation, not to the last NPC a player visited.
        private readonly Dictionary<object, string> dialogueSources =
            new Dictionary<object, string>(ReferenceEqualityComparer<object>.Instance);

        private void RememberElements(object[] elements, string source)
        {
            if (elements == null) return;
            foreach (var element in elements)
            {
                if (element == null) continue;
                // Public getters expose the backing arrays; the replacement list fields are internal.
#pragma warning disable 612
                if (element is DialogueElement line)
                {
                    RememberElements(line.conditions, source);
                    RememberElements(line.rewards, source);
                }
                else if (element is VendorElement offer)
                {
                    RememberElements(offer.conditions, source);
                    RememberElements(offer.rewards, source);
                }
#pragma warning restore 612
                string previous;
                dialogueSources[element] = dialogueSources.TryGetValue(element, out previous)
                    && previous != source ? null : source;
            }
        }

        internal bool TryGetDialogueSource(object element, out string source)
        {
            source = null;
            return element != null && dialogueSources.TryGetValue(element, out source)
                && !string.IsNullOrEmpty(source);
        }

        private readonly object mappingInstance;

        internal object MappingInstance
        {
            get { return mappingInstance; }
        }

        private LiveAssetSnapshot()
        {
            recordToAsset = new Dictionary<IdentityRecord, Asset>(ReferenceEqualityComparer<IdentityRecord>.Instance);
            assetToRecord = new Dictionary<Asset, IdentityRecord>(ReferenceEqualityComparer<Asset>.Instance);
            guidToRecords = new Dictionary<Guid, IReadOnlyList<IdentityRecord>>();
            hiddenRecords = new HashSet<IdentityRecord>(ReferenceEqualityComparer<IdentityRecord>.Instance);
            mappingInstance = null;
        }

        private LiveAssetSnapshot(
            Dictionary<IdentityRecord, Asset> recordToAsset,
            Dictionary<Asset, IdentityRecord> assetToRecord,
            Dictionary<Guid, IReadOnlyList<IdentityRecord>> guidToRecords,
            HashSet<IdentityRecord> hiddenRecords,
            object mappingInstance)
        {
            this.recordToAsset = recordToAsset;
            this.assetToRecord = assetToRecord;
            this.guidToRecords = guidToRecords;
            this.hiddenRecords = hiddenRecords;
            foreach (var pair in recordToAsset)
            {
                string source = pair.Key.SourceKey;
                if (pair.Value is IBlueprintOwner owner && owner.GetBlueprints() != null)
                {
                    foreach (var recipe in owner.GetBlueprints())
                    {
                        if (recipe == null) continue;
                        RememberElements(recipe.supplies, source);
                        RememberElements(recipe.outputs, source);
                        if (recipe.TargetItem != null) RememberElements(new object[] { recipe.TargetItem }, source);
                    }
                }
                if (pair.Value is DialogueAsset dialogue)
                {
                    RememberElements(dialogue.responses, source);
                    RememberElements(dialogue.messages, source);
                }
                else if (pair.Value is QuestAsset quest)
                {
                    RememberElements(quest.conditions, source);
                    RememberElements(quest.rewards, source);
                }
                else if (pair.Value is VendorAsset vendor)
                {
                    RememberElements(vendor.buying, source);
                    RememberElements(vendor.selling, source);
                }
            }
            this.mappingInstance = mappingInstance;
        }

        internal int Count
        {
            get { return recordToAsset.Count; }
        }

        internal static LiveAssetSnapshot Build(IDictionary<IdentityRecord, Asset> recordToAsset)
        {
            return Build(recordToAsset, null);
        }

        internal static LiveAssetSnapshot Build(
            IDictionary<IdentityRecord, Asset> recordToAsset,
            AssetMappingObservation mapping)
        {
            if (recordToAsset == null || recordToAsset.Count == 0)
            {
                return Empty;
            }

            Dictionary<IdentityRecord, Asset> r2a = new Dictionary<IdentityRecord, Asset>(
                recordToAsset.Count,
                ReferenceEqualityComparer<IdentityRecord>.Instance);
            Dictionary<Asset, IdentityRecord> a2r = new Dictionary<Asset, IdentityRecord>(
                recordToAsset.Count,
                ReferenceEqualityComparer<Asset>.Instance);
            Dictionary<Guid, List<IdentityRecord>> guidBuckets = new Dictionary<Guid, List<IdentityRecord>>();

            foreach (KeyValuePair<IdentityRecord, Asset> pair in recordToAsset)
            {
                IdentityRecord record = pair.Key;
                Asset asset = pair.Value;
                if (record == null || asset == null)
                {
                    continue;
                }

                r2a[record] = asset;
                if (!a2r.ContainsKey(asset))
                {
                    a2r[asset] = record;
                }

                if (record.Guid != Guid.Empty)
                {
                    List<IdentityRecord> bucket;
                    if (!guidBuckets.TryGetValue(record.Guid, out bucket))
                    {
                        bucket = new List<IdentityRecord>(1);
                        guidBuckets[record.Guid] = bucket;
                    }
                    bucket.Add(record);
                }
            }

            if (r2a.Count == 0)
            {
                return Empty;
            }

            Dictionary<Guid, IReadOnlyList<IdentityRecord>> g2r = new Dictionary<Guid, IReadOnlyList<IdentityRecord>>(guidBuckets.Count);
            foreach (KeyValuePair<Guid, List<IdentityRecord>> bucketPair in guidBuckets)
            {
                g2r[bucketPair.Key] = bucketPair.Value.AsReadOnly();
            }

            HashSet<IdentityRecord> hidden = new HashSet<IdentityRecord>(ReferenceEqualityComparer<IdentityRecord>.Instance);
            object mappingInstance = null;
            bool usableMapping = mapping != null
                && mapping.IsUsable
                && !mapping.IsLoading
                && mapping.Mapping != null
                && mapping.AssetList != null
                && mapping.AssetList.Count > 0;
            if (usableMapping)
            {
                HashSet<Asset> registered = new HashSet<Asset>(ReferenceEqualityComparer<Asset>.Instance);
                for (int i = 0; i < mapping.AssetList.Count; i++)
                {
                    if (mapping.AssetList[i] != null)
                    {
                        registered.Add(mapping.AssetList[i]);
                    }
                }

                foreach (KeyValuePair<IdentityRecord, Asset> pair in r2a)
                {
                    if (!registered.Contains(pair.Value))
                    {
                        hidden.Add(pair.Key);
                    }
                }

                mappingInstance = mapping.Mapping;
            }

            return new LiveAssetSnapshot(r2a, a2r, g2r, hidden, mappingInstance);
        }

        internal bool IsHiddenFromVanillaMapping(IdentityRecord record)
        {
            return record != null && hiddenRecords.Contains(record);
        }

        internal bool TryGetAsset(IdentityRecord record, out Asset asset)
        {
            if (record == null)
            {
                asset = null;
                return false;
            }
            return recordToAsset.TryGetValue(record, out asset);
        }

        internal bool TryGetRecord(Asset asset, out IdentityRecord record)
        {
            if (asset == null)
            {
                record = null;
                return false;
            }
            return assetToRecord.TryGetValue(asset, out record);
        }

        internal bool TryGetSourceKey(Asset asset, out string sourceKey)
        {
            IdentityRecord record;
            if (TryGetRecord(asset, out record) && record != null && !string.IsNullOrEmpty(record.SourceKey))
            {
                sourceKey = record.SourceKey;
                return true;
            }

            sourceKey = null;
            return false;
        }

        internal bool TryGetRecordsByGuid(Guid guid, out IReadOnlyList<IdentityRecord> records)
        {
            if (guid == Guid.Empty)
            {
                records = null;
                return false;
            }
            return guidToRecords.TryGetValue(guid, out records);
        }
    }
}
