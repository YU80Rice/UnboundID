using System;
using System.Collections.Generic;
using System.Globalization;

namespace UnboundID.Commands
{
    internal sealed class Rc8SourceNumberView
    {
        public bool Healthy = true;
        public bool Corrupted;
        public bool Loaded = true;
        public string Error;
        public Dictionary<string, int> BySource = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<int, string> ByNumber = new Dictionary<int, string>();
        public Dictionary<string, string> DisplayNames = new Dictionary<string, string>(StringComparer.Ordinal);

        internal bool TryGetNumber(string sourceKey, out int number)
        {
            number = 0;
            return !string.IsNullOrEmpty(sourceKey) && BySource.TryGetValue(sourceKey, out number) && number > 0;
        }

        internal bool TryGetSource(int number, out string sourceKey)
        {
            sourceKey = null;
            return number > 0 && ByNumber.TryGetValue(number, out sourceKey) && !string.IsNullOrEmpty(sourceKey);
        }

        internal bool ContainsSource(string sourceKey)
        {
            return !string.IsNullOrEmpty(sourceKey) && BySource.ContainsKey(sourceKey);
        }

        internal string GetDisplayHint(string sourceKey)
        {
            string hint;
            if (!string.IsNullOrEmpty(sourceKey) && DisplayNames.TryGetValue(sourceKey, out hint))
            {
                return hint;
            }
            return null;
        }
    }

    internal sealed class Rc8AliasView
    {
        public bool Loaded = true;
        public Dictionary<string, List<string>> Entries = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> AmbiguousTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<string>> BySource = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        public List<string> Errors = new List<string>();

        internal bool Resolve(string alias, out List<string> sources)
        {
            bool ambiguous;
            return Resolve(alias, out sources, out ambiguous);
        }

        internal bool Resolve(string alias, out List<string> sources, out bool ambiguous)
        {
            sources = null;
            ambiguous = false;
            if (string.IsNullOrEmpty(alias))
            {
                return false;
            }

            string key = alias.Trim();
            List<string> found;
            if (!Entries.TryGetValue(key, out found) || found == null || found.Count == 0)
            {
                return false;
            }

            if (found.Count > 1 || AmbiguousTokens.Contains(key))
            {
                ambiguous = true;
                sources = new List<string>(found);
                return true;
            }

            sources = new List<string>(found);
            return true;
        }

        internal List<string> GetAliases(string sourceKey)
        {
            List<string> list;
            if (!string.IsNullOrEmpty(sourceKey) && BySource.TryGetValue(sourceKey, out list) && list != null)
            {
                return new List<string>(list);
            }
            return new List<string>();
        }
    }

    internal sealed class Rc8CandidateSource
    {
        public ushort Id;
        public Guid Guid;
        public string Name;
        public string OriginName;
        public string OriginDisplayName;
        public string SourceKey;
        public bool CurrentMapSource;
        public bool IsPro;
        public bool HasLiveAsset;
        public bool SourceNumberAvailable;
        public bool SourceRegistryHealthy;
        public int SameSourceIdentityCount;
        public int IdentityOrdinal;
        public bool Loaded;
        // Extra stable sort/display inputs (not required by C's minimum DTO list).
        public string RelativePath;
        public string ItemClassName;
    }

    internal sealed class Rc8CandidateView
    {
        public string DisplayName;
        public string SourceDisplayName;
        public int ShortNumber;
        public List<string> Aliases = new List<string>();
        public string SourceSelector;
        public string SelectionCode;
        public string SelectorCommand;
        public bool Star;
        public bool Truncated;
        public bool SameSourceMulti;
        public bool IsPro;
        public bool HasLiveAsset;
        public bool SourceNumberAvailable;
        public bool SourceRegistryHealthy;
        public bool IsGiveable;
        public string UnavailableReason;
        public string LoadStatus;
        // Extra context used by tests/renderers.
        public string SourceKey;
        public Guid Guid;
        public int IdentityOrdinal;
        public int SameSourceIdentityCount;
        public bool IsVanilla;
    }

    internal sealed class Rc8CandidateSet
    {
        public ushort Id;
        public bool StoreCorrupted;
        public bool StoreHealthy = true;
        public string CurrentMapSourceKey;
        public List<Rc8CandidateView> Candidates = new List<Rc8CandidateView>();

        public int Count { get { return Candidates.Count; } }
        public bool HasCurrentMapStar
        {
            get
            {
                for (int index = 0; index < Candidates.Count; index++)
                {
                    if (Candidates[index] != null && Candidates[index].Star) return true;
                }
                return false;
            }
        }
        public bool AllSameSource
        {
            get
            {
                if (Candidates.Count == 0) return false;
                string first = Candidates[0].SourceKey;
                for (int index = 1; index < Candidates.Count; index++)
                {
                    if (!string.Equals(first, Candidates[index].SourceKey, StringComparison.Ordinal)) return false;
                }
                return true;
            }
        }
        public int SourceCount
        {
            get
            {
                HashSet<string> set = new HashSet<string>(StringComparer.Ordinal);
                for (int index = 0; index < Candidates.Count; index++) set.Add(Candidates[index].SourceKey ?? string.Empty);
                return set.Count;
            }
        }
    }

    internal sealed class Rc8IdTableRow
    {
        public int Number;
        public string SourceKey;
        public string SourceDisplayName;
        public string WorkshopId;
        public bool IsVanilla;
        public bool IsCurrentMap;
        public bool Loaded;
        public List<string> Aliases = new List<string>();
    }

    internal sealed class Rc8IdTableData
    {
        public bool StoreCorrupted;
        public bool StoreHealthy = true;
        public List<Rc8IdTableRow> Rows = new List<Rc8IdTableRow>();
    }

    internal static class Rc8CandidatePolicy
    {
        internal const string VanillaSourceKey = "origin:Vanilla Built-in Assets";
        internal const string VanillaSourceDisplayName = "原版（Vanilla 内置资源）";

        internal static bool IsVanillaSourceKey(string sourceKey)
        {
            return !string.IsNullOrEmpty(sourceKey) && string.Equals(sourceKey, VanillaSourceKey, StringComparison.Ordinal);
        }

        internal static Rc8CandidateSet Build(
            IReadOnlyList<Rc8CandidateSource> records,
            string currentMapSourceKey,
            Rc8SourceNumberView numbers,
            Rc8AliasView aliases,
            bool targetPlayerAvailable,
            Rc8TargetMode targetMode,
            string targetSteamId64,
            bool hasQuantity,
            uint quantity)
        {
            Rc8SourceNumberView numberView = numbers ?? new Rc8SourceNumberView();
            Rc8AliasView aliasView = aliases ?? new Rc8AliasView();
            Rc8CandidateSet set = new Rc8CandidateSet();
            set.StoreCorrupted = numberView.Corrupted;
            set.StoreHealthy = numberView.Healthy;
            set.CurrentMapSourceKey = currentMapSourceKey;
            if (records == null || records.Count == 0)
            {
                return set;
            }

            List<Rc8CandidateSource> items = new List<Rc8CandidateSource>();
            int id = 0;
            for (int index = 0; index < records.Count; index++)
            {
                Rc8CandidateSource record = records[index];
                if (record == null) continue;
                if (items.Count == 0) id = record.Id;
                items.Add(record);
            }
            if (items.Count == 0) return set;
            set.Id = (ushort)id;

            // Ordinal is 1-based within all ITEM identities of the same (id, source); unavailable
            // identities are included. Callers normally provide IdentityComparer-based ordinals; if
            // any are missing, compute them with the same stable order.
            Dictionary<string, List<int>> groups = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int index = 0; index < items.Count; index++)
            {
                string sourceKey = items[index].SourceKey ?? string.Empty;
                List<int> members;
                if (!groups.TryGetValue(sourceKey, out members))
                {
                    members = new List<int>();
                    groups[sourceKey] = members;
                }
                members.Add(index);
            }

            int[] ordinals = new int[items.Count];
            int[] counts = new int[items.Count];
            foreach (KeyValuePair<string, List<int>> pair in groups)
            {
                List<int> indices = pair.Value;
                bool allGiven = true;
                HashSet<int> seen = new HashSet<int>();
                for (int index = 0; index < indices.Count; index++)
                {
                    Rc8CandidateSource record = items[indices[index]];
                    if (record.IdentityOrdinal <= 0 || !seen.Add(record.IdentityOrdinal))
                    {
                        allGiven = false;
                        break;
                    }
                }

                if (allGiven)
                {
                    int maxCount = indices.Count;
                    for (int index = 0; index < indices.Count; index++)
                    {
                        Rc8CandidateSource record = items[indices[index]];
                        ordinals[indices[index]] = record.IdentityOrdinal;
                        if (record.SameSourceIdentityCount > maxCount) maxCount = record.SameSourceIdentityCount;
                    }
                    for (int index = 0; index < indices.Count; index++)
                    {
                        int sourceIndex = indices[index];
                        counts[sourceIndex] = items[sourceIndex].SameSourceIdentityCount > 0
                            ? Math.Max(items[sourceIndex].SameSourceIdentityCount, ordinals[sourceIndex])
                            : maxCount;
                    }
                }
                else
                {
                    List<int> sorted = new List<int>(indices);
                    sorted.Sort(delegate(int a, int b) { return CompareSourcesForOrdinal(items[a], items[b], a, b); });
                    for (int position = 0; position < sorted.Count; position++)
                    {
                        ordinals[sorted[position]] = position + 1;
                        counts[sorted[position]] = sorted.Count;
                    }
                }
            }

            // Order: current map source first, then source key/ordinal/stable identity order.
            List<int> order = new List<int>();
            for (int index = 0; index < items.Count; index++) order.Add(index);
            order.Sort(delegate(int a, int b)
            {
                Rc8CandidateSource left = items[a];
                Rc8CandidateSource right = items[b];
                bool leftCurrent = IsCurrent(left, currentMapSourceKey);
                bool rightCurrent = IsCurrent(right, currentMapSourceKey);
                if (leftCurrent != rightCurrent) return leftCurrent ? -1 : 1;
                int comparison = string.CompareOrdinal(left.SourceKey, right.SourceKey);
                if (comparison != 0) return comparison;
                int ordinalComparison = ordinals[a].CompareTo(ordinals[b]);
                if (ordinalComparison != 0) return ordinalComparison;
                return CompareSourcesForOrdinal(left, right, a, b);
            });

            for (int position = 0; position < order.Count; position++)
            {
                int sourceIndex = order[position];
                Rc8CandidateSource record = items[sourceIndex];
                int ordinal = ordinals[sourceIndex];
                int sameSourceCount = counts[sourceIndex];
                bool sameSourceMulti = sameSourceCount > 1;
                bool isVanilla = IsVanillaSourceKey(record.SourceKey);
                bool registryHealthy = numberView.Healthy && !numberView.Corrupted && record.SourceRegistryHealthy;
                int shortNumber = 0;
                bool hasNumber = isVanilla;
                if (!isVanilla)
                {
                    int storedNumber;
                    if (numberView.TryGetNumber(record.SourceKey, out storedNumber) && storedNumber > 0)
                    {
                        shortNumber = storedNumber;
                        hasNumber = true;
                    }
                }
                else
                {
                    shortNumber = 0;
                }

                bool sourceNumberAvailable = record.SourceNumberAvailable && registryHealthy && hasNumber;
                string sourceSelector = null;
                string selectionCode = null;
                if (sourceNumberAvailable)
                {
                    string baseSelector = "@" + shortNumber.ToString(CultureInfo.InvariantCulture);
                    sourceSelector = baseSelector;
                    selectionCode = sameSourceMulti
                        ? baseSelector + "." + ordinal.ToString(CultureInfo.InvariantCulture)
                        : baseSelector;
                }

                string reason = null;
                if (!targetPlayerAvailable)
                {
                    reason = "目标玩家不可用";
                }
                else if (!record.HasLiveAsset)
                {
                    reason = "资产缺失";
                }
                else if (record.IsPro)
                {
                    reason = "Pro 物品不可发放";
                }
                else if (!registryHealthy)
                {
                    reason = numberView.Corrupted ? "来源编号存储损坏" : "来源编号不可用";
                }
                else if (!sourceNumberAvailable)
                {
                    reason = "来源编号未就绪";
                }
                else if (!record.Loaded)
                {
                    reason = "来源未加载";
                }
                else if (targetMode == Rc8TargetMode.Explicit && string.IsNullOrEmpty(targetSteamId64))
                {
                    reason = "目标玩家不可用";
                }

                bool isGiveable = string.IsNullOrEmpty(reason);
                string selectorCommand = null;
                if (isGiveable && selectionCode != null)
                {
                    string targetPrefix = targetMode == Rc8TargetMode.Explicit ? targetSteamId64 + "/" : string.Empty;
                    selectorCommand = "/give " + targetPrefix + record.Id.ToString(CultureInfo.InvariantCulture) + selectionCode
                        + (hasQuantity ? "/" + quantity.ToString(CultureInfo.InvariantCulture) : string.Empty);
                }

                Rc8CandidateView view = new Rc8CandidateView
                {
                    DisplayName = string.IsNullOrEmpty(record.Name) ? "（未命名物品）" : record.Name,
                    SourceDisplayName = ResolveSourceDisplayName(record, isVanilla),
                    ShortNumber = shortNumber,
                    Aliases = aliasView.GetAliases(record.SourceKey),
                    SourceSelector = sourceSelector,
                    SelectionCode = selectionCode,
                    SelectorCommand = selectorCommand,
                    Star = IsCurrent(record, currentMapSourceKey),
                    Truncated = false,
                    SameSourceMulti = sameSourceMulti,
                    IsPro = record.IsPro,
                    HasLiveAsset = record.HasLiveAsset,
                    SourceNumberAvailable = sourceNumberAvailable,
                    SourceRegistryHealthy = registryHealthy,
                    IsGiveable = isGiveable,
                    UnavailableReason = reason,
                    LoadStatus = record.Loaded ? "loaded" : "not-loaded",
                    SourceKey = record.SourceKey,
                    Guid = record.Guid,
                    IdentityOrdinal = ordinal,
                    SameSourceIdentityCount = sameSourceCount,
                    IsVanilla = isVanilla
                };
                set.Candidates.Add(view);
            }

            return set;
        }

        private static bool IsCurrent(Rc8CandidateSource record, string currentMapSourceKey)
        {
            if (!string.IsNullOrEmpty(currentMapSourceKey))
            {
                return string.Equals(record.SourceKey, currentMapSourceKey, StringComparison.Ordinal);
            }
            return record.CurrentMapSource;
        }

        private static string ResolveSourceDisplayName(Rc8CandidateSource record, bool isVanilla)
        {
            if (isVanilla)
            {
                return VanillaSourceDisplayName;
            }
            if (!string.IsNullOrEmpty(record.OriginDisplayName)) return record.OriginDisplayName;
            if (!string.IsNullOrEmpty(record.OriginName)) return record.OriginName;
            string sourceKey = record.SourceKey ?? string.Empty;
            const string workshopPrefix = "workshop:";
            if (sourceKey.StartsWith(workshopPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return "工坊包 " + sourceKey.Substring(workshopPrefix.Length);
            }
            return "本地来源";
        }

        private static int CompareSourcesForOrdinal(Rc8CandidateSource left, Rc8CandidateSource right, int leftIndex, int rightIndex)
        {
            int comparison = string.CompareOrdinal(left.SourceKey, right.SourceKey);
            if (comparison != 0) return comparison;
            comparison = string.CompareOrdinal(left.RelativePath ?? string.Empty, right.RelativePath ?? string.Empty);
            if (comparison != 0) return comparison;
            comparison = left.Guid.CompareTo(right.Guid);
            if (comparison != 0) return comparison;
            comparison = string.CompareOrdinal(left.Name ?? string.Empty, right.Name ?? string.Empty);
            if (comparison != 0) return comparison;
            return leftIndex.CompareTo(rightIndex);
        }
    }
}
