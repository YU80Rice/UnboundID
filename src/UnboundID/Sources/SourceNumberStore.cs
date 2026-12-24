using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnboundID.Commands;

namespace UnboundID.Sources
{
    internal enum Rc8SourceLoadStatus
    {
        Ok = 0,
        FileNotFound = 1,
        Corrupted = 2,
        IoError = 3
    }

    /// <summary>Pure parser/validator for administrator source-aliases.txt.</summary>
    internal sealed class Rc8AliasTable
    {
        internal readonly Dictionary<string, List<string>> Entries = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        internal readonly List<string> Errors = new List<string>();

        internal static bool TryParseConfig(string text, out Rc8AliasTable table, out List<string> errors)
        {
            table = new Rc8AliasTable();
            errors = table.Errors;
            if (text == null)
            {
                return true;
            }

            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
            {
                string raw = lines[lineIndex];
                if (raw == null) continue;
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;

                int equals = line.IndexOf('=');
                if (equals <= 0 || equals == line.Length - 1)
                {
                    errors.Add("line " + (lineIndex + 1).ToString(CultureInfo.InvariantCulture) + ": expected alias=sourceKey");
                    continue;
                }

                string alias = line.Substring(0, equals).Trim();
                string sourceKey = line.Substring(equals + 1).Trim();
                string reason;
                if (!IsValidAliasToken(alias, out reason))
                {
                    errors.Add("line " + (lineIndex + 1).ToString(CultureInfo.InvariantCulture) + ": invalid alias '" + alias + "' (" + reason + ")");
                    continue;
                }
                if (!SourceNumberStore.IsEligibleSourceKey(sourceKey))
                {
                    errors.Add("line " + (lineIndex + 1).ToString(CultureInfo.InvariantCulture) + ": invalid/empty source key");
                    continue;
                }

                List<string> list;
                if (!table.Entries.TryGetValue(alias, out list))
                {
                    list = new List<string>();
                    table.Entries[alias] = list;
                }
                if (!list.Contains(sourceKey)) list.Add(sourceKey);
                if (list.Count > 1)
                {
                    errors.Add("line " + (lineIndex + 1).ToString(CultureInfo.InvariantCulture) + ": ambiguous alias '" + alias + "' maps to multiple sources");
                }
            }
            return errors.Count == 0;
        }

        internal bool Resolve(string alias, out List<string> sources)
        {
            bool ambiguous;
            return Resolve(alias, out sources, out ambiguous);
        }

        internal bool Resolve(string alias, out List<string> sources, out bool ambiguous)
        {
            sources = null;
            ambiguous = false;
            if (string.IsNullOrEmpty(alias)) return false;
            List<string> found;
            if (!Entries.TryGetValue(alias.Trim(), out found) || found == null || found.Count == 0) return false;
            sources = new List<string>(found);
            if (sources.Count > 1) ambiguous = true;
            return true;
        }

        internal static bool IsValidAliasToken(string token, out string reason)
        {
            reason = null;
            if (string.IsNullOrEmpty(token))
            {
                reason = "empty";
                return false;
            }
            string trimmed = token.Trim();
            if (!string.Equals(trimmed, token, StringComparison.Ordinal))
            {
                reason = "surrounding whitespace";
                return false;
            }

            int codePoints = 0;
            bool allAsciiDigits = true;
            for (int index = 0; index < token.Length; index++)
            {
                char ch = token[index];
                if (char.IsHighSurrogate(ch))
                {
                    if (index + 1 >= token.Length || !char.IsLowSurrogate(token[index + 1]))
                    {
                        reason = "invalid surrogate";
                        return false;
                    }
                    codePoints++;
                    allAsciiDigits = false;
                    index++;
                    continue;
                }
                if (char.IsLowSurrogate(ch))
                {
                    reason = "invalid surrogate";
                    return false;
                }
                codePoints++;
                if (char.IsWhiteSpace(ch) || char.IsControl(ch)) { reason = "whitespace/control"; return false; }
                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(ch);
                if (category == UnicodeCategory.Format || category == UnicodeCategory.Control || category == UnicodeCategory.Surrogate)
                {
                    reason = "format/control character";
                    return false;
                }
                if (ch == '@' || ch == '\uFF20' || ch == '/' || ch == '\uFF0F' || ch == '=' || ch == '#' || ch == '.' || ch == '\uFF0E')
                {
                    reason = "reserved/syntax character";
                    return false;
                }
                if (ch >= '0' && ch <= '9')
                {
                    continue;
                }
                allAsciiDigits = false;
                bool asciiLetter = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z');
                bool allowedAsciiPunct = ch == '_' || ch == '-';
                bool nonAsciiLetter = ch > 127 && char.IsLetter(ch);
                if (!asciiLetter && !allowedAsciiPunct && !nonAsciiLetter)
                {
                    reason = "character not allowed";
                    return false;
                }
            }
            if (codePoints < 1 || codePoints > 24) { reason = "length must be 1..24"; return false; }
            if (allAsciiDigits) { reason = "pure digits are reserved for source/workshop numbers"; return false; }
            if (string.Equals(token, "0", StringComparison.Ordinal)) { reason = "0 is reserved"; return false; }
            return true;
        }
    }

    internal sealed class Rc8SourceRecord
    {
        internal int Number;
        internal string SourceKey;
        internal string DisplayHint;
    }

    /// <summary>
    /// Pure source-number registry / alias persistence (blueprint F, M3). The runtime passes the data
    /// directory (DiagnosticLog.GetDirectory()); this class uses only System.IO/System.Text so it can
    /// be compiled directly into the offline harness. No BepInEx/Unity/SDG dependency.
    /// </summary>
    internal sealed class SourceNumberStore
    {
        internal const string FileHeader = "# UNBOUNDID-SOURCES v1";
        internal const string SourceFileName = "source-numbers.dat";
        internal const string AliasFileName = "source-aliases.txt";
        private const string OriginUnknown = "origin:unknown";

        private readonly Dictionary<string, int> bySource = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<int, string> byNumber = new Dictionary<int, string>();
        private readonly Dictionary<string, string> displayHints = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Rc8AliasTable aliasTable = new Rc8AliasTable();
        private string aliasFileText = null;
        private DateTime aliasLastWriteUtc = DateTime.MinValue;
        private long aliasLastLength = -1;
        private bool aliasFileExisted;
        private bool loaded;
        private bool healthy;
        private bool corrupted;
        private Rc8SourceLoadStatus loadStatus = Rc8SourceLoadStatus.FileNotFound;
        private string lastError;
        private string lastSaveError;
        private int nextNumber = 1;

        internal string DataDirectory { get; private set; }
        internal string NumbersPath { get; private set; }
        internal string AliasesPath { get; private set; }
        internal string BackupPath { get { return NumbersPath == null ? null : NumbersPath + ".bak"; } }
        internal Rc8SourceLoadStatus LoadStatus { get { return loadStatus; } }
        internal bool IsHealthy { get { return healthy && !corrupted; } }
        internal bool IsCorrupted { get { return corrupted; } }
        internal bool IsLoaded { get { return loaded; } }
        internal string LastError { get { return lastError; } }
        internal string LastSaveError { get { return lastSaveError; } }
        internal string LastAliasLoadError { get; private set; }
        internal int NextNumber { get { return nextNumber; } }
        internal Rc8AliasTable AliasTable { get { return aliasTable; } }
        internal IReadOnlyList<string> AliasErrors { get { return aliasTable.Errors; } }

        internal SourceNumberStore()
        {
        }

        internal Rc8SourceLoadStatus Load(string dataDir)
        {
            DataDirectory = dataDir;
            NumbersPath = string.IsNullOrEmpty(dataDir) ? null : Path.Combine(dataDir, SourceFileName);
            AliasesPath = string.IsNullOrEmpty(dataDir) ? null : Path.Combine(dataDir, AliasFileName);
            bySource.Clear();
            byNumber.Clear();
            displayHints.Clear();
            loaded = true;
            corrupted = false;
            healthy = false;
            lastError = null;
            lastSaveError = null;
            nextNumber = 1;
            aliasLastWriteUtc = DateTime.MinValue;
            aliasLastLength = -1;
            aliasFileExisted = false;
            aliasFileText = null;
            LastAliasLoadError = null;
            ResetAliasTable();

            if (string.IsNullOrEmpty(dataDir))
            {
                loadStatus = Rc8SourceLoadStatus.IoError;
                lastError = "data directory is empty";
                return loadStatus;
            }

            // Aliases are independent; missing aliases is not an error and never creates a template.
            string aliasError;
            TryLoadAliasesInternal(out aliasError);

            if (!File.Exists(NumbersPath))
            {
                // Finding 2: a missing primary is NOT automatically a fresh store. If a .bak or a
                // *.corrupt-* residue exists, refuse to renumber: keep fail-closed until an
                // administrator restores/repairs the files. Optional backup records are published for
                // /id display only; the store remains Corrupted and refuses Sync/Save/writes.
                bool backupResidual = false;
                bool corruptResidual = false;
                bool enumerationFailed = false;
                string enumerationError = null;
                try
                {
                    backupResidual = File.Exists(BackupPath);
                }
                catch (Exception exception)
                {
                    enumerationFailed = true;
                    enumerationError = exception.Message;
                }
                try
                {
                    if (Directory.Exists(dataDir))
                    {
                        string[] residues = Directory.GetFiles(dataDir, SourceFileName + ".corrupt-*");
                        corruptResidual = residues != null && residues.Length > 0;
                    }
                }
                catch (Exception exception)
                {
                    enumerationFailed = true;
                    enumerationError = exception.Message;
                }

                if (backupResidual || corruptResidual || enumerationFailed)
                {
                    corrupted = true;
                    healthy = false;
                    loadStatus = Rc8SourceLoadStatus.Corrupted;
                    nextNumber = 1;
                    List<Rc8SourceRecord> residualRecords;
                    string residualBackupNote;
                    bool backupReadable = TryLoadBackup(out residualRecords, out residualBackupNote);
                    if (backupReadable) PublishRecords(residualRecords);
                    lastError = "source-numbers.dat is missing but residual state exists ("
                        + (backupResidual ? "source-numbers.dat.bak" : string.Empty)
                        + (backupResidual && corruptResidual ? ", " : string.Empty)
                        + (corruptResidual ? "source-numbers.dat.corrupt-*" : string.Empty)
                        + (enumerationFailed ? " enumeration failed: " + enumerationError : string.Empty)
                        + "); refusing to renumber or allocate new source numbers; administrator must restore/repair and restart"
                        + " / 主文件缺失但存在备份或损坏残留，已拒绝重排/复用来源编号；请管理员修复或恢复后再使用来源编号";
                    if (backupReadable) lastError += "; backup records readable for /id display only: " + residualBackupNote;
                    return loadStatus;
                }

                loadStatus = Rc8SourceLoadStatus.FileNotFound;
                healthy = true;
                corrupted = false;
                nextNumber = 1;
                return loadStatus;
            }

            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(NumbersPath);
            }
            catch (Exception ex)
            {
                loadStatus = Rc8SourceLoadStatus.IoError;
                healthy = false;
                corrupted = true;
                lastError = "read failed: " + ex.Message;
                return loadStatus;
            }

            string parseError;
            List<Rc8SourceRecord> parsed;
            if (TryParseNumbers(bytes, out parsed, out parseError))
            {
                PublishRecords(parsed);
                loadStatus = Rc8SourceLoadStatus.Ok;
                healthy = true;
                corrupted = false;
                lastError = null;
                return loadStatus;
            }

            // Strict corruption handling: isolate primary, then try the fixed .bak. Even when the
            // backup has readable records we stay corrupted/fail-closed until the administrator
            // repairs source-numbers.dat; we never reuse, renumber, or overwrite in this state.
            corrupted = true;
            healthy = false;
            loadStatus = Rc8SourceLoadStatus.Corrupted;
            lastError = parseError;
            string isolated = IsolateCorruptPrimary();
            string backupNote;
            List<Rc8SourceRecord> backupRecords;
            if (TryLoadBackup(out backupRecords, out backupNote))
            {
                PublishRecords(backupRecords);
                lastError = parseError + "; isolated=" + (isolated ?? "failed") + "; backup readable: " + backupNote;
            }
            else
            {
                lastError = parseError + "; isolated=" + (isolated ?? "failed") + "; backup unavailable: " + (backupNote ?? "none");
            }
            return loadStatus;
        }

        internal bool Save(out string error)
        {
            error = null;
            if (corrupted || !healthy)
            {
                error = "source-number store is corrupted/unhealthy";
                lastSaveError = error;
                return false;
            }
            if (NumbersPath == null)
            {
                error = "data directory is not loaded";
                lastSaveError = error;
                return false;
            }
            List<Rc8SourceRecord> records = BuildSortedRecords();
            bool ok = TryPersist(records, out error);
            if (!ok) lastSaveError = error;
            return ok;
        }

        internal bool Sync(IEnumerable<string> sourceKeys, Func<string, string> displayNameLookup, out string error)
        {
            int added;
            return Sync(sourceKeys, displayNameLookup, out added, out error);
        }

        internal bool Sync(IEnumerable<string> sourceKeys, Func<string, string> displayNameLookup, out int added, out string error)
        {
            added = 0;
            error = null;
            if (sourceKeys == null)
            {
                // Let SyncWithHints perform load/health checks and return the same no-op result.
                return SyncWithHints(null, null, out added, out error);
            }
            SortedSet<string> keys = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string key in sourceKeys)
            {
                if (IsEligibleSourceKey(key)) keys.Add(key);
            }
            Dictionary<string, string> hints = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string key in keys)
            {
                string hint = displayNameLookup == null ? null : displayNameLookup(key);
                if (!string.IsNullOrEmpty(hint)) hints[key] = hint;
            }
            return SyncWithHints(keys, hints, out added, out error);
        }

        internal bool SyncWithHints(IEnumerable<string> sourceKeys, IDictionary<string, string> hintMap, out int added, out string error)
        {
            added = 0;
            error = null;
            if (!loaded)
            {
                if (!string.IsNullOrEmpty(DataDirectory)) Load(DataDirectory);
            }
            if (corrupted || !healthy)
            {
                error = "source-number store is corrupted/unhealthy";
                lastSaveError = error;
                return false;
            }
            if (NumbersPath == null)
            {
                error = "data directory is not loaded";
                lastSaveError = error;
                return false;
            }
            if (sourceKeys == null)
            {
                return true;
            }

            SortedSet<string> eligible = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string key in sourceKeys)
            {
                if (IsEligibleSourceKey(key)) eligible.Add(key);
            }

            Dictionary<string, int> newBySource = new Dictionary<string, int>(bySource, StringComparer.Ordinal);
            Dictionary<string, string> newHints = new Dictionary<string, string>(displayHints, StringComparer.Ordinal);
            Dictionary<int, string> newByNumber = new Dictionary<int, string>(byNumber);
            int next = nextNumber < 1 ? 1 : nextNumber;
            List<Rc8SourceRecord> combined = new List<Rc8SourceRecord>();
            foreach (int number in newByNumber.Keys)
            {
                string key;
                if (!newByNumber.TryGetValue(number, out key)) continue;
                string hint;
                displayHints.TryGetValue(key, out hint);
                combined.Add(new Rc8SourceRecord { Number = number, SourceKey = key, DisplayHint = hint ?? string.Empty });
            }
            combined.Sort(delegate(Rc8SourceRecord a, Rc8SourceRecord b) { return a.Number.CompareTo(b.Number); });

            foreach (string key in eligible)
            {
                string hint = null;
                if (hintMap != null) hintMap.TryGetValue(key, out hint);
                bool changed = false;
                if (!newBySource.ContainsKey(key))
                {
                    newBySource[key] = next;
                    newByNumber[next] = key;
                    combined.Add(new Rc8SourceRecord { Number = next, SourceKey = key, DisplayHint = hint ?? string.Empty });
                    next++;
                    added++;
                    changed = true;
                }
                else if (!string.IsNullOrEmpty(hint))
                {
                    string oldHint;
                    displayHints.TryGetValue(key, out oldHint);
                    if (!string.Equals(oldHint ?? string.Empty, hint, StringComparison.Ordinal))
                    {
                        newHints[key] = hint;
                        changed = true;
                        for (int index = 0; index < combined.Count; index++)
                        {
                            if (string.Equals(combined[index].SourceKey, key, StringComparison.Ordinal))
                            {
                                combined[index].DisplayHint = hint;
                                break;
                            }
                        }
                    }
                }
                if (changed && !newHints.ContainsKey(key) && hint != null) newHints[key] = hint;
            }

            combined.Sort(delegate(Rc8SourceRecord a, Rc8SourceRecord b) { return a.Number.CompareTo(b.Number); });
            bool hasChanges = added > 0;
            if (!hasChanges)
            {
                // Detect hint-only changes; never write when nothing changed.
                List<Rc8SourceRecord> oldRecords = BuildSortedRecords();
                if (combined.Count != oldRecords.Count) hasChanges = true;
                else
                {
                    for (int index = 0; index < combined.Count; index++)
                    {
                        if (combined[index].Number != oldRecords[index].Number
                            || !string.Equals(combined[index].SourceKey, oldRecords[index].SourceKey, StringComparison.Ordinal)
                            || !string.Equals(combined[index].DisplayHint ?? string.Empty, oldRecords[index].DisplayHint ?? string.Empty, StringComparison.Ordinal))
                        {
                            hasChanges = true;
                            break;
                        }
                    }
                }
            }
            if (!hasChanges)
            {
                return true;
            }

            // Persist first; publish only after a successful atomic write.
            if (!TryPersist(combined, out error))
            {
                added = 0;
                lastSaveError = error;
                return false;
            }

            bySource.Clear();
            foreach (KeyValuePair<string, int> pair in newBySource) bySource[pair.Key] = pair.Value;
            byNumber.Clear();
            foreach (KeyValuePair<int, string> pair in newByNumber) byNumber[pair.Key] = pair.Value;
            displayHints.Clear();
            foreach (KeyValuePair<string, string> pair in newHints) displayHints[pair.Key] = pair.Value;
            nextNumber = next;
            lastSaveError = null;
            return true;
        }

        internal bool TryGetNumber(string sourceKey, out int number)
        {
            number = 0;
            return !string.IsNullOrEmpty(sourceKey) && bySource.TryGetValue(sourceKey, out number) && number > 0;
        }

        internal bool TryGetSource(int number, out string sourceKey)
        {
            sourceKey = null;
            return number > 0 && byNumber.TryGetValue(number, out sourceKey) && !string.IsNullOrEmpty(sourceKey);
        }

        internal bool TryResolveShort(string token, out string sourceKey, out bool ambiguous)
        {
            sourceKey = null;
            ambiguous = false;
            ulong number;
            if (string.IsNullOrEmpty(token) || !TryParseUnsigned(token, out number) || number == 0 || number > int.MaxValue)
            {
                return false;
            }
            string found;
            if (!byNumber.TryGetValue((int)number, out found)) return false;
            sourceKey = found;
            return true;
        }

        internal bool TryResolveSelector(string token, out string sourceKey, out bool ambiguous, out string error)
        {
            sourceKey = null;
            ambiguous = false;
            error = null;
            if (string.IsNullOrEmpty(token))
            {
                error = "empty source selector";
                return false;
            }
            string trimmed = token.Trim();
            if (trimmed.Length == 0)
            {
                error = "empty source selector";
                return false;
            }
            if (string.Equals(trimmed, "0", StringComparison.Ordinal))
            {
                error = "source 0 is reserved for vanilla";
                return false;
            }

            // Finding 1: numeric selectors are parsed as ulong. Short source numbers only exist in
            // the positive int range; workshop ids are arbitrary unsigned decimal values beyond
            // int.MaxValue and are normalized by numeric value, so leading zeros resolve to the same
            // workshop:<numeric> key. If both a short number and workshop:<numeric> exist, report an
            // explicit ambiguity instead of defaulting.
            ulong numeric;
            if (TryParseUnsigned(trimmed, out numeric))
            {
                if (numeric == 0)
                {
                    error = "source 0 is reserved for vanilla";
                    return false;
                }
                string shortSource = null;
                if (numeric <= int.MaxValue) byNumber.TryGetValue((int)numeric, out shortSource);
                string workshopKey = "workshop:" + numeric.ToString(CultureInfo.InvariantCulture);
                bool workshopMatch = bySource.ContainsKey(workshopKey);
                if (!string.IsNullOrEmpty(shortSource) && workshopMatch)
                {
                    ambiguous = true;
                    error = "numeric selector matches both short number and workshop id";
                    return false;
                }
                if (!string.IsNullOrEmpty(shortSource))
                {
                    sourceKey = shortSource;
                    return true;
                }
                if (workshopMatch)
                {
                    sourceKey = workshopKey;
                    return true;
                }
                error = "unknown source number/workshop id";
                return false;
            }

            // A token made only of ASCII digits that overflows ulong is still numeric syntax; never
            // let it silently fall through to alias resolution.
            if (IsAllAsciiDigits(trimmed))
            {
                error = "numeric source selector is out of range";
                return false;
            }

            Rc8AliasView view = GetAliasView();
            List<string> sources;
            bool aliasAmbiguous;
            if (view.Resolve(trimmed, out sources, out aliasAmbiguous))
            {
                if (aliasAmbiguous || sources.Count > 1)
                {
                    ambiguous = true;
                    error = "ambiguous alias";
                    return false;
                }
                sourceKey = sources[0];
                return true;
            }
            error = "unknown source alias";
            return false;
        }

        internal bool TryLoadAliases(out string error)
        {
            return TryLoadAliasesInternal(out error);
        }

        internal bool TryReloadAliasesIfChanged(out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(AliasesPath))
            {
                return true;
            }
            try
            {
                if (!File.Exists(AliasesPath))
                {
                    if (!aliasFileExisted) return true;
                    aliasFileExisted = false;
                    aliasLastWriteUtc = DateTime.MinValue;
                    aliasLastLength = -1;
                    aliasFileText = null;
                    LastAliasLoadError = null;
                    ResetAliasTable();
                    return true;
                }
                FileInfo info = new FileInfo(AliasesPath);
                if (aliasFileExisted && info.LastWriteTimeUtc == aliasLastWriteUtc && info.Length == aliasLastLength)
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = "alias stat failed: " + ex.Message;
                LastAliasLoadError = error;
                return false;
            }
            return TryLoadAliasesInternal(out error);
        }

        internal Rc8SourceNumberView GetSnapshot()
        {
            Rc8SourceNumberView view = new Rc8SourceNumberView();
            view.Healthy = healthy && !corrupted;
            view.Corrupted = corrupted;
            view.Loaded = loaded;
            view.Error = lastError;
            foreach (KeyValuePair<string, int> pair in bySource) view.BySource[pair.Key] = pair.Value;
            foreach (KeyValuePair<int, string> pair in byNumber) view.ByNumber[pair.Key] = pair.Value;
            foreach (KeyValuePair<string, string> pair in displayHints) view.DisplayNames[pair.Key] = pair.Value;
            return view;
        }

        internal Rc8AliasView GetAliasView()
        {
            Rc8AliasView view = new Rc8AliasView();
            view.Loaded = loaded;
            view.Errors.AddRange(aliasTable.Errors);
            Dictionary<string, List<string>> map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> explicitTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Explicit configuration wins on the same token, including suppressing an automatic alias.
            foreach (KeyValuePair<string, List<string>> pair in aliasTable.Entries)
            {
                string token = pair.Key.Trim().ToLowerInvariant();
                explicitTokens.Add(token);
                List<string> list;
                if (!map.TryGetValue(token, out list))
                {
                    list = new List<string>();
                    map[token] = list;
                }
                for (int index = 0; index < pair.Value.Count; index++)
                {
                    string source = pair.Value[index];
                    if (!list.Contains(source)) list.Add(source);
                }
                if (list.Count > 1) view.AmbiguousTokens.Add(token);
            }

            // Automatic ASCII-safe aliases from current display hints; collisions are ambiguous and
            // never default to the first source.
            foreach (KeyValuePair<string, int> pair in bySource)
            {
                string hint;
                displayHints.TryGetValue(pair.Key, out hint);
                string auto = MakeAutoAlias(hint);
                if (string.IsNullOrEmpty(auto) || explicitTokens.Contains(auto)) continue;
                List<string> list;
                if (!map.TryGetValue(auto, out list))
                {
                    list = new List<string>();
                    map[auto] = list;
                }
                if (!list.Contains(pair.Key)) list.Add(pair.Key);
                if (list.Count > 1) view.AmbiguousTokens.Add(auto);
            }

            foreach (KeyValuePair<string, List<string>> pair in map)
            {
                view.Entries[pair.Key] = new List<string>(pair.Value);
                for (int index = 0; index < pair.Value.Count; index++)
                {
                    string source = pair.Value[index];
                    List<string> sourceAliases;
                    if (!view.BySource.TryGetValue(source, out sourceAliases))
                    {
                        sourceAliases = new List<string>();
                        view.BySource[source] = sourceAliases;
                    }
                    if (!sourceAliases.Contains(pair.Key)) sourceAliases.Add(pair.Key);
                }
            }
            return view;
        }

        internal List<string> GetAliasesForSource(string sourceKey)
        {
            return GetAliasView().GetAliases(sourceKey);
        }

        internal bool IsAliasToken(string token)
        {
            string reason;
            return Rc8AliasTable.IsValidAliasToken(token, out reason);
        }

        internal static bool IsEligibleSourceKey(string sourceKey)
        {
            if (string.IsNullOrEmpty(sourceKey)) return false;
            if (sourceKey.Trim().Length == 0) return false;
            if (string.Equals(sourceKey, OriginUnknown, StringComparison.OrdinalIgnoreCase)) return false;
            if (Rc8CandidatePolicy.IsVanillaSourceKey(sourceKey)) return false;
            return true;
        }

        internal static bool IsVanillaSourceKey(string sourceKey)
        {
            return Rc8CandidatePolicy.IsVanillaSourceKey(sourceKey);
        }

        internal static string MakeAutoAlias(string displayName)
        {
            if (string.IsNullOrEmpty(displayName)) return null;
            string trimmed = displayName.Trim();
            if (trimmed.Length == 0) return null;
            StringBuilder builder = new StringBuilder();
            bool pendingDash = false;
            for (int index = 0; index < trimmed.Length; index++)
            {
                char ch = trimmed[index];
                char lower = char.ToLowerInvariant(ch);
                bool asciiLetter = lower >= 'a' && lower <= 'z';
                bool digit = lower >= '0' && lower <= '9';
                bool dash = lower == '-' || lower == '_' || lower == ' ';
                if (asciiLetter || digit)
                {
                    if (pendingDash && builder.Length > 0) builder.Append('-');
                    pendingDash = false;
                    if (builder.Length == 0 && !asciiLetter) return null;
                    builder.Append(lower);
                }
                else if (dash)
                {
                    if (builder.Length > 0) pendingDash = true;
                }
                else
                {
                    // Non-ASCII display names do not get automatic aliases.
                    return null;
                }
                if (builder.Length > 24) return null;
            }
            if (builder.Length == 0 || builder.Length > 24) return null;
            string result = builder.ToString().Trim('-');
            if (result.Length == 0 || result.Length > 24) return null;
            if (result[0] < 'a' || result[0] > 'z') return null;
            if (IsAllAsciiDigits(result)) return null;
            if (string.Equals(result, "0", StringComparison.Ordinal)) return null;
            string reason;
            if (!Rc8AliasTable.IsValidAliasToken(result, out reason)) return null;
            return result;
        }

        private bool TryLoadAliasesInternal(out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(AliasesPath))
            {
                return true;
            }
            try
            {
                if (!File.Exists(AliasesPath))
                {
                    aliasFileExisted = false;
                    aliasLastWriteUtc = DateTime.MinValue;
                    aliasLastLength = -1;
                    aliasFileText = null;
                    LastAliasLoadError = null;
                    ResetAliasTable();
                    return true;
                }
                FileInfo info = new FileInfo(AliasesPath);
                string text = File.ReadAllText(AliasesPath, new UTF8Encoding(false, true));
                Rc8AliasTable parsed;
                List<string> errors;
                Rc8AliasTable.TryParseConfig(text, out parsed, out errors);
                aliasFileText = text;
                aliasLastWriteUtc = info.LastWriteTimeUtc;
                aliasLastLength = info.Length;
                aliasFileExisted = true;
                aliasTable.Entries.Clear();
                foreach (KeyValuePair<string, List<string>> pair in parsed.Entries) aliasTable.Entries[pair.Key] = new List<string>(pair.Value);
                aliasTable.Errors.Clear();
                aliasTable.Errors.AddRange(errors);
                LastAliasLoadError = null;
                return true;
            }
            catch (Exception ex)
            {
                // Keep the previous alias snapshot on read/lock failure.
                error = "alias load failed: " + ex.Message;
                LastAliasLoadError = error;
                return false;
            }
        }

        private void ResetAliasTable()
        {
            aliasTable.Entries.Clear();
            aliasTable.Errors.Clear();
        }

        private string IsolateCorruptPrimary()
        {
            try
            {
                string suffix = ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ", CultureInfo.InvariantCulture);
                string target = NumbersPath + suffix;
                if (File.Exists(target))
                {
                    target = target + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                }
                File.Move(NumbersPath, target);
                return target;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private bool TryLoadBackup(out List<Rc8SourceRecord> records, out string note)
        {
            records = null;
            note = null;
            if (BackupPath == null || !File.Exists(BackupPath))
            {
                note = "missing .bak";
                return false;
            }
            try
            {
                byte[] bytes = File.ReadAllBytes(BackupPath);
                string parseError;
                if (TryParseNumbers(bytes, out records, out parseError))
                {
                    note = "ok";
                    return true;
                }
                note = parseError;
                return false;
            }
            catch (Exception ex)
            {
                note = ex.Message;
                return false;
            }
        }

        private void PublishRecords(List<Rc8SourceRecord> records)
        {
            bySource.Clear();
            byNumber.Clear();
            displayHints.Clear();
            int max = 0;
            if (records != null)
            {
                for (int index = 0; index < records.Count; index++)
                {
                    Rc8SourceRecord record = records[index];
                    if (record == null) continue;
                    bySource[record.SourceKey] = record.Number;
                    byNumber[record.Number] = record.SourceKey;
                    if (!string.IsNullOrEmpty(record.DisplayHint)) displayHints[record.SourceKey] = record.DisplayHint;
                    if (record.Number > max) max = record.Number;
                }
            }
            nextNumber = max + 1;
        }

        private List<Rc8SourceRecord> BuildSortedRecords()
        {
            List<Rc8SourceRecord> list = new List<Rc8SourceRecord>();
            foreach (KeyValuePair<int, string> pair in byNumber)
            {
                string hint;
                displayHints.TryGetValue(pair.Value, out hint);
                list.Add(new Rc8SourceRecord { Number = pair.Key, SourceKey = pair.Value, DisplayHint = hint ?? string.Empty });
            }
            list.Sort(delegate(Rc8SourceRecord a, Rc8SourceRecord b) { return a.Number.CompareTo(b.Number); });
            return list;
        }

        private static bool TryParseNumbers(byte[] bytes, out List<Rc8SourceRecord> records, out string error)
        {
            records = new List<Rc8SourceRecord>();
            error = null;
            if (bytes == null || bytes.Length == 0)
            {
                error = "empty source-numbers.dat";
                return false;
            }
            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (Exception ex)
            {
                error = "invalid UTF-8: " + ex.Message;
                return false;
            }
            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                error = "unexpected BOM";
                return false;
            }
            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            int lineCount = lines.Length;
            while (lineCount > 0 && lines[lineCount - 1].Length == 0) lineCount--;
            if (lineCount < 1 || !string.Equals(lines[0], FileHeader, StringComparison.Ordinal))
            {
                error = "missing/invalid header";
                return false;
            }
            HashSet<int> numbers = new HashSet<int>();
            HashSet<string> keys = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 1; index < lineCount; index++)
            {
                string line = lines[index];
                if (line.Length == 0)
                {
                    error = "blank line at " + (index + 1).ToString(CultureInfo.InvariantCulture);
                    return false;
                }
                string[] fields = line.Split('\t');
                if (fields.Length != 5 || !string.Equals(fields[0], "S", StringComparison.Ordinal))
                {
                    error = "malformed line " + (index + 1).ToString(CultureInfo.InvariantCulture);
                    return false;
                }
                string payload = fields[0] + "\t" + fields[1] + "\t" + fields[2] + "\t" + fields[3];
                if (!string.Equals(Crc32Hex(payload), fields[4], StringComparison.OrdinalIgnoreCase))
                {
                    error = "CRC mismatch at line " + (index + 1).ToString(CultureInfo.InvariantCulture);
                    return false;
                }
                int number;
                if (!int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out number) || number <= 0)
                {
                    error = "invalid number at line " + (index + 1).ToString(CultureInfo.InvariantCulture);
                    return false;
                }
                string key;
                string hint;
                string unescapeError;
                if (!TryUnescape(fields[2], out key, out unescapeError) || !TryUnescape(fields[3], out hint, out unescapeError))
                {
                    error = "invalid escape at line " + (index + 1).ToString(CultureInfo.InvariantCulture);
                    return false;
                }
                if (!IsEligibleSourceKey(key))
                {
                    error = "invalid/excluded source key at line " + (index + 1).ToString(CultureInfo.InvariantCulture);
                    return false;
                }
                if (!numbers.Add(number) || !keys.Add(key))
                {
                    error = "duplicate number/source at line " + (index + 1).ToString(CultureInfo.InvariantCulture);
                    return false;
                }
                records.Add(new Rc8SourceRecord { Number = number, SourceKey = key, DisplayHint = hint ?? string.Empty });
            }
            return true;
        }

        private bool TryPersist(List<Rc8SourceRecord> records, out string error)
        {
            error = null;
            string tempPath = null;
            try
            {
                string directory = Path.GetDirectoryName(NumbersPath);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }
                StringBuilder builder = new StringBuilder();
                builder.Append(FileHeader).Append('\n');
                if (records != null)
                {
                    for (int index = 0; index < records.Count; index++)
                    {
                        Rc8SourceRecord record = records[index];
                        string payload = "S\t" + record.Number.ToString(CultureInfo.InvariantCulture) + "\t" + Escape(record.SourceKey) + "\t" + Escape(record.DisplayHint ?? string.Empty);
                        builder.Append(payload).Append('\t').Append(Crc32Hex(payload)).Append('\n');
                    }
                }
                byte[] bytes = new UTF8Encoding(false).GetBytes(builder.ToString());
                tempPath = NumbersPath + ".tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllBytes(tempPath, bytes);

                if (File.Exists(NumbersPath))
                {
                    // Blueprint F.1/Finding 8: existing target must use File.Replace with fixed .bak;
                    // failure keeps old file, removes temp, and publishes nothing.
                    File.Replace(tempPath, NumbersPath, BackupPath, true);
                }
                else
                {
                    // Only a missing target uses File.Move. Never delete the old file before a move.
                    File.Move(tempPath, NumbersPath);
                }
                tempPath = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                if (tempPath != null)
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (Exception) { }
                }
                return false;
            }
        }

        private static string Escape(string value)
        {
            if (value == null) return string.Empty;
            StringBuilder builder = new StringBuilder(value.Length);
            for (int index = 0; index < value.Length; index++)
            {
                char ch = value[index];
                if (ch == '\\') builder.Append("\\\\");
                else if (ch == '\t') builder.Append("\\t");
                else if (ch == '\r') builder.Append("\\r");
                else if (ch == '\n') builder.Append("\\n");
                else builder.Append(ch);
            }
            return builder.ToString();
        }

        private static bool TryUnescape(string value, out string decoded, out string error)
        {
            decoded = null;
            error = null;
            if (value == null) { decoded = string.Empty; return true; }
            StringBuilder builder = new StringBuilder(value.Length);
            for (int index = 0; index < value.Length; index++)
            {
                char ch = value[index];
                if (ch != '\\') { builder.Append(ch); continue; }
                if (index + 1 >= value.Length) { error = "dangling backslash"; return false; }
                char next = value[++index];
                if (next == '\\') builder.Append('\\');
                else if (next == 't') builder.Append('\t');
                else if (next == 'r') builder.Append('\r');
                else if (next == 'n') builder.Append('\n');
                else { error = "unknown escape"; return false; }
            }
            decoded = builder.ToString();
            return true;
        }

        private static string Crc32Hex(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
            uint crc = 0xFFFFFFFFu;
            for (int index = 0; index < bytes.Length; index++)
            {
                crc ^= bytes[index];
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((crc & 1u) != 0u) crc = (crc >> 1) ^ 0xEDB88320u;
                    else crc >>= 1;
                }
            }
            crc = crc ^ 0xFFFFFFFFu;
            return crc.ToString("X8", CultureInfo.InvariantCulture);
        }

        private static bool TryParseUnsigned(string token, out ulong value)
        {
            value = 0;
            if (string.IsNullOrEmpty(token)) return false;
            for (int index = 0; index < token.Length; index++)
            {
                char ch = token[index];
                if (ch < '0' || ch > '9') return false;
            }
            return ulong.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        private static bool IsAllAsciiDigits(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int index = 0; index < text.Length; index++)
            {
                char ch = text[index];
                if (ch < '0' || ch > '9') return false;
            }
            return true;
        }
    }
}
