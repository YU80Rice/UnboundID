using System;
using System.Collections.Generic;
using SDG.Unturned;
using UnboundID.Identity;

namespace UnboundID.Index
{
    /// <summary>
    /// Pure managed atomic holder for the currently published IdentityIndex, LiveAssetSnapshot,
    /// conflict-key set, and origin root hints. Shared by IndexService (production) and
    /// offline tests without pulling in BepInEx logging dependencies.
    /// </summary>
    internal static class RuntimeIndexRegistry
    {
        private sealed class PublishedSnapshot
        {
            internal readonly IdentityIndex Index;
            internal readonly LiveAssetSnapshot LiveAssets;
            internal readonly HashSet<AssetIdKey> ConflictKeys;

            internal PublishedSnapshot(
                IdentityIndex index,
                LiveAssetSnapshot liveAssets,
                HashSet<AssetIdKey> conflictKeys)
            {
                Index = index;
                LiveAssets = liveAssets ?? LiveAssetSnapshot.Empty;
                ConflictKeys = conflictKeys ?? new HashSet<AssetIdKey>();
            }
        }

        private static readonly object Sync = new object();
        private static readonly Dictionary<AssetOrigin, string> originRootHints = new Dictionary<AssetOrigin, string>();
        private static volatile PublishedSnapshot published;

        /// <summary>
        /// Bumped every time a new snapshot is published. Consumers that freeze work against "the index as
        /// it was" - the handshake session table above all - compare this value to the one they froze
        /// against to learn that their frozen copy is out of date.
        ///
        /// It lives here rather than on IndexService.BuildCount because this is the value the work is
        /// actually derived from: a rebuild that fails before publishing changes BuildCount but not the
        /// index anyone can see, and a test or a hot reload can publish without a rebuild.
        /// </summary>
        private static int generation;

        internal static IdentityIndex Index
        {
            get
            {
                PublishedSnapshot snap = published;
                return snap != null ? snap.Index : null;
            }
        }

        internal static LiveAssetSnapshot LiveAssets
        {
            get
            {
                PublishedSnapshot snap = published;
                return snap != null ? snap.LiveAssets : LiveAssetSnapshot.Empty;
            }
        }

        internal static int ConflictKeyCount
        {
            get
            {
                PublishedSnapshot snap = published;
                return snap != null ? snap.ConflictKeys.Count : 0;
            }
        }

        /// <summary>The generation of the currently published snapshot. Zero means "nothing published yet".</summary>
        internal static int Generation
        {
            get { return System.Threading.Volatile.Read(ref generation); }
        }

        internal static bool TryGetSnapshot(out IdentityIndex index, out LiveAssetSnapshot liveAssets)
        {
            int ignored;
            return TryGetSnapshot(out index, out liveAssets, out ignored);
        }

        /// <summary>
        /// The snapshot together with the generation it belongs to. Both are read under one lock so a
        /// caller cannot end up with an index from one publish and a generation from the next.
        /// </summary>
        internal static bool TryGetSnapshot(out IdentityIndex index, out LiveAssetSnapshot liveAssets, out int snapshotGeneration)
        {
            lock (Sync)
            {
                PublishedSnapshot snap = published;
                snapshotGeneration = generation;
                if (snap == null || snap.Index == null)
                {
                    index = null;
                    liveAssets = LiveAssetSnapshot.Empty;
                    return false;
                }

                index = snap.Index;
                liveAssets = snap.LiveAssets;
                return true;
            }
        }

        internal static bool IsConflictId(EAssetType type, ushort id)
        {
            PublishedSnapshot snap = published;
            return snap != null && snap.ConflictKeys.Contains(new AssetIdKey(type, id));
        }

        internal static void Publish(
            IdentityIndex index,
            LiveAssetSnapshot liveAssets,
            HashSet<AssetIdKey> conflictKeys)
        {
            PublishedSnapshot next = index != null
                ? new PublishedSnapshot(index, liveAssets, conflictKeys)
                : null;
            lock (Sync)
            {
                published = next;
                generation++;
            }
        }

        internal static void PublishForTesting(IdentityIndex index, LiveAssetSnapshot liveAssets, HashSet<AssetIdKey> conflictKeys)
        {
            Publish(index, liveAssets, conflictKeys);
        }

        internal static void ResetForTesting()
        {
            lock (Sync)
            {
                published = null;
                generation = 0;
                originRootHints.Clear();
            }
        }

        internal static void RememberOriginRoot(AssetOrigin origin, string absoluteDirectoryPath)
        {
            if (origin == null || string.IsNullOrEmpty(absoluteDirectoryPath))
            {
                return;
            }

            string root = IdentityCollector.NormalizeRoot(absoluteDirectoryPath);
            lock (Sync)
            {
                originRootHints[origin] = root;
            }
        }

        internal static bool TryGetOriginRoot(AssetOrigin origin, out string root)
        {
            root = null;
            if (origin == null)
            {
                return false;
            }

            lock (Sync)
            {
                string found;
                if (originRootHints.TryGetValue(origin, out found))
                {
                    root = found;
                    return true;
                }
            }

            return false;
        }

        internal static Dictionary<AssetOrigin, string> SnapshotOriginHints()
        {
            lock (Sync)
            {
                return new Dictionary<AssetOrigin, string>(originRootHints);
            }
        }
    }
}
