using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Index;
using UnboundID.Identity;

namespace UnboundID.Alias
{
    /// <summary>
    /// Outcome of querying <see cref="SourceAliasTable"/> for an alias.
    /// Per R3/R5, misses and ambiguities never fall back to guessing by numeric ID.
    /// </summary>
    internal enum AliasLookupStatus
    {
        Unknown = 0,
        Hit = 1,
        Ambiguous = 2,
        InvalidInput = 3
    }

    /// <summary>
    /// Result of loading a persisted alias table from disk.
    /// </summary>
    internal enum AliasLoadStatus
    {
        Loaded = 0,
        FileNotFound = 1,
        Partial = 2,
        Corrupted = 3,
        IoError = 4
    }

    /// <summary>
    /// Deterministic lookup result returned by <see cref="SourceAliasTable.Lookup"/>.
    /// </summary>
    internal sealed class AliasLookupResult
    {
        public AliasLookupStatus Status;
        public IdentityRecord CanonicalRecord;
        public readonly List<IdentityRecord> Candidates = new List<IdentityRecord>();
        public string Reason = string.Empty;

        public bool IsHit
        {
            get { return Status == AliasLookupStatus.Hit && CanonicalRecord != null; }
        }
    }

    /// <summary>
    /// Many-to-one source/path alias table mapping historical or relocated (Type, SourceKey, RelativePath)
    /// identities to a canonical primary <see cref="IdentityRecord"/>.
    ///
    /// Seam notes (for B1 / task-11 integration):
    ///   - Expected plugin startup/shutdown seam: <see cref="Plugin"/> loads <see cref="GetDefaultFilePath"/>
    ///     using <c>DiagnosticLog.GetDirectory()</c> on Awake/index build and saves on change/unload.
    ///   - Expected load/decode seam: when <c>ItemSaveCodec</c> / B1 inventory &amp; container load handlers
    ///     fail to match an entry's <c>(SourceKey, RelativePath)</c> in <see cref="IdentityIndex"/>, query
    ///     <see cref="TryResolveLiveRecord"/> before falling back to <see cref="ItemIdentity.PreservedUnresolved"/>.
    /// </summary>
    internal sealed class SourceAliasTable
    {
        public const string DefaultFileName = "aliases.dat";
        private const string FileHeader = "# UNBOUNDID-ALIAS v1";

        private readonly Dictionary<IdentityKey, PrimaryEntry> primaries = new Dictionary<IdentityKey, PrimaryEntry>();
        private readonly Dictionary<IdentityKey, List<IdentityKey>> reverseAliases = new Dictionary<IdentityKey, List<IdentityKey>>();

        public int PrimaryCount
        {
            get { return primaries.Count; }
        }

        public int AliasCount
        {
            get
            {
                int count = 0;
                foreach (PrimaryEntry entry in primaries.Values)
                {
                    count += entry.Aliases.Count;
                }
                return count;
            }
        }

        /// <summary>
        /// Computes the default plugin-owned persistence path under the given plugin data directory.
        /// Expected to be called with <c>DiagnosticLog.GetDirectory()</c> when Plugin hooks are wired in B1.
        /// </summary>
        public static string GetDefaultFilePath(string pluginDataDirectory)
        {
            if (string.IsNullOrWhiteSpace(pluginDataDirectory))
            {
                return DefaultFileName;
            }

            try
            {
                return Path.Combine(pluginDataDirectory, DefaultFileName);
            }
            catch (Exception)
            {
                return DefaultFileName;
            }
        }

        /// <summary>
        /// Registers an alias pointing to a canonical primary <see cref="IdentityRecord"/>.
        /// One primary may have many aliases; duplicate alias registrations are idempotent.
        /// </summary>
        public bool RegisterAlias(IdentityRecord canonicalPrimary, IdentityRecord alias)
        {
            if (canonicalPrimary == null || alias == null)
            {
                return false;
            }

            if (!IsValidRecordKey(canonicalPrimary) || !IsValidRecordKey(alias))
            {
                return false;
            }

            IdentityKey primaryKey = IdentityKey.FromRecord(canonicalPrimary);
            IdentityKey aliasKey = IdentityKey.FromRecord(alias);
            if (primaryKey.Equals(aliasKey))
            {
                return false;
            }

            PrimaryEntry primaryEntry;
            if (!primaries.TryGetValue(primaryKey, out primaryEntry))
            {
                primaryEntry = new PrimaryEntry(CloneRecord(canonicalPrimary));
                primaries[primaryKey] = primaryEntry;
            }

            if (!primaryEntry.AliasKeys.Contains(aliasKey))
            {
                primaryEntry.AliasKeys.Add(aliasKey);
                primaryEntry.Aliases.Add(CloneRecord(alias));
            }

            List<IdentityKey> mappedPrimaries;
            if (!reverseAliases.TryGetValue(aliasKey, out mappedPrimaries))
            {
                mappedPrimaries = new List<IdentityKey>(1);
                reverseAliases[aliasKey] = mappedPrimaries;
            }

            if (!mappedPrimaries.Contains(primaryKey))
            {
                mappedPrimaries.Add(primaryKey);
            }

            return true;
        }

        /// <summary>
        /// Convenience overload reusing canonical <see cref="IdentityRecord"/> fields with explicit alias coordinates.
        /// </summary>
        public bool RegisterAlias(
            IdentityRecord canonicalPrimary,
            string aliasSourceKey,
            string aliasRelativePath,
            string aliasOriginName = null,
            Guid aliasGuid = default(Guid),
            ushort aliasLegacyId = 0)
        {
            if (canonicalPrimary == null)
            {
                return false;
            }

            IdentityRecord alias = new IdentityRecord();
            alias.Type = canonicalPrimary.Type;
            alias.Id = aliasLegacyId != 0 ? aliasLegacyId : canonicalPrimary.Id;
            alias.Guid = aliasGuid;
            alias.Name = canonicalPrimary.Name ?? string.Empty;
            alias.AssetClassName = canonicalPrimary.AssetClassName ?? string.Empty;
            alias.SourceKey = aliasSourceKey ?? string.Empty;
            alias.OriginName = aliasOriginName ?? aliasSourceKey ?? string.Empty;
            alias.RelativePath = NormalizePath(aliasRelativePath);
            alias.SourceMethod = SourceKeyMethod.Unknown;

            return RegisterAlias(canonicalPrimary, alias);
        }

        /// <summary>
        /// Scans <paramref name="index"/> for records sharing identical non-empty <see cref="Guid"/> and
        /// <see cref="EAssetType"/> across distinct (SourceKey, RelativePath) locations and registers
        /// them via <see cref="RegisterAlias(IdentityRecord, IdentityRecord)"/>.
        /// Records with <see cref="Guid.Empty"/> are never guessed or aliased.
        /// Returns the number of newly added alias mappings.
        /// </summary>
        public int RegisterAliasesFromIndex(IdentityIndex index)
        {
            if (index == null)
            {
                return 0;
            }

            ConflictReport report = ConflictDetector.Detect(index);
            if (report == null || report.DuplicateGuids == null || report.DuplicateGuids.Count == 0)
            {
                return 0;
            }

            int addedCount = 0;
            for (int groupIndex = 0; groupIndex < report.DuplicateGuids.Count; groupIndex++)
            {
                GuidConflictGroup guidGroup = report.DuplicateGuids[groupIndex];
                if (guidGroup == null || guidGroup.Guid == Guid.Empty || guidGroup.Members == null || guidGroup.Members.Count < 2)
                {
                    continue;
                }

                Dictionary<EAssetType, List<IdentityRecord>> byType = new Dictionary<EAssetType, List<IdentityRecord>>();
                for (int memberIndex = 0; memberIndex < guidGroup.Members.Count; memberIndex++)
                {
                    IdentityRecord member = guidGroup.Members[memberIndex];
                    if (member == null || member.Guid != guidGroup.Guid || !IsValidRecordKey(member))
                    {
                        continue;
                    }

                    List<IdentityRecord> bucket;
                    if (!byType.TryGetValue(member.Type, out bucket))
                    {
                        bucket = new List<IdentityRecord>();
                        byType[member.Type] = bucket;
                    }
                    bucket.Add(member);
                }

                foreach (KeyValuePair<EAssetType, List<IdentityRecord>> typedGroup in byType)
                {
                    addedCount += RegisterTypedGuidAliasGroup(guidGroup.Guid, typedGroup.Value);
                }
            }

            return addedCount;
        }

        /// <summary>
        /// Production synchronization seam: registers any newly discovered same-GUID aliases from
        /// <paramref name="index"/> and persists the table to <paramref name="filePath"/> whenever
        /// new mappings are added.
        /// </summary>
        public int SyncFromIndexAndSave(IdentityIndex index, string filePath, out bool saved, out string error)
        {
            saved = false;
            error = null;

            int added = RegisterAliasesFromIndex(index);
            if (added <= 0)
            {
                return 0;
            }

            if (string.IsNullOrWhiteSpace(filePath))
            {
                error = "alias persistence path is null or empty";
                return added;
            }

            saved = SaveToFile(filePath, out error);
            return added;
        }

        private int RegisterTypedGuidAliasGroup(Guid groupGuid, List<IdentityRecord> candidates)
        {
            if (candidates == null || candidates.Count < 2)
            {
                return 0;
            }

            Dictionary<IdentityKey, IdentityRecord> uniqueByKey = new Dictionary<IdentityKey, IdentityRecord>();
            for (int i = 0; i < candidates.Count; i++)
            {
                IdentityRecord candidate = candidates[i];
                IdentityKey key = IdentityKey.FromRecord(candidate);
                if (!uniqueByKey.ContainsKey(key))
                {
                    uniqueByKey[key] = candidate;
                }
            }

            if (uniqueByKey.Count < 2)
            {
                return 0;
            }

            List<IdentityRecord> sorted = new List<IdentityRecord>(uniqueByKey.Values);
            sorted.Sort(IdentityComparer.Instance);

            IdentityRecord canonicalPrimary = SelectCanonicalForGuidGroup(groupGuid, sorted);
            if (canonicalPrimary == null)
            {
                return 0;
            }

            IdentityKey canonicalKey = IdentityKey.FromRecord(canonicalPrimary);
            int added = 0;
            for (int i = 0; i < sorted.Count; i++)
            {
                IdentityRecord peer = sorted[i];
                IdentityKey peerKey = IdentityKey.FromRecord(peer);
                if (peerKey.Equals(canonicalKey))
                {
                    continue;
                }

                if (HasAliasMapping(canonicalKey, peerKey))
                {
                    continue;
                }

                if (RegisterAlias(canonicalPrimary, peer))
                {
                    added++;
                }
            }

            return added;
        }

        private IdentityRecord SelectCanonicalForGuidGroup(Guid groupGuid, List<IdentityRecord> sorted)
        {
            for (int i = 0; i < sorted.Count; i++)
            {
                IdentityKey key = IdentityKey.FromRecord(sorted[i]);
                PrimaryEntry existingPrimary;
                if (primaries.TryGetValue(key, out existingPrimary) && existingPrimary.Canonical.Guid == groupGuid)
                {
                    return existingPrimary.Canonical;
                }
            }

            for (int i = 0; i < sorted.Count; i++)
            {
                IdentityKey key = IdentityKey.FromRecord(sorted[i]);
                List<IdentityKey> owners;
                PrimaryEntry ownerPrimary;
                if (reverseAliases.TryGetValue(key, out owners)
                    && owners != null
                    && owners.Count == 1
                    && primaries.TryGetValue(owners[0], out ownerPrimary)
                    && ownerPrimary.Canonical.Guid == groupGuid)
                {
                    return ownerPrimary.Canonical;
                }
            }

            return sorted[0];
        }

        private bool HasAliasMapping(IdentityKey primaryKey, IdentityKey aliasKey)
        {
            PrimaryEntry entry;
            return primaries.TryGetValue(primaryKey, out entry) && entry.AliasKeys.Contains(aliasKey);
        }

        /// <summary>
        /// Returns all aliases attached to the given canonical primary key in registration order.
        /// </summary>
        public IReadOnlyList<IdentityRecord> GetAliases(EAssetType type, string primarySourceKey, string primaryRelativePath)
        {
            IdentityKey key;
            if (!TryMakeKey(type, primarySourceKey, primaryRelativePath, out key))
            {
                return new IdentityRecord[0];
            }

            PrimaryEntry entry;
            if (!primaries.TryGetValue(key, out entry))
            {
                return new IdentityRecord[0];
            }

            List<IdentityRecord> copy = new List<IdentityRecord>(entry.Aliases.Count);
            for (int index = 0; index < entry.Aliases.Count; index++)
            {
                copy.Add(CloneRecord(entry.Aliases[index]));
            }
            return copy;
        }

        /// <summary>
        /// Looks up an alias key. Returns <see cref="AliasLookupStatus.Unknown"/> on miss
        /// and <see cref="AliasLookupStatus.Ambiguous"/> if multiple primaries claim the same alias.
        /// Never guesses by numeric ID.
        /// </summary>
        public AliasLookupResult Lookup(EAssetType type, string aliasSourceKey, string aliasRelativePath)
        {
            AliasLookupResult result = new AliasLookupResult();
            IdentityKey aliasKey;
            if (!TryMakeKey(type, aliasSourceKey, aliasRelativePath, out aliasKey))
            {
                result.Status = AliasLookupStatus.InvalidInput;
                result.Reason = "alias lookup requires non-empty AssetType, SourceKey, and RelativePath";
                return result;
            }

            List<IdentityKey> mappedPrimaries;
            if (!reverseAliases.TryGetValue(aliasKey, out mappedPrimaries) || mappedPrimaries.Count == 0)
            {
                result.Status = AliasLookupStatus.Unknown;
                result.Reason = "no alias mapping exists for " + aliasKey.SourceKey + " :: " + aliasKey.RelativePath;
                return result;
            }

            if (mappedPrimaries.Count == 1)
            {
                PrimaryEntry target;
                if (primaries.TryGetValue(mappedPrimaries[0], out target))
                {
                    IdentityRecord copy = CloneRecord(target.Canonical);
                    result.Status = AliasLookupStatus.Hit;
                    result.CanonicalRecord = copy;
                    result.Candidates.Add(copy);
                    result.Reason = "matched alias " + aliasKey.SourceKey + " :: " + aliasKey.RelativePath
                        + " -> " + copy.IdentityText;
                    return result;
                }
            }

            for (int index = 0; index < mappedPrimaries.Count; index++)
            {
                PrimaryEntry candidate;
                if (primaries.TryGetValue(mappedPrimaries[index], out candidate))
                {
                    result.Candidates.Add(CloneRecord(candidate.Canonical));
                }
            }

            result.Candidates.Sort(IdentityComparer.Instance);
            result.Status = AliasLookupStatus.Ambiguous;
            result.Reason = "alias " + aliasKey.SourceKey + " :: " + aliasKey.RelativePath
                + " maps to " + result.Candidates.Count + " distinct primary identities; refusing to guess";
            return result;
        }

        /// <summary>
        /// Convenience lookup seam accepting an existing <see cref="ItemIdentity"/> from <c>ItemIdentityTable</c>
        /// or <c>ItemSaveCodec</c> decode results.
        /// </summary>
        public AliasLookupResult Lookup(ItemIdentity unresolvedIdentity)
        {
            if (unresolvedIdentity == null)
            {
                AliasLookupResult invalid = new AliasLookupResult();
                invalid.Status = AliasLookupStatus.InvalidInput;
                invalid.Reason = "identity is null";
                return invalid;
            }

            EAssetType type = unresolvedIdentity.Key.Type == EAssetType.NONE
                ? EAssetType.ITEM
                : unresolvedIdentity.Key.Type;
            return Lookup(type, unresolvedIdentity.SourceKey, unresolvedIdentity.RelativePath);
        }

        /// <summary>
        /// Resolves an alias to its canonical primary key and then verifies whether that canonical record
        /// is currently loaded in <paramref name="index"/>. Never falls back to bare numeric ID matching.
        /// </summary>
        public bool TryResolveLiveRecord(
            IdentityIndex index,
            EAssetType type,
            string aliasSourceKey,
            string aliasRelativePath,
            out IdentityRecord liveRecord,
            out AliasLookupResult aliasResult)
        {
            liveRecord = null;
            aliasResult = Lookup(type, aliasSourceKey, aliasRelativePath);
            if (index == null)
            {
                return false;
            }

            if (aliasResult.IsHit)
            {
                IdentityRecord canonical = aliasResult.CanonicalRecord;
                List<IdentityRecord> exactMatches = FindExactPrimaryInIndex(index, canonical);
                if (exactMatches.Count == 1)
                {
                    liveRecord = exactMatches[0];
                    return true;
                }

                if (exactMatches.Count > 1 && canonical.Guid != Guid.Empty)
                {
                    List<IdentityRecord> guidMatches = new List<IdentityRecord>();
                    for (int i = 0; i < exactMatches.Count; i++)
                    {
                        if (exactMatches[i].Guid == canonical.Guid)
                        {
                            guidMatches.Add(exactMatches[i]);
                        }
                    }

                    if (guidMatches.Count == 1)
                    {
                        liveRecord = guidMatches[0];
                        return true;
                    }
                }

                if (canonical.Guid != Guid.Empty)
                {
                    List<IdentityRecord> byGuid = index.FindByGuid(canonical.Guid, canonical.SourceKey, canonical.Type, 2);
                    if (byGuid.Count == 1)
                    {
                        liveRecord = byGuid[0];
                        return true;
                    }
                }

                // If canonical was retired and another GUID-verified alias peer stays loaded, resolve uniquely without guessing.
                PrimaryEntry canonicalEntry;
                if (canonical.Guid != Guid.Empty
                    && primaries.TryGetValue(IdentityKey.FromRecord(canonical), out canonicalEntry)
                    && TryResolveUniqueGuidPeerInIndex(index, canonicalEntry, aliasSourceKey, aliasRelativePath, out liveRecord))
                {
                    return true;
                }

                return false;
            }

            // Symmetric lookup: when saved item recorded the canonical location (now uninstalled) while a GUID-verified alias stays loaded.
            IdentityKey queryKey;
            PrimaryEntry selfPrimary;
            IdentityRecord peerMatch;
            if (aliasResult.Status == AliasLookupStatus.Unknown
                && TryMakeKey(type, aliasSourceKey, aliasRelativePath, out queryKey)
                && primaries.TryGetValue(queryKey, out selfPrimary)
                && selfPrimary.Canonical.Guid != Guid.Empty
                && TryResolveUniqueGuidPeerInIndex(index, selfPrimary, aliasSourceKey, aliasRelativePath, out peerMatch))
            {
                IdentityRecord copy = CloneRecord(peerMatch);
                aliasResult.Status = AliasLookupStatus.Hit;
                aliasResult.CanonicalRecord = copy;
                aliasResult.Candidates.Clear();
                aliasResult.Candidates.Add(copy);
                aliasResult.Reason = "matched canonical primary via live GUID peer " + copy.IdentityText;
                liveRecord = peerMatch;
                return true;
            }

            return false;
        }

        private static bool TryResolveUniqueGuidPeerInIndex(
            IdentityIndex index,
            PrimaryEntry groupEntry,
            string queriedSourceKey,
            string queriedRelativePath,
            out IdentityRecord uniqueLivePeer)
        {
            uniqueLivePeer = null;
            if (index == null || groupEntry == null || groupEntry.Canonical.Guid == Guid.Empty)
            {
                return false;
            }

            Guid requiredGuid = groupEntry.Canonical.Guid;
            string normalizedQueriedPath = NormalizePath(queriedRelativePath);
            List<IdentityRecord> livePeers = new List<IdentityRecord>();

            for (int i = 0; i < groupEntry.Aliases.Count; i++)
            {
                IdentityRecord alias = groupEntry.Aliases[i];
                if (alias == null || alias.Guid != requiredGuid)
                {
                    continue;
                }

                if (string.Equals(alias.SourceKey, queriedSourceKey, StringComparison.Ordinal)
                    && string.Equals(NormalizePath(alias.RelativePath), normalizedQueriedPath, StringComparison.Ordinal))
                {
                    continue;
                }

                List<IdentityRecord> matches = FindExactPrimaryInIndex(index, alias);
                for (int m = 0; m < matches.Count; m++)
                {
                    if (matches[m].Guid == requiredGuid)
                    {
                        livePeers.Add(matches[m]);
                    }
                }
            }

            if (livePeers.Count == 1)
            {
                uniqueLivePeer = livePeers[0];
                return true;
            }

            return false;
        }

        /// <summary>
        /// Persists the alias table to a plugin-owned data file using escaped UTF-8 records with per-line CRC32.
        /// Fails safely without throwing on invalid paths or I/O errors.
        /// </summary>
        public bool SaveToFile(string filePath, out string error)
        {
            error = null;
            if (!IsValidFilePath(filePath, out error))
            {
                UnboundIDPlugin.SafeLogWarning("SourceAliasTable.SaveToFile rejected invalid path: " + error);
                return false;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(filePath);
            }
            catch (Exception exception)
            {
                error = "invalid alias table path: " + exception.Message;
                UnboundIDPlugin.SafeLogWarning("SourceAliasTable.SaveToFile failed: " + error);
                return false;
            }

            string tempPath = fullPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                string directory = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                StringBuilder builder = new StringBuilder();
                builder.Append(FileHeader).Append('\n');

                List<IdentityKey> sortedPrimaries = new List<IdentityKey>(primaries.Keys);
                sortedPrimaries.Sort(IdentityKey.Compare);

                for (int pIndex = 0; pIndex < sortedPrimaries.Count; pIndex++)
                {
                    PrimaryEntry entry = primaries[sortedPrimaries[pIndex]];
                    string primaryPayload = FormatPrimaryLine(entry.Canonical);
                    builder.Append(primaryPayload).Append('\t').Append(ComputeLineCrcHex(primaryPayload)).Append('\n');

                    List<IdentityRecord> sortedAliases = new List<IdentityRecord>(entry.Aliases);
                    sortedAliases.Sort(IdentityComparer.Instance);
                    for (int aIndex = 0; aIndex < sortedAliases.Count; aIndex++)
                    {
                        string aliasPayload = FormatAliasLine(entry.Canonical, sortedAliases[aIndex]);
                        builder.Append(aliasPayload).Append('\t').Append(ComputeLineCrcHex(aliasPayload)).Append('\n');
                    }
                }

                byte[] bytes = new UTF8Encoding(false).GetBytes(builder.ToString());
                File.WriteAllBytes(tempPath, bytes);
                if (File.Exists(fullPath))
                {
                    File.Replace(tempPath, fullPath, null, true);
                }
                else
                {
                    File.Move(tempPath, fullPath);
                }

                return true;
            }
            catch (Exception exception)
            {
                error = "failed to write alias table '" + fullPath + "': " + exception.Message;
                UnboundIDPlugin.SafeLogWarning("SourceAliasTable.SaveToFile failed: " + error);
                TryDeleteQuietly(tempPath);
                return false;
            }
        }

        /// <summary>
        /// Loads an alias table from disk. Missing or corrupted files never throw or block the main plugin flow:
        /// missing files return an empty table with <see cref="AliasLoadStatus.FileNotFound"/>, and corrupted
        /// lines/files log a warning and return either partial valid entries or an empty table.
        /// </summary>
        public static SourceAliasTable LoadFromFile(string filePath, out AliasLoadStatus status, out string error)
        {
            SourceAliasTable table = new SourceAliasTable();
            error = null;

            if (!IsValidFilePath(filePath, out error))
            {
                status = AliasLoadStatus.IoError;
                UnboundIDPlugin.SafeLogWarning("SourceAliasTable.LoadFromFile rejected invalid path: " + error);
                return table;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(filePath);
            }
            catch (Exception exception)
            {
                status = AliasLoadStatus.IoError;
                error = "invalid alias table path: " + exception.Message;
                UnboundIDPlugin.SafeLogWarning("SourceAliasTable.LoadFromFile failed: " + error);
                return table;
            }

            if (!File.Exists(fullPath))
            {
                status = AliasLoadStatus.FileNotFound;
                return table;
            }

            string[] lines;
            try
            {
                lines = File.ReadAllLines(fullPath, new UTF8Encoding(false));
            }
            catch (Exception exception)
            {
                status = AliasLoadStatus.IoError;
                error = "failed to read alias table '" + fullPath + "': " + exception.Message;
                UnboundIDPlugin.SafeLogWarning("SourceAliasTable.LoadFromFile failed: " + error);
                return table;
            }

            if (lines.Length == 0 || !string.Equals(lines[0].TrimEnd('\r'), FileHeader, StringComparison.Ordinal))
            {
                status = AliasLoadStatus.Corrupted;
                error = "alias table '" + fullPath + "' is missing expected header '" + FileHeader + "'";
                UnboundIDPlugin.SafeLogWarning("SourceAliasTable.LoadFromFile: " + error);
                return table;
            }

            Dictionary<IdentityKey, IdentityRecord> loadedPrimaries = new Dictionary<IdentityKey, IdentityRecord>();
            int validRecords = 0;
            int badLines = 0;

            for (int lineIndex = 1; lineIndex < lines.Length; lineIndex++)
            {
                string rawLine = lines[lineIndex];
                if (string.IsNullOrEmpty(rawLine))
                {
                    continue;
                }

                string line = rawLine.TrimEnd('\r');
                if (line.Length == 0)
                {
                    continue;
                }

                if (!TryVerifyLineCrc(line, out string payload))
                {
                    badLines++;
                    continue;
                }

                string[] fields = payload.Split('\t');
                if (fields.Length == 0)
                {
                    badLines++;
                    continue;
                }

                if (string.Equals(fields[0], "P", StringComparison.Ordinal))
                {
                    IdentityRecord primary;
                    if (TryParsePrimaryFields(fields, out primary))
                    {
                        IdentityKey pKey = IdentityKey.FromRecord(primary);
                        loadedPrimaries[pKey] = primary;
                        validRecords++;
                    }
                    else
                    {
                        badLines++;
                    }
                }
                else if (string.Equals(fields[0], "A", StringComparison.Ordinal))
                {
                    IdentityKey primaryRefKey;
                    IdentityRecord alias;
                    if (TryParseAliasFields(fields, out primaryRefKey, out alias))
                    {
                        IdentityRecord primary;
                        if (loadedPrimaries.TryGetValue(primaryRefKey, out primary)
                            && table.RegisterAlias(primary, alias))
                        {
                            validRecords++;
                        }
                        else
                        {
                            badLines++;
                        }
                    }
                    else
                    {
                        badLines++;
                    }
                }
                else
                {
                    badLines++;
                }
            }

            if (badLines > 0)
            {
                error = "alias table '" + fullPath + "' skipped " + badLines + " corrupted record(s)";
                UnboundIDPlugin.SafeLogWarning("SourceAliasTable.LoadFromFile: " + error);
                status = validRecords > 0 ? AliasLoadStatus.Partial : AliasLoadStatus.Corrupted;
                return table;
            }

            status = AliasLoadStatus.Loaded;
            return table;
        }

        private static List<IdentityRecord> FindExactPrimaryInIndex(IdentityIndex index, IdentityRecord canonical)
        {
            List<IdentityRecord> matches = new List<IdentityRecord>();
            if (index == null || canonical == null)
            {
                return matches;
            }

            List<IdentityRecord> bucket;
            if (canonical.Id != 0 && index.TryGet(new AssetIdKey(canonical.Type, canonical.Id), out bucket) && bucket != null)
            {
                CollectMatchingPrimary(bucket, canonical, matches);
                if (matches.Count > 0)
                {
                    return matches;
                }
            }

            foreach (KeyValuePair<AssetIdKey, List<IdentityRecord>> entry in index.EntriesInOrder())
            {
                if (entry.Key.Type != canonical.Type)
                {
                    continue;
                }

                CollectMatchingPrimary(entry.Value, canonical, matches);
            }

            return matches;
        }

        private static void CollectMatchingPrimary(List<IdentityRecord> candidates, IdentityRecord canonical, List<IdentityRecord> output)
        {
            if (candidates == null)
            {
                return;
            }

            string targetPath = NormalizePath(canonical.RelativePath);
            for (int index = 0; index < candidates.Count; index++)
            {
                IdentityRecord candidate = candidates[index];
                if (candidate == null)
                {
                    continue;
                }

                if (candidate.Type == canonical.Type
                    && string.Equals(candidate.SourceKey, canonical.SourceKey, StringComparison.Ordinal)
                    && string.Equals(NormalizePath(candidate.RelativePath), targetPath, StringComparison.Ordinal))
                {
                    output.Add(candidate);
                }
            }
        }

        private static bool IsValidRecordKey(IdentityRecord record)
        {
            return record != null
                && record.Type != EAssetType.NONE
                && !string.IsNullOrEmpty(record.SourceKey)
                && !string.IsNullOrEmpty(NormalizePath(record.RelativePath));
        }

        private static bool TryMakeKey(EAssetType type, string sourceKey, string relativePath, out IdentityKey key)
        {
            string normalizedPath = NormalizePath(relativePath);
            if (type == EAssetType.NONE || string.IsNullOrEmpty(sourceKey) || string.IsNullOrEmpty(normalizedPath))
            {
                key = default(IdentityKey);
                return false;
            }

            key = new IdentityKey(type, sourceKey, normalizedPath);
            return true;
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return string.Empty;
            }

            return path.Replace('\\', '/').Trim();
        }

        private static IdentityRecord CloneRecord(IdentityRecord source)
        {
            IdentityRecord copy = new IdentityRecord();
            copy.Type = source.Type;
            copy.Id = source.Id;
            copy.Guid = source.Guid;
            copy.Name = source.Name ?? string.Empty;
            copy.AssetClassName = source.AssetClassName ?? string.Empty;
            copy.SourceKey = source.SourceKey ?? string.Empty;
            copy.OriginName = source.OriginName ?? string.Empty;
            copy.OriginDisplayName = source.OriginDisplayName ?? string.Empty;
            copy.RelativePath = NormalizePath(source.RelativePath);
            copy.SourceMethod = source.SourceMethod;
            return copy;
        }

        private static string FormatPrimaryLine(IdentityRecord primary)
        {
            return string.Join("\t", new string[]
            {
                "P",
                ((int)primary.Type).ToString(CultureInfo.InvariantCulture),
                primary.Id.ToString(CultureInfo.InvariantCulture),
                primary.Guid.ToString("N"),
                ((int)primary.SourceMethod).ToString(CultureInfo.InvariantCulture),
                EscapeField(primary.SourceKey),
                EscapeField(primary.OriginName),
                EscapeField(NormalizePath(primary.RelativePath)),
                EscapeField(primary.Name),
                EscapeField(primary.AssetClassName)
            });
        }

        private static string FormatAliasLine(IdentityRecord primary, IdentityRecord alias)
        {
            return string.Join("\t", new string[]
            {
                "A",
                ((int)primary.Type).ToString(CultureInfo.InvariantCulture),
                EscapeField(primary.SourceKey),
                EscapeField(NormalizePath(primary.RelativePath)),
                ((int)alias.Type).ToString(CultureInfo.InvariantCulture),
                alias.Id.ToString(CultureInfo.InvariantCulture),
                alias.Guid.ToString("N"),
                ((int)alias.SourceMethod).ToString(CultureInfo.InvariantCulture),
                EscapeField(alias.SourceKey),
                EscapeField(alias.OriginName),
                EscapeField(NormalizePath(alias.RelativePath)),
                EscapeField(alias.Name)
            });
        }

        private static bool TryParsePrimaryFields(string[] fields, out IdentityRecord primary)
        {
            primary = null;
            if (fields.Length != 10)
            {
                return false;
            }

            int rawType;
            ushort id;
            Guid guid;
            int rawMethod;
            string sourceKey;
            string originName;
            string relativePath;
            string name;
            string assetClassName;

            if (!int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out rawType)
                || !Enum.IsDefined(typeof(EAssetType), rawType)
                || rawType == (int)EAssetType.NONE
                || !ushort.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out id)
                || !Guid.TryParseExact(fields[3], "N", out guid)
                || !int.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out rawMethod)
                || !Enum.IsDefined(typeof(SourceKeyMethod), rawMethod)
                || !TryUnescapeField(fields[5], out sourceKey)
                || !TryUnescapeField(fields[6], out originName)
                || !TryUnescapeField(fields[7], out relativePath)
                || !TryUnescapeField(fields[8], out name)
                || !TryUnescapeField(fields[9], out assetClassName))
            {
                return false;
            }

            string normalizedPath = NormalizePath(relativePath);
            if (string.IsNullOrEmpty(sourceKey) || string.IsNullOrEmpty(normalizedPath))
            {
                return false;
            }

            primary = new IdentityRecord();
            primary.Type = (EAssetType)rawType;
            primary.Id = id;
            primary.Guid = guid;
            primary.SourceMethod = (SourceKeyMethod)rawMethod;
            primary.SourceKey = sourceKey;
            primary.OriginName = originName;
            primary.RelativePath = normalizedPath;
            primary.Name = name;
            primary.AssetClassName = assetClassName;
            return true;
        }

        private static bool TryParseAliasFields(string[] fields, out IdentityKey primaryKey, out IdentityRecord alias)
        {
            primaryKey = default(IdentityKey);
            alias = null;
            if (fields.Length != 12)
            {
                return false;
            }

            int rawPrimType;
            string primSourceKey;
            string primRelPath;
            int rawAliasType;
            ushort aliasId;
            Guid aliasGuid;
            int rawAliasMethod;
            string aliasSourceKey;
            string aliasOriginName;
            string aliasRelPath;
            string aliasName;

            if (!int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out rawPrimType)
                || !Enum.IsDefined(typeof(EAssetType), rawPrimType)
                || rawPrimType == (int)EAssetType.NONE
                || !TryUnescapeField(fields[2], out primSourceKey)
                || !TryUnescapeField(fields[3], out primRelPath)
                || !int.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out rawAliasType)
                || !Enum.IsDefined(typeof(EAssetType), rawAliasType)
                || rawAliasType == (int)EAssetType.NONE
                || !ushort.TryParse(fields[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out aliasId)
                || !Guid.TryParseExact(fields[6], "N", out aliasGuid)
                || !int.TryParse(fields[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out rawAliasMethod)
                || !Enum.IsDefined(typeof(SourceKeyMethod), rawAliasMethod)
                || !TryUnescapeField(fields[8], out aliasSourceKey)
                || !TryUnescapeField(fields[9], out aliasOriginName)
                || !TryUnescapeField(fields[10], out aliasRelPath)
                || !TryUnescapeField(fields[11], out aliasName))
            {
                return false;
            }

            if (!TryMakeKey((EAssetType)rawPrimType, primSourceKey, primRelPath, out primaryKey))
            {
                return false;
            }

            string normalizedAliasPath = NormalizePath(aliasRelPath);
            if (string.IsNullOrEmpty(aliasSourceKey) || string.IsNullOrEmpty(normalizedAliasPath))
            {
                return false;
            }

            alias = new IdentityRecord();
            alias.Type = (EAssetType)rawAliasType;
            alias.Id = aliasId;
            alias.Guid = aliasGuid;
            alias.SourceMethod = (SourceKeyMethod)rawAliasMethod;
            alias.SourceKey = aliasSourceKey;
            alias.OriginName = aliasOriginName;
            alias.RelativePath = normalizedAliasPath;
            alias.Name = aliasName;
            alias.AssetClassName = string.Empty;
            return true;
        }

        private static string EscapeField(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            StringBuilder sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (ch == '%') sb.Append("%25");
                else if (ch == '\t') sb.Append("%09");
                else if (ch == '\r') sb.Append("%0D");
                else if (ch == '\n') sb.Append("%0A");
                else sb.Append(ch);
            }
            return sb.ToString();
        }

        private static bool TryUnescapeField(string value, out string decoded)
        {
            if (string.IsNullOrEmpty(value))
            {
                decoded = string.Empty;
                return true;
            }

            StringBuilder sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (ch != '%')
                {
                    sb.Append(ch);
                    continue;
                }

                if (i + 2 >= value.Length)
                {
                    decoded = null;
                    return false;
                }

                string hex = value.Substring(i + 1, 2);
                if (string.Equals(hex, "25", StringComparison.OrdinalIgnoreCase)) sb.Append('%');
                else if (string.Equals(hex, "09", StringComparison.OrdinalIgnoreCase)) sb.Append('\t');
                else if (string.Equals(hex, "0D", StringComparison.OrdinalIgnoreCase)) sb.Append('\r');
                else if (string.Equals(hex, "0A", StringComparison.OrdinalIgnoreCase)) sb.Append('\n');
                else
                {
                    decoded = null;
                    return false;
                }
                i += 2;
            }

            decoded = sb.ToString();
            return true;
        }

        private static bool TryVerifyLineCrc(string line, out string payload)
        {
            payload = null;
            int lastTab = line.LastIndexOf('\t');
            if (lastTab <= 0 || lastTab + 1 >= line.Length)
            {
                return false;
            }

            payload = line.Substring(0, lastTab);
            string hex = line.Substring(lastTab + 1);
            if (hex.Length != 8)
            {
                return false;
            }

            uint parsedCrc;
            if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsedCrc))
            {
                return false;
            }

            return parsedCrc == ComputeLineCrc(payload);
        }

        private static string ComputeLineCrcHex(string payload)
        {
            return ComputeLineCrc(payload).ToString("X8", CultureInfo.InvariantCulture);
        }

        private static uint ComputeLineCrc(string payload)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(payload ?? string.Empty);
            uint crc = 0xFFFFFFFFu;
            for (int index = 0; index < bytes.Length; index++)
            {
                crc = Crc32Table[(crc ^ bytes[index]) & 0xFFu] ^ (crc >> 8);
            }
            return crc ^ 0xFFFFFFFFu;
        }

        private static readonly uint[] Crc32Table = BuildCrc32Table();

        private static uint[] BuildCrc32Table()
        {
            uint[] table = new uint[256];
            for (uint index = 0; index < 256; index++)
            {
                uint value = index;
                for (int bit = 0; bit < 8; bit++)
                {
                    value = (value & 1u) != 0u ? (0xEDB88320u ^ (value >> 1)) : (value >> 1);
                }
                table[index] = value;
            }
            return table;
        }

        private static bool IsValidFilePath(string path, out string error)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                error = "file path is null or empty";
                return false;
            }

            char[] invalidChars = Path.GetInvalidPathChars();
            for (int index = 0; index < invalidChars.Length; index++)
            {
                if (path.IndexOf(invalidChars[index]) >= 0)
                {
                    error = "file path contains illegal character";
                    return false;
                }
            }

            error = null;
            return true;
        }

        private static void TryDeleteQuietly(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }

        private struct IdentityKey : IEquatable<IdentityKey>
        {
            internal readonly EAssetType Type;
            internal readonly string SourceKey;
            internal readonly string RelativePath;

            internal IdentityKey(EAssetType type, string sourceKey, string relativePath)
            {
                Type = type;
                SourceKey = sourceKey;
                RelativePath = relativePath;
            }

            internal static IdentityKey FromRecord(IdentityRecord record)
            {
                return new IdentityKey(record.Type, record.SourceKey ?? string.Empty, NormalizePath(record.RelativePath));
            }

            public bool Equals(IdentityKey other)
            {
                return Type == other.Type
                    && string.Equals(SourceKey, other.SourceKey, StringComparison.Ordinal)
                    && string.Equals(RelativePath, other.RelativePath, StringComparison.Ordinal);
            }

            public override bool Equals(object obj)
            {
                return obj is IdentityKey && Equals((IdentityKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = (int)Type;
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(SourceKey ?? string.Empty);
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(RelativePath ?? string.Empty);
                    return hash;
                }
            }

            internal static int Compare(IdentityKey a, IdentityKey b)
            {
                int cmp = ((int)a.Type).CompareTo((int)b.Type);
                if (cmp != 0) return cmp;
                cmp = string.CompareOrdinal(a.SourceKey, b.SourceKey);
                if (cmp != 0) return cmp;
                return string.CompareOrdinal(a.RelativePath, b.RelativePath);
            }
        }

        private sealed class PrimaryEntry
        {
            internal readonly IdentityRecord Canonical;
            internal readonly HashSet<IdentityKey> AliasKeys = new HashSet<IdentityKey>();
            internal readonly List<IdentityRecord> Aliases = new List<IdentityRecord>();

            internal PrimaryEntry(IdentityRecord canonical)
            {
                Canonical = canonical;
            }
        }
    }
}
