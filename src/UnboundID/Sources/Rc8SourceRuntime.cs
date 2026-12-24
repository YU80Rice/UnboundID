using System;
using System.Collections.Generic;
using System.Text;
using UnboundID.Diagnostics;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Sources;

namespace UnboundID.Commands
{
    /// <summary>
    /// Runtime glue around the pure SourceNumberStore: owns the store location (DiagnosticLog
    /// directory), syncs source numbers from the published index, and reloads source-aliases.txt.
    /// Alias loading/saving failures never block source-number sync and vice versa.
    /// </summary>
    internal static class Rc8SourceRuntime
    {
        private static readonly object SyncRoot = new object();
        private static SourceNumberStore store;
        private static bool initialized;
        private static int lastSyncedGeneration = -1;
        private static string lastWarning;
        private static string lastAliasLoadFailure;
        private static string lastAliasErrorSignature;

        internal static void Initialize()
        {
            lock (SyncRoot)
            {
                EnsureInitializedLocked();
            }
        }

        internal static void SyncFromIndex(IdentityIndex index)
        {
            lock (SyncRoot)
            {
                EnsureInitializedLocked();
                if (store == null || index == null) return;
                try
                {
                    SyncLocked(index);
                    LogAliasStateLocked();
                }
                catch (Exception exception)
                {
                    WarnOnce("RC8 source-number sync failed: " + exception.Message);
                }
            }
        }

        /// <summary>
        /// Returns only immutable copies (numbers/aliases) and health flags; the live store never
        /// leaves SyncRoot. All store/alias reads and writes are serialized on SyncRoot.
        /// </summary>
        internal static bool TryGetViews(
            IdentityIndex index,
            out Rc8SourceNumberView numbers,
            out Rc8AliasView aliases,
            out bool storeHealthy,
            out bool storeCorrupted,
            out string error)
        {
            lock (SyncRoot)
            {
                EnsureInitializedLocked();
                storeHealthy = false;
                storeCorrupted = true;
                error = null;
                if (store == null)
                {
                    numbers = new Rc8SourceNumberView { Healthy = false, Corrupted = true, Loaded = false, Error = "source store unavailable" };
                    aliases = new Rc8AliasView { Loaded = false };
                    error = "source store unavailable";
                    return true;
                }
                if (index != null)
                {
                    try
                    {
                        SyncLocked(index);
                    }
                    catch (Exception exception)
                    {
                        error = exception.Message;
                        WarnOnce("RC8 source-number sync failed: " + exception.Message);
                    }
                }
                ReloadAliasesLocked();
                numbers = store.GetSnapshot();
                aliases = store.GetAliasView();
                storeHealthy = store.IsHealthy && !store.IsCorrupted;
                storeCorrupted = store.IsCorrupted;
                if (string.IsNullOrEmpty(error)) error = store.LastError;
                return true;
            }
        }

        /// <summary>Resolves @source under SyncRoot; never hands the live store to the caller.</summary>
        internal static bool TryResolveSelectorLocked(string token, out string sourceKey, out bool ambiguous, out string error)
        {
            lock (SyncRoot)
            {
                EnsureInitializedLocked();
                sourceKey = null;
                ambiguous = false;
                error = null;
                if (store == null)
                {
                    error = "source store unavailable";
                    return false;
                }
                if (store.IsCorrupted || !store.IsHealthy)
                {
                    error = "source-number store is corrupted/unhealthy";
                    return false;
                }
                ReloadAliasesLocked();
                return store.TryResolveSelector(token, out sourceKey, out ambiguous, out error);
            }
        }

        internal static void GetStoreHealth(out bool healthy, out bool corrupted)
        {
            lock (SyncRoot)
            {
                EnsureInitializedLocked();
                if (store == null)
                {
                    healthy = false;
                    corrupted = true;
                    return;
                }
                healthy = store.IsHealthy && !store.IsCorrupted;
                corrupted = store.IsCorrupted;
            }
        }

        private static void ReloadAliasesLocked()
        {
            try
            {
                string aliasError;
                if (!store.TryReloadAliasesIfChanged(out aliasError) && !string.IsNullOrEmpty(aliasError))
                {
                    WarnOnce("RC8 source-alias reload failed (keeping previous snapshot): " + aliasError);
                }
            }
            catch (Exception exception)
            {
                WarnOnce("RC8 source-alias reload failed (keeping previous snapshot): " + exception.Message);
            }
            LogAliasStateLocked();
        }

        /// <summary>
        /// Logs source-aliases.txt failures once per distinct failure/error set (initial load, sync,
        /// or hot reload). Valid lines stay active; invalid/ambiguous lines are skipped by the parser
        /// and no template is created and no user file is modified.
        /// </summary>
        private static void LogAliasStateLocked()
        {
            if (store == null) return;
            string loadFailure = store.LastAliasLoadError ?? string.Empty;
            if (!string.Equals(loadFailure, lastAliasLoadFailure ?? string.Empty, StringComparison.Ordinal))
            {
                lastAliasLoadFailure = loadFailure;
                if (loadFailure.Length > 0)
                {
                    UnboundIDPlugin.SafeLogWarning("RC8 source-aliases.txt read failed (existing snapshot kept; valid lines remain active; file not modified): " + loadFailure);
                }
            }

            StringBuilder signatureBuilder = new StringBuilder();
            IReadOnlyList<string> errors = store.AliasErrors;
            if (errors != null)
            {
                for (int index = 0; index < errors.Count; index++)
                {
                    string item = errors[index];
                    if (string.IsNullOrEmpty(item)) continue;
                    if (signatureBuilder.Length > 0) signatureBuilder.Append(" | ");
                    signatureBuilder.Append(item);
                }
            }
            string signature = signatureBuilder.ToString();
            if (!string.Equals(signature, lastAliasErrorSignature ?? string.Empty, StringComparison.Ordinal))
            {
                lastAliasErrorSignature = signature;
                if (signature.Length > 0)
                {
                    UnboundIDPlugin.SafeLogWarning("RC8 source-aliases.txt has invalid or ambiguous line(s); valid lines remain active and the user file was not modified; please fix or remove these lines: " + signature);
                }
            }
        }

        private static void EnsureInitializedLocked()
        {
            if (initialized) return;
            initialized = true;
            try
            {
                SourceNumberStore created = new SourceNumberStore();
                created.Load(DiagnosticLog.GetDirectory());
                store = created;
                if (!created.IsHealthy)
                {
                    WarnOnce("RC8 source-number store degraded (" + created.LoadStatus + "): " + created.LastError);
                }
                // Log source-aliases.txt parse/ambiguity/read failures once (not per command); valid
                // lines remain active and the user's file is never modified or created.
                LogAliasStateLocked();
            }
            catch (Exception exception)
            {
                SourceNumberStore empty = new SourceNumberStore();
                try { empty.Load(string.Empty); } catch (Exception) { }
                store = empty;
                WarnOnce("RC8 source-number store initialization failed: " + exception.Message);
            }
        }

        private static void SyncLocked(IdentityIndex index)
        {
            if (store == null || index == null) return;
            if (store.IsCorrupted || !store.IsHealthy)
            {
                // Still reload aliases; never write over a corrupted source-number store.
                return;
            }
            int generation = RuntimeIndexRegistry.Generation;
            if (generation == lastSyncedGeneration) return;

            SortedSet<string> sourceKeys = new SortedSet<string>(StringComparer.Ordinal);
            Dictionary<string, string> hints = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<AssetIdKey, List<IdentityRecord>> entry in index.EntriesInOrder())
            {
                List<IdentityRecord> members = entry.Value;
                if (members == null) continue;
                for (int indexMember = 0; indexMember < members.Count; indexMember++)
                {
                    IdentityRecord record = members[indexMember];
                    if (record == null || string.IsNullOrEmpty(record.SourceKey)) continue;
                    if (!SourceNumberStore.IsEligibleSourceKey(record.SourceKey)) continue;
                    sourceKeys.Add(record.SourceKey);
                    string hint = !string.IsNullOrEmpty(record.OriginDisplayName) ? record.OriginDisplayName : record.OriginName;
                    if (!string.IsNullOrEmpty(hint))
                    {
                        string old;
                        if (!hints.TryGetValue(record.SourceKey, out old) || string.IsNullOrEmpty(old)) hints[record.SourceKey] = hint;
                    }
                }
            }

            int added;
            string error;
            bool ok = store.SyncWithHints(sourceKeys, hints, out added, out error);
            if (!ok)
            {
                // Leave the generation unsynced so a later command retries; old numbers remain valid.
                if (!string.IsNullOrEmpty(error)) WarnOnce("RC8 source-number sync failed (existing numbers kept): " + error);
            }
            else
            {
                lastSyncedGeneration = generation;
                if (added > 0)
                {
                    UnboundIDPlugin.SafeLog("RC8 source-number registry registered " + added + " new source(s); total=" + store.NextNumber.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }
        }

        private static void WarnOnce(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            if (string.Equals(lastWarning, message, StringComparison.Ordinal)) return;
            lastWarning = message;
            UnboundIDPlugin.SafeLogWarning(message);
        }
    }
}
