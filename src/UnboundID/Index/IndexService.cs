using System;
using System.Collections.Generic;
using System.Diagnostics;
using SDG.Unturned;
using UnboundID.Attribution;
using UnboundID.Diagnostics;
using UnboundID.Identity;

namespace UnboundID.Index
{
    /// <summary>
    /// Process-wide state holder for the P1 identity index.
    /// Everything here runs on the Unity main thread: rebuilds are triggered from
    /// Assets.onAssetsRefreshed, the Plugin update watchdog and console commands only.
    /// </summary>
    internal static class IndexService
    {
        public static IdentityIndex Index { get { return RuntimeIndexRegistry.Index; } }
        public static LiveAssetSnapshot LiveAssets { get { return RuntimeIndexRegistry.LiveAssets; } }
        public static ConflictReport Conflicts { get; private set; }
        public static CollectionResult Collected { get; private set; }
        public static long LastBuildMs { get; private set; }
        public static DateTime LastBuildUtc { get; private set; }
        public static string LastLogPath { get; private set; }
        public static string LastLogError { get; private set; }
        public static string LastError { get; private set; }
        public static string DirtyReason { get; private set; }
        public static bool IsDirty { get; private set; } = true;
        public static int BuildCount { get; private set; }

        /// <summary>
        /// Raised after a successful rebuild, on the Unity main thread.
        /// </summary>
        public static System.Action Rebuilt { get; set; }

        /// <summary>
        /// 最近一次索引构建得到的 live 归因结果（谁真正生效）。
        /// </summary>
        public static AttributionReport Attribution { get; private set; }

        /// <summary>
        /// Number of (type,id) keys that currently belong to a cross-source conflict group.
        /// </summary>
        public static int ConflictKeyCount
        {
            get { return RuntimeIndexRegistry.ConflictKeyCount; }
        }

        /// <summary>
        /// True when this (type,id) has more than one candidate in different sources.
        /// O(1): reads the set rebuilt with the index.
        /// </summary>
        public static bool IsConflictId(EAssetType type, ushort id)
        {
            return RuntimeIndexRegistry.IsConflictId(type, id);
        }

        /// <summary>
        /// Records the on-disk root of an origin. Called from the RequestAddSearchLocation prefix
        /// (Bundles/Assets.cs:1529), which is the one place every search location passes through.
        /// </summary>
        public static void RememberOriginRoot(AssetOrigin origin, string absoluteDirectoryPath)
        {
            RuntimeIndexRegistry.RememberOriginRoot(origin, absoluteDirectoryPath);
        }

        /// <summary>
        /// 读取某个来源包已经记录的绝对根目录，供 live probe 计算包内相对路径。
        /// 未记录时返回 false，调用方退化为文件名。
        /// </summary>
        public static bool TryGetOriginRoot(AssetOrigin origin, out string root)
        {
            return RuntimeIndexRegistry.TryGetOriginRoot(origin, out root);
        }

        public static void MarkDirty(string reason)
        {
            IsDirty = true;
            DirtyReason = reason;
        }

        /// <summary>
        /// Marks the currently published index as up to date without building one.
        ///
        /// Exists because the freshness test itself is the thing worth asserting: a caller that asks
        /// "is there a fresh index already?" must not have to enter <see cref="EnsureBuilt"/> to find out,
        /// and off-host that method cannot be entered at all (its body reads <c>Assets.isLoading</c>, so the
        /// JIT refuses the whole method and no exception handler can catch it). Harness-only.
        /// </summary>
        internal static void MarkFreshForTesting()
        {
            IsDirty = false;
            DirtyReason = null;
        }

        public static bool EnsureBuilt(out string note)
        {
            note = null;
            if (Index != null && !IsDirty)
            {
                return true;
            }

            bool loading;
            try
            {
                loading = Assets.isLoading;
            }
            catch (Exception)
            {
                loading = false;
            }

            if (loading)
            {
                if (Index != null)
                {
                    note = "Assets are still loading; showing index build #" + BuildCount + " from " + LastBuildUtc.ToString("yyyy-MM-dd HH:mm:ss") + " UTC. Run 'unboundid rebuild' when loading finishes.";
                    return true;
                }

                note = "Asset loading is still in progress; no index exists yet. Try again after the game finishes loading.";
                return false;
            }

            if (!Rebuild())
            {
                note = "Index build failed: " + (LastError ?? "unknown error");
                return false;
            }

            return Index != null;
        }

        public static bool Rebuild()
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            try
            {
                Dictionary<AssetOrigin, string> hints = RuntimeIndexRegistry.SnapshotOriginHints();

                CollectionResult collected = IdentityCollector.Collect(hints);
                IdentityIndex index = IdentityIndex.Build(collected.Records);

                AssetMappingObservation mappingObservation;
                bool hasMapping = UnturnedReflection.TryCaptureCurrentAssetMapping(out mappingObservation);
                LiveAssetSnapshot liveAssets = LiveAssetSnapshot.Build(
                    collected.LiveAssets,
                    hasMapping ? mappingObservation : null);

                ConflictReport report = ConflictDetector.Detect(index);

                HashSet<AssetIdKey> conflicted = new HashSet<AssetIdKey>();
                for (int groupIndex = 0; groupIndex < report.CrossSource.Count; groupIndex++)
                {
                    conflicted.Add(report.CrossSource[groupIndex].Key);
                }

                stopwatch.Stop();
                AttributionReport attribution = ConflictAttribution.Attribute(index, report, LiveProbe.Probe);

                Collected = collected;
                Conflicts = report;
                Attribution = attribution;
                RuntimeIndexRegistry.Publish(index, liveAssets, conflicted);
                LastBuildMs = stopwatch.ElapsedMilliseconds;
                LastBuildUtc = DateTime.UtcNow;
                BuildCount++;
                IsDirty = false;
                LastError = collected.Error;

                string content = ReportFormatter.FormatFull(collected, index, report, attribution, LastBuildMs, BuildCount, LastError);
                string logError;
                LastLogPath = DiagnosticLog.Write(null, content, out logError);
                LastLogError = logError;

                UnboundIDPlugin.SafeLog("Index #" + BuildCount + " built in " + LastBuildMs + " ms: " + index.AssetCount + " asset(s), " + index.KeyCount + " key(s), " + index.SourceCount + " source(s); cross-source=" + report.CrossSource.Count + ", intra-source=" + report.IntraSource.Count + ", duplicate GUID groups=" + report.DuplicateGuids.Count + (string.IsNullOrEmpty(LastLogPath) ? "" : "; report=" + LastLogPath));

                System.Action rebuilt = Rebuilt;
                if (rebuilt != null)
                {
                    try
                    {
                        rebuilt();
                    }
                    catch (Exception exception)
                    {
                        UnboundIDPlugin.SafeLog("Rebuilt handler failed: " + exception);
                    }
                }

                return true;
            }
            catch (Exception exception)
            {
                stopwatch.Stop();
                IsDirty = false;
                LastError = "Index build failed: " + exception;
                LastBuildMs = stopwatch.ElapsedMilliseconds;
                UnboundIDPlugin.SafeLog(LastError);
                return false;
            }
        }
    }
}
