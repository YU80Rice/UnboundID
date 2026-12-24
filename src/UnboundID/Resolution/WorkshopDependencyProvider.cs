using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using SDG.Unturned;
using UnboundID.Identity;

namespace UnboundID.Resolution
{
    /// <summary>
    /// Result of one asynchronous workshop dependency query. Completed=false means the lookup failed
    /// (Steam unavailable, IO failure, bad result); Completed=true with an empty ChildIds means the
    /// item was queried successfully and declares no dependencies. Never null ChildIds on Completed=true
    /// from the provider's point of view; defensive copies are made by the provider.
    /// </summary>
    internal sealed class WorkshopDependencyQueryOutcome
    {
        internal bool Completed;
        internal ulong[] ChildIds;
        internal string Error;
    }

    /// <summary>
    /// Starts one asynchronous workshop dependency lookup. Production wires this to
    /// SteamUgcDependencySource.TryStartQuery; tests inject a fake. Returns false with a human
    /// readable error when the query cannot be started at all.
    /// </summary>
    internal delegate bool WorkshopDependencyQueryStarter(
        ulong publishedFileId,
        Action<WorkshopDependencyQueryOutcome> completed,
        out string error);

    internal sealed class WorkshopDependencyStats
    {
        public long Lookups { get; set; }
        public long PendingLookups { get; set; }
        public long EmptyLookups { get; set; }
        public long QueryRequests { get; set; }
        public long QueriesCompleted { get; set; }
        public long QueriesFailed { get; set; }
        public long ChildrenSeen { get; set; }
    }

    /// <summary>
    /// Real IDependencyProvider. Maps a source key ("workshop:<id>") to the source keys it declares
    /// as dependencies. Two first-party signals are merged, never guessed:
    ///   1. The current map's LevelInfoConfigData.RequiredWorkshopFileIds (local Config.json metadata,
    ///      available synchronously when the map loads).
    ///   2. Steam Workshop required items, read through an asynchronous UGC query completed by
    ///      SteamUgcDependencySource (children of the published file).
    ///
    /// Fail-closed rules: GetDependencySourceKeys never blocks and never throws. If the query is
    /// pending, failed, unavailable, or returns no children, it returns only whatever declared keys
    /// are already known (usually none). The resolver then keeps Ambiguous and vanilla behaviour
    /// stands. Every request/failure is logged once and exposed through DescribeForStatus().
    /// </summary>
    internal sealed class WorkshopDependencyProvider : IDependencyProvider
    {
        private sealed class Entry
        {
            internal readonly HashSet<string> Keys = new HashSet<string>(StringComparer.Ordinal);
            internal bool Pending;
            internal bool Completed;
            internal string Error;
            internal int Attempts;
            internal long StartedUtcTicks;
        }

        internal static readonly WorkshopDependencyProvider Instance = new WorkshopDependencyProvider();

        private const string WorkshopPrefix = "workshop:";
        private const int MaxQueuedRequests = 64;
        private const int MaxQueryAttempts = 2;

        // A Pending query older than this is failed with CompleteQuery(false, "timeout") inside
        // PumpQueuedRequests so the entry becomes retryable instead of staying pending forever.
        internal const int QueryTimeoutMilliseconds = 60000;

        private static readonly string[] NoKeys = new string[0];

        private readonly object sync = new object();
        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private readonly Queue<string> queued = new Queue<string>();
        private readonly HashSet<string> queuedSet = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Production installs SteamUgcDependencySource.TryStartQuery; tests inject a fake.</summary>
        internal WorkshopDependencyQueryStarter QueryStarter;

        private long lookups;
        private long pendingLookups;
        private long emptyLookups;
        private long queryRequests;
        private long queriesCompleted;
        private long queriesFailed;
        private long childrenSeen;

        public IReadOnlyCollection<string> GetDependencySourceKeys(string sourceKey)
        {
            Interlocked.Increment(ref lookups);
            try
            {
                string key = NormalizeSourceKey(sourceKey);
                if (key == null)
                {
                    Interlocked.Increment(ref emptyLookups);
                    return NoKeys;
                }

                string[] result = null;
                bool pending = false;
                lock (sync)
                {
                    Entry entry;
                    if (!entries.TryGetValue(key, out entry))
                    {
                        entry = GetOrCreateLocked(key);
                        pending = TryEnqueueLocked(key);
                    }
                    else if (entry.Pending)
                    {
                        pending = true;
                    }
                    else if (!entry.Completed && entry.Attempts == 0)
                    {
                        pending = TryEnqueueLocked(key);
                    }

                    if (entry.Keys.Count > 0)
                    {
                        result = new string[entry.Keys.Count];
                        entry.Keys.CopyTo(result);
                    }
                }

                if (pending)
                {
                    Interlocked.Increment(ref pendingLookups);
                }

                if (result == null || result.Length == 0)
                {
                    Interlocked.Increment(ref emptyLookups);
                    return NoKeys;
                }

                return result;
            }
            catch (Exception)
            {
                Interlocked.Increment(ref emptyLookups);
                return NoKeys;
            }
        }

        /// <summary>
        /// Reads the map's local Config.json dependency declaration and starts the Steam UGC query for
        /// the map's own workshop file. Called from the Level.load postfix (main thread) before
        /// Level.onLevelLoaded / first ItemManager.generateItems. Safe to call repeatedly.
        /// </summary>
        internal bool PrefetchMap(LevelInfo levelInfo)
        {
            try
            {
                if (levelInfo == null || !levelInfo.isFromWorkshop || levelInfo.publishedFileId == 0UL)
                {
                    return false;
                }

                string sourceKey = MapSourceKeyResolver.Build(levelInfo);
                if (string.IsNullOrEmpty(sourceKey))
                {
                    return false;
                }

                int declared = NoteDeclaredDependencies(
                    sourceKey,
                    levelInfo.configData != null ? levelInfo.configData.RequiredWorkshopFileIds : null);
                bool requested = RequestDependencies(sourceKey);
                if (declared > 0 || requested)
                {
                    UnboundIDPlugin.SafeLog("workshop dependency prefetch for " + sourceKey
                        + ": declared=" + declared + ", queryRequested=" + requested);
                }
                return requested;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("workshop dependency map prefetch failed - " + exception.Message);
                return false;
            }
        }

        /// <summary>
        /// Records dependencies declared synchronously by a map's Config.json
        /// (LevelInfoConfigData.RequiredWorkshopFileIds). Returns the number of new keys added.
        /// Zero/self ids are ignored; duplicates collapse. Does not start any query.
        /// </summary>
        internal int NoteDeclaredDependencies(string sourceKey, ulong[] fileIds)
        {
            string key = NormalizeSourceKey(sourceKey);
            if (key == null || fileIds == null || fileIds.Length == 0)
            {
                return 0;
            }

            ulong self = ParseWorkshopId(key);
            int added = 0;
            lock (sync)
            {
                Entry entry = GetOrCreateLocked(key);
                for (int i = 0; i < fileIds.Length; i++)
                {
                    ulong id = fileIds[i];
                    if (id == 0UL || id == self)
                    {
                        continue;
                    }

                    string dependencyKey = WorkshopPrefix + id.ToString(CultureInfo.InvariantCulture);
                    if (entry.Keys.Add(dependencyKey))
                    {
                        added++;
                    }
                }
            }
            return added;
        }

        /// <summary>
        /// Starts at most one outstanding query for a workshop source key. A failed query may be retried
        /// once when PrefetchMap is called again on a later load; a Ready entry is never re-queried in
        /// the same process. Returns true only when a query was actually started this call.
        /// </summary>
        internal bool RequestDependencies(string sourceKey)
        {
            string key = NormalizeSourceKey(sourceKey);
            if (key == null)
            {
                return false;
            }

            ulong publishedFileId = ParseWorkshopId(key);
            if (publishedFileId == 0UL)
            {
                return false;
            }

            lock (sync)
            {
                Entry entry = GetOrCreateLocked(key);
                if (entry.Pending)
                {
                    return false;
                }
                if (entry.Completed && string.IsNullOrEmpty(entry.Error))
                {
                    return false;
                }
                if (entry.Completed && entry.Attempts >= MaxQueryAttempts)
                {
                    return false;
                }

                entry.Pending = true;
                entry.Attempts++;
                entry.Error = null;
                entry.StartedUtcTicks = DateTime.UtcNow.Ticks;
                Interlocked.Increment(ref queryRequests);
            }

            WorkshopDependencyQueryStarter starter = QueryStarter;
            if (starter == null)
            {
                CompleteQuery(key, false, null, "no Steam UGC query backend is installed");
                return false;
            }

            try
            {
                string startError;
                bool started = starter(
                    publishedFileId,
                    delegate(WorkshopDependencyQueryOutcome outcome)
                    {
                        if (outcome == null)
                        {
                            CompleteQuery(key, false, null, "query completed without an outcome");
                        }
                        else
                        {
                            CompleteQuery(key, outcome.Completed, outcome.ChildIds, outcome.Error);
                        }
                    },
                    out startError);
                if (!started)
                {
                    CompleteQuery(key, false, null,
                        string.IsNullOrEmpty(startError) ? "query could not be started" : startError);
                }
                return started;
            }
            catch (Exception exception)
            {
                CompleteQuery(key, false, null, exception.GetType().Name + ": " + exception.Message);
                return false;
            }
        }

        /// <summary>
        /// Applies one query outcome. Completed=true merges the returned child ids as
        /// "workshop:&lt;id&gt;" source keys (zero/self/duplicates ignored); Completed=false keeps the
        /// entry failed and fail-closed. The first outcome wins; stale/duplicate callbacks are ignored.
        /// </summary>
        internal void CompleteQuery(string sourceKey, bool completed, ulong[] childIds, string error)
        {
            string key = NormalizeSourceKey(sourceKey);
            if (key == null)
            {
                return;
            }

            int keyCount = 0;
            try
            {
                lock (sync)
                {
                    Entry entry;
                    if (!entries.TryGetValue(key, out entry) || !entry.Pending)
                    {
                        return;
                    }

                    entry.Pending = false;
                    entry.Completed = true;
                    entry.Error = completed
                        ? null
                        : (string.IsNullOrEmpty(error) ? "query failed" : error);

                    if (completed && childIds != null)
                    {
                        ulong self = ParseWorkshopId(key);
                        for (int i = 0; i < childIds.Length; i++)
                        {
                            ulong id = childIds[i];
                            if (id == 0UL || id == self)
                            {
                                continue;
                            }

                            if (entry.Keys.Add(WorkshopPrefix + id.ToString(CultureInfo.InvariantCulture)))
                            {
                                Interlocked.Increment(ref childrenSeen);
                            }
                        }
                    }

                    if (completed)
                    {
                        Interlocked.Increment(ref queriesCompleted);
                    }
                    else
                    {
                        Interlocked.Increment(ref queriesFailed);
                    }
                    keyCount = entry.Keys.Count;
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("workshop dependency completion update failed for " + key
                    + ": " + exception.Message);
                return;
            }

            if (completed)
            {
                UnboundIDPlugin.SafeLog("workshop dependencies " + key + " resolved: " + keyCount
                    + " source key(s) known");
            }
            else
            {
                UnboundIDPlugin.SafeLogWarning("workshop dependency lookup failed for " + key + ": "
                    + (string.IsNullOrEmpty(error) ? "query failed" : error)
                    + "; dependency signal stays fail-closed");
            }
        }

        /// <summary>
        /// Drains on-demand lookups queued by GetDependencySourceKeys for non-map workshop callers
        /// (e.g. a spawn table author). Runs on the Unity main thread from UnboundIDSurvivor.Update so
        /// Steam callbacks can be pumped by the game. Bounded per frame.
        /// </summary>
        internal int PumpQueuedRequests()
        {
            // Fail any Pending entry whose query was started too long ago. This turns a lost callback
            // or stuck Steam query into a normal failed entry (Error="timeout"), so a later PrefetchMap /
            // RequestDependencies can retry it (subject to MaxQueryAttempts) instead of staying pending
            // forever. Never blocks and never calls Steam synchronously.
            long nowTicks = DateTime.UtcNow.Ticks;
            long timeoutTicks = (long)QueryTimeoutMilliseconds * TimeSpan.TicksPerMillisecond;
            List<string> timedOut = null;
            lock (sync)
            {
                foreach (KeyValuePair<string, Entry> pair in entries)
                {
                    Entry entry = pair.Value;
                    if (entry != null && entry.Pending && entry.StartedUtcTicks > 0
                        && nowTicks - entry.StartedUtcTicks >= timeoutTicks)
                    {
                        if (timedOut == null)
                        {
                            timedOut = new List<string>();
                        }
                        timedOut.Add(pair.Key);
                    }
                }
            }

            if (timedOut != null)
            {
                for (int i = 0; i < timedOut.Count; i++)
                {
                    CompleteQuery(timedOut[i], false, null, "timeout");
                }
            }

            int drained = 0;
            while (drained < MaxQueuedRequests)
            {
                string key;
                lock (sync)
                {
                    if (queued.Count == 0)
                    {
                        break;
                    }
                    key = queued.Dequeue();
                    queuedSet.Remove(key);
                }

                RequestDependencies(key);
                drained++;
            }
            return drained;
        }

        internal WorkshopDependencyStats SnapshotStats()
        {
            return new WorkshopDependencyStats
            {
                Lookups = Interlocked.Read(ref lookups),
                PendingLookups = Interlocked.Read(ref pendingLookups),
                EmptyLookups = Interlocked.Read(ref emptyLookups),
                QueryRequests = Interlocked.Read(ref queryRequests),
                QueriesCompleted = Interlocked.Read(ref queriesCompleted),
                QueriesFailed = Interlocked.Read(ref queriesFailed),
                ChildrenSeen = Interlocked.Read(ref childrenSeen)
            };
        }

        /// <summary>One-line summary for "/unboundid status" and live reports.</summary>
        internal string DescribeForStatus()
        {
            int ready = 0;
            int pending = 0;
            int failed = 0;
            StringBuilder details = new StringBuilder();
            lock (sync)
            {
                foreach (KeyValuePair<string, Entry> pair in entries)
                {
                    Entry entry = pair.Value;
                    string state;
                    if (entry.Pending)
                    {
                        pending++;
                        state = "pending";
                    }
                    else if (entry.Completed && !string.IsNullOrEmpty(entry.Error))
                    {
                        failed++;
                        state = "failed(" + entry.Error + ")";
                    }
                    else if (entry.Completed)
                    {
                        ready++;
                        state = "ready";
                    }
                    else
                    {
                        state = "queued";
                    }

                    if (details.Length > 0)
                    {
                        details.Append("; ");
                    }
                    details.Append(pair.Key).Append('=').Append(state).Append(':').Append(entry.Keys.Count);
                }
            }

            return "lookups=" + Interlocked.Read(ref lookups)
                + " pendingLookups=" + Interlocked.Read(ref pendingLookups)
                + " emptyLookups=" + Interlocked.Read(ref emptyLookups)
                + " requests=" + Interlocked.Read(ref queryRequests)
                + " completed=" + Interlocked.Read(ref queriesCompleted)
                + " failed=" + Interlocked.Read(ref queriesFailed)
                + " children=" + Interlocked.Read(ref childrenSeen)
                + " entries[ready=" + ready + ",pending=" + pending + ",failed=" + failed + "]"
                + (details.Length > 0 ? " " + details.ToString() : string.Empty);
        }

        /// <summary>
        /// Test seam: puts an entry into the pending state without touching Steam, so the offline
        /// harness can drive CompleteQuery and verify the pending -> ready/failed transitions.
        /// </summary>
        internal void BeginPendingForTesting(string sourceKey)
        {
            string key = NormalizeSourceKey(sourceKey);
            if (key == null)
            {
                return;
            }

            lock (sync)
            {
                Entry entry = GetOrCreateLocked(key);
                entry.Pending = true;
                entry.Completed = false;
                entry.Error = null;
                entry.Attempts++;
                entry.StartedUtcTicks = DateTime.UtcNow.Ticks;
                Interlocked.Increment(ref queryRequests);
            }
        }

        internal void ResetForTesting()
        {
            lock (sync)
            {
                entries.Clear();
                queued.Clear();
                queuedSet.Clear();
            }
            Interlocked.Exchange(ref lookups, 0);
            Interlocked.Exchange(ref pendingLookups, 0);
            Interlocked.Exchange(ref emptyLookups, 0);
            Interlocked.Exchange(ref queryRequests, 0);
            Interlocked.Exchange(ref queriesCompleted, 0);
            Interlocked.Exchange(ref queriesFailed, 0);
            Interlocked.Exchange(ref childrenSeen, 0);
        }

        private Entry GetOrCreateLocked(string key)
        {
            Entry entry;
            if (!entries.TryGetValue(key, out entry))
            {
                entry = new Entry();
                entries[key] = entry;
            }
            return entry;
        }

        private bool TryEnqueueLocked(string key)
        {
            if (queued.Count >= MaxQueuedRequests || queuedSet.Contains(key))
            {
                return false;
            }
            queued.Enqueue(key);
            queuedSet.Add(key);
            return true;
        }

        internal static string NormalizeSourceKey(string sourceKey)
        {
            if (string.IsNullOrEmpty(sourceKey) || !sourceKey.StartsWith(WorkshopPrefix, StringComparison.Ordinal))
            {
                return null;
            }

            ulong id = ParseWorkshopId(sourceKey);
            if (id == 0UL)
            {
                return null;
            }
            return WorkshopPrefix + id.ToString(CultureInfo.InvariantCulture);
        }

        private static ulong ParseWorkshopId(string sourceKey)
        {
            if (string.IsNullOrEmpty(sourceKey) || !sourceKey.StartsWith(WorkshopPrefix, StringComparison.Ordinal))
            {
                return 0UL;
            }

            ulong id;
            if (!ulong.TryParse(sourceKey.Substring(WorkshopPrefix.Length), NumberStyles.None,
                    CultureInfo.InvariantCulture, out id))
            {
                return 0UL;
            }
            return id;
        }
    }
}
