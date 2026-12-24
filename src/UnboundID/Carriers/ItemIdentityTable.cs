using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SDG.Unturned;

namespace UnboundID.Carriers
{
    /// <summary>
    /// Side table Item -> ItemIdentity.
    ///
    /// Why this cannot leak: ConditionalWeakTable keeps its keys weakly, and the Box value
    /// never references the key. When an Item is collected its entry disappears with it.
    /// The only extra bookkeeping is a list of WeakReference used to answer "how many stamped
    /// items are alive right now"; dead mirrors are pruned on every read, so the list cannot
    /// pin an Item either. Nothing in this file holds an Item in a strong field.
    /// </summary>
    internal static class ItemIdentityTable
    {
        private sealed class Box
        {
            internal ItemIdentity Value;
            internal bool Provisional;
        }

        private static readonly object Sync = new object();

        private static ConditionalWeakTable<Item, Box> table = new ConditionalWeakTable<Item, Box>();
        private static readonly List<WeakReference> recorded = new List<WeakReference>();

        private static int stamped;
        private static int unstamped;
        private static int conflicted;
        private static IItemIdentitySource source = NullItemIdentitySource.Instance;

        internal static IItemIdentitySource Source
        {
            get { return source; }
            set { source = value ?? NullItemIdentitySource.Instance; }
        }

        internal static bool HasSource
        {
            get { return !ReferenceEquals(source, NullItemIdentitySource.Instance); }
        }

        internal static string DescribeSource()
        {
            if (!HasSource) return "none (stub)";
            try { return source.GetType().Name; }
            catch (Exception) { return "unknown"; }
        }

        internal static int Stamped { get { lock (Sync) { return stamped; } } }
        internal static int Unstamped { get { lock (Sync) { return unstamped; } } }
        internal static int Total { get { lock (Sync) { return stamped + unstamped; } } }
        internal static int Conflicted { get { lock (Sync) { return conflicted; } } }

        internal static int LiveEntries
        {
            get { lock (Sync) { return PruneLocked(); } }
        }

        internal static bool TryGet(Item item, out ItemIdentity identity)
        {
            identity = null;
            if (item == null) return false;
            try
            {
                Box box;
                if (!table.TryGetValue(item, out box)) return false;
                if (box == null || box.Value == null) return false;
                identity = box.Value;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Publishes a default identity immediately for a terminal constructor while the pending
        /// chain keeps its existing deferred accounting. Only a stamped resolution is stored: a
        /// failed/empty resolution stays absent so the existing pending retry semantics are kept.
        /// A later Stamp(Item, ItemIdentity known) may replace this provisional entry once; this
        /// includes caller-supplied Unstamped/PreservedUnresolved identities and null (treated as
        /// Unstamped), preserving save/network unresolved facts. After that first known write the
        /// entry is non-provisional and first-wins again. Stamp(Item, ushort) returns an existing
        /// provisional unchanged and never turns it into known.
        /// </summary>
        internal static ItemIdentity StampProvisional(Item item, ushort id)
        {
            if (item == null) return null;

            ItemIdentity existing;
            if (TryGet(item, out existing)) return existing;

            ItemIdentity identity = Resolve(id);
            if (identity == null || !identity.Stamped) return null;

            lock (Sync)
            {
                Box box;
                if (table.TryGetValue(item, out box) && box != null && box.Value != null)
                {
                    return box.Value;
                }

                box = table.GetValue(item, CreateBox);
                if (box.Value != null) return box.Value;

                box.Value = identity;
                box.Provisional = true;
                stamped++;
                if (identity.InConflictGroup) conflicted++;
                recorded.Add(new WeakReference(item));
                return identity;
            }
        }

        internal static bool IsProvisional(Item item)
        {
            if (item == null) return false;
            try
            {
                lock (Sync)
                {
                    Box box;
                    if (!table.TryGetValue(item, out box) || box == null) return false;
                    return box.Provisional && box.Value != null;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Idempotent: the first result for an Item wins and later calls return it unchanged.
        /// A failed resolution is stored too, so "unstamped" is a recorded fact with a reason
        /// rather than something the next caller can silently overwrite. The only exception is a
        /// provisional default published by StampProvisional: the FIRST caller-supplied known
        /// identity (including Unstamped/PreservedUnresolved; null treated as Unstamped) replaces
        /// it once and clears the provisional flag; after that entries are first-wins again.
        /// Stamp(Item, ushort) never turns a provisional entry into known.
        /// </summary>
        internal static ItemIdentity Stamp(Item item, ushort id)
        {
            if (item == null) return null;

            ItemIdentity existing;
            if (TryGet(item, out existing)) return existing;

            ItemIdentity identity = Resolve(id);
            return Commit(item, identity);
        }

        /// <summary>
        /// Directly records a caller-supplied full identity (for example restored from a save
        /// payload). A provisional default is replaced once by the first caller-supplied known
        /// identity (null is treated as Unstamped); after that, and for any non-provisional entry,
        /// idempotency/counter invariants are the same as Stamp(Item, ushort).
        /// </summary>
        internal static ItemIdentity Stamp(Item item, ItemIdentity knownIdentity)
        {
            if (item == null) return null;

            ItemIdentity toStore = knownIdentity != null
                ? knownIdentity.Clone()
                : ItemIdentity.Unstamped(EAssetType.ITEM, SafeItemId(item), "unstamped", "null identity supplied");

            lock (Sync)
            {
                Box box = table.GetValue(item, CreateBox);
                if (box.Value != null)
                {
                    if (!box.Provisional) return box.Value;

                    ItemIdentity previous = box.Value;
                    box.Value = toStore;
                    box.Provisional = false;
                    AdjustCountersLocked(previous, toStore);
                    return toStore;
                }

                box.Value = toStore;
                box.Provisional = false;
                if (toStore.Stamped) stamped++;
                else unstamped++;
                if (toStore.Stamped && toStore.InConflictGroup) conflicted++;
                recorded.Add(new WeakReference(item));
                return toStore;
            }
        }

        private static void AdjustCountersLocked(ItemIdentity previous, ItemIdentity next)
        {
            if (previous != null)
            {
                if (previous.Stamped) stamped--; else unstamped--;
                if (previous.Stamped && previous.InConflictGroup) conflicted--;
            }
            if (next != null)
            {
                if (next.Stamped) stamped++; else unstamped++;
                if (next.Stamped && next.InConflictGroup) conflicted++;
            }
        }

        private static ItemIdentity Commit(Item item, ItemIdentity identity)
        {
            lock (Sync)
            {
                Box box = table.GetValue(item, CreateBox);
                if (box.Value != null) return box.Value;
                box.Value = identity;
                if (identity.Stamped) stamped++;
                else unstamped++;
                if (identity.Stamped && identity.InConflictGroup) conflicted++;
                recorded.Add(new WeakReference(item));
                return identity;
            }
        }

        private static ushort SafeItemId(Item item)
        {
            try
            {
                return item != null ? item.id : (ushort)0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static Box CreateBox(Item key)
        {
            return new Box();
        }

        private static ItemIdentity Resolve(ushort id)
        {
            IItemIdentitySource current = source;
            try
            {
                ItemIdentity identity;
                if (current.TryResolve(id, out identity) && identity != null) return identity;
                return ItemIdentity.Unstamped(EAssetType.ITEM, id, "unstamped", "the identity source returned no result");
            }
            catch (Exception exception)
            {
                return ItemIdentity.Unstamped(EAssetType.ITEM, id, "unstamped", "identity source threw: " + exception.Message);
            }
        }

        private static int PruneLocked()
        {
            int live = 0;
            int write = 0;
            for (int read = 0; read < recorded.Count; read++)
            {
                WeakReference reference = recorded[read];
                if (reference == null) continue;
                if (!reference.IsAlive) continue;
                recorded[write] = reference;
                write++;
                live++;
            }
            if (write < recorded.Count) recorded.RemoveRange(write, recorded.Count - write);
            return live;
        }

        internal static void Reset()
        {
            lock (Sync)
            {
                table = new ConditionalWeakTable<Item, Box>();
                recorded.Clear();
                stamped = 0;
                unstamped = 0;
                conflicted = 0;
            }
        }
    }
}
