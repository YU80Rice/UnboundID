using System;
using System.Collections.Generic;
using SDG.Unturned;
using UnboundID.Identity;

namespace UnboundID.Index
{
    internal sealed class ConflictGroup
    {
        public AssetIdKey Key;
        public List<IdentityRecord> Members = new List<IdentityRecord>();
        public int DistinctSourceCount;
        public int DistinctPathCount;
        public bool SameIdentityRepeated;
    }

    internal sealed class GuidConflictGroup
    {
        public Guid Guid;
        public List<IdentityRecord> Members = new List<IdentityRecord>();
    }

    internal sealed class ConflictReport
    {
        public List<ConflictGroup> CrossSource = new List<ConflictGroup>();
        public List<ConflictGroup> IntraSource = new List<ConflictGroup>();
        public List<GuidConflictGroup> DuplicateGuids = new List<GuidConflictGroup>();
        public int ScannedKeys;
        public int ScannedRecords;

        /// <summary>
        /// D4: records sitting on an EAssetType.NONE key. NONE assets (NPCRewardsAsset,
        /// FoliageResourceInfoAsset, MaterialPaletteAsset, ...) carry no id space, so all of them
        /// collapse onto (NONE,0) and every shared GUID looks like a duplicate. They are excluded
        /// from the conflict classes and counted here instead - never dropped silently.
        /// </summary>
        public int UncategorizedRecordCount;

        public int ConflictedKeyCount
        {
            get { return CrossSource.Count + IntraSource.Count; }
        }
    }

    /// <summary>
    /// Pure classification of an index. No game objects, no Unity, no I/O:
    /// the self test exercises exactly this code path.
    ///   cross-source  = one (type,id) reached from two or more source keys (primary conflict)
    ///   intra-source  = one (type,id) twice inside one source (duplicate inside a package)
    ///   duplicate GUID = several assets sharing one non-empty GUID
    /// Keys whose type is EAssetType.NONE are not conflicts at all: NONE has no id space, so the
    /// whole class collapses onto (NONE,0). They are excluded and counted in UncategorizedRecordCount.
    /// </summary>
    internal static class ConflictDetector
    {
        public static ConflictReport Detect(IdentityIndex index)
        {
            ConflictReport report = new ConflictReport();
            if (index == null)
            {
                return report;
            }

            report.ScannedRecords = index.AssetCount;
            report.ScannedKeys = index.SortedKeys.Count;

            HashSet<string> sources = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> paths = new HashSet<string>(StringComparer.Ordinal);

            foreach (KeyValuePair<AssetIdKey, List<IdentityRecord>> entry in index.EntriesInOrder())
            {
                List<IdentityRecord> members = entry.Value;
                if (members == null || members.Count < 2)
                {
                    continue;
                }

                if (entry.Key.Type == EAssetType.NONE)
                {
                    report.UncategorizedRecordCount += members.Count;
                    continue;
                }

                sources.Clear();
                paths.Clear();
                for (int index2 = 0; index2 < members.Count; index2++)
                {
                    IdentityRecord member = members[index2];
                    sources.Add(member.SourceKey);
                    paths.Add(member.SourceKey + "\u0000" + member.RelativePath);
                }

                ConflictGroup group = new ConflictGroup();
                group.Key = entry.Key;
                group.Members = members;
                group.DistinctSourceCount = sources.Count;
                group.DistinctPathCount = paths.Count;
                group.SameIdentityRepeated = members.Count > group.DistinctPathCount;

                if (sources.Count >= 2)
                {
                    report.CrossSource.Add(group);
                }
                else
                {
                    report.IntraSource.Add(group);
                }
            }

            report.CrossSource.Sort(CompareGroups);
            report.IntraSource.Sort(CompareGroups);
            DetectDuplicateGuids(index, report);
            return report;
        }

        private static int CompareGroups(ConflictGroup a, ConflictGroup b)
        {
            return AssetIdKey.Compare(a.Key, b.Key);
        }

        private static void DetectDuplicateGuids(IdentityIndex index, ConflictReport report)
        {
            Dictionary<Guid, List<IdentityRecord>> byGuid = new Dictionary<Guid, List<IdentityRecord>>();
            foreach (KeyValuePair<AssetIdKey, List<IdentityRecord>> entry in index.EntriesInOrder())
            {
                List<IdentityRecord> members = entry.Value;
                if (entry.Key.Type == EAssetType.NONE)
                {
                    // D4: NONE has no id space; its shared GUIDs are not real duplicate-identity
                    // conflicts. UncategorizedRecordCount already accounts for these records.
                    continue;
                }
                for (int memberIndex = 0; memberIndex < members.Count; memberIndex++)
                {
                    IdentityRecord member = members[memberIndex];
                    if (member.Guid == Guid.Empty)
                    {
                        continue;
                    }

                    List<IdentityRecord> list;
                    if (!byGuid.TryGetValue(member.Guid, out list))
                    {
                        list = new List<IdentityRecord>();
                        byGuid[member.Guid] = list;
                    }
                    list.Add(member);
                }
            }

            foreach (KeyValuePair<Guid, List<IdentityRecord>> entry in byGuid)
            {
                if (entry.Value.Count < 2)
                {
                    continue;
                }

                entry.Value.Sort(IdentityComparer.Instance);
                GuidConflictGroup group = new GuidConflictGroup();
                group.Guid = entry.Key;
                group.Members = entry.Value;
                report.DuplicateGuids.Add(group);
            }

            report.DuplicateGuids.Sort(CompareGuidGroups);
        }

        private static int CompareGuidGroups(GuidConflictGroup a, GuidConflictGroup b)
        {
            return a.Guid.CompareTo(b.Guid);
        }
    }
}
