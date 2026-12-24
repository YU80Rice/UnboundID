using System;
using SDG.Unturned;
using UnboundID.Resolution;

namespace UnboundID.Carriers
{
    /// <summary>
    /// Read-only snapshot of what the process has observed so far.
    /// </summary>
    internal sealed class ItemCarrierStats
    {
        internal readonly int[] Forms = new int[ItemForm.Count];

        internal int Births;
        internal int AssetChannel;
        internal int ByteChannel;
        internal int ByteChannelConflicted;
        internal int ForwardedHops;
        internal int DeferredFlushes;
        internal int ItemStamped;
        internal int ItemUnstamped;
        internal int ItemConflicted;
        internal int LiveEntries;
        internal string SourceLabel = string.Empty;
        internal string LastError = string.Empty;

        internal int FormCount(int form)
        {
            if (form < 0 || form >= Forms.Length) return 0;
            return Forms[form];
        }

        internal string PercentByteChannel()
        {
            int total = AssetChannel + ByteChannel;
            if (total <= 0) return "0.0";
            double share = (double)ByteChannel * 100.0 / (double)total;
            return share.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Counts where every constructed Item was born, by constructor shape, and stamps it.
    ///
    /// Thread-static depth: postfixes run innermost first, so a chain such as
    /// Item(ushort, bool) : this(newID, origin) produces the (ushort, EItemOrigin) postfix first
    /// and the (ushort, bool) postfix last. The pending slot keeps the innermost hit; every
    /// outer hop overwrites Form/Id and bumps Depth; the chain is committed exactly once when
    /// the postfix of a forwarding constructor runs, because a forwarding constructor is always
    /// the outermost hop of its chain (Inventory/Item.cs :77, :83, :119 forward; :86, :122,
    /// :147, :164 are terminal bodies).
    ///
    /// A directly invoked terminal constructor cannot announce its forwarding completion, so its
    /// pending chain is still committed by the next construction on the same thread or by an
    /// explicit diagnostics flush (Births/FormCount/ForwardedHops/DeferredFlushes keep their
    /// existing deferred accounting and every Item is recorded exactly once).
    ///
    /// For immediate identity visibility the terminal postfix publishes a provisional side-table
    /// default via ItemIdentityTable.StampProvisional, with one fail-closed exception:
    /// - ItemForm.IdAmountQualityState (#6) may publish that default ONLY when no context frame at
    ///   all is on the stack (CurrentFrame == null). Inside any generation frame or ordinary shadow
    ///   context frame (e.g. CarrierWorldSpawn.BareCtorFallback) the constructor/finalizer stage
    ///   writes no default and marks the pending chain SuppressDefault; a suppressed pending chain
    ///   does not write a default during Flush either. Only an explicit exact/known identity (the
    ///   C-line finalizer or a later Stamp(Item, ItemIdentity)) may stamp such an item.
    /// - Other terminal forms publish a provisional default immediately. An exact/known identity
    ///   from the B3/E finalizers, save/wire/alias/display/carrier restore, or any
    ///   Stamp(Item, ItemIdentity) replaces that provisional once; non-provisional entries and any
    ///   write after the first known identity stay first-wins.
    /// </summary>
    internal static class ItemConstructionMonitor
    {
        private sealed class PendingChain
        {
            internal Item Item;
            internal ushort Id;
            internal int Form;
            internal int Depth;
            internal bool SuppressDefault;
        }

        private static readonly object Sync = new object();
        private static readonly int[] formCounts = new int[ItemForm.Count];

        [ThreadStatic] private static PendingChain pending;

        private static int births;
        private static int assetChannel;
        private static int byteChannel;
        private static int byteChannelConflicted;
        private static int forwardedHops;
        private static int deferredFlushes;
        private static string lastError = string.Empty;

        internal static int PendingDepth
        {
            get
            {
                PendingChain current = pending;
                return current == null ? 0 : current.Depth;
            }
        }

        internal static void OnConstructed(Item item, ushort id, int form)
        {
            try
            {
                if (item == null || !ItemForm.IsValid(form)) return;
                OnConstructedCore(item, id, form);
            }
            catch (Exception exception)
            {
                RecordError(exception);
            }
        }

        private static void OnConstructedCore(Item item, ushort id, int form)
        {
            PendingChain current = pending;

            if (current != null && !ReferenceEquals(current.Item, item))
            {
                // The previous chain ended on a terminal constructor, so nothing flushed it yet.
                Flush(true);
                current = null;
            }

            if (current == null)
            {
                current = new PendingChain();
                current.Item = item;
                current.Form = form;
                current.Depth = 0;
                pending = current;
            }
            else
            {
                current.Form = form;
                current.Depth++;
            }

            current.Id = id;

            if (ItemForm.IsTerminal(form))
            {
                if (form == ItemForm.IdAmountQualityState)
                {
                    if (AssetsFindContextScope.CurrentFrame == null)
                    {
                        ItemIdentityTable.StampProvisional(item, id);
                    }
                    else
                    {
                        current.SuppressDefault = true;
                    }
                }
                else
                {
                    ItemIdentityTable.StampProvisional(item, id);
                }
            }
            else
            {
                Flush(false);
            }
        }

        internal static void FlushPending()
        {
            try
            {
                Flush(true);
            }
            catch (Exception exception)
            {
                RecordError(exception);
            }
        }

        private static void Flush(bool deferred)
        {
            PendingChain current = pending;
            pending = null;
            if (current == null) return;

            ItemIdentity identity = null;
            if (!current.SuppressDefault || ItemIdentityTable.TryGet(current.Item, out identity))
            {
                identity = ItemIdentityTable.Stamp(current.Item, current.Id);
            }

            lock (Sync)
            {
                formCounts[current.Form]++;
                births++;
                if (ItemForm.IsAssetChannel(current.Form)) assetChannel++;
                if (ItemForm.IsByteChannel(current.Form))
                {
                    byteChannel++;
                    if (identity != null && identity.Stamped && identity.InConflictGroup) byteChannelConflicted++;
                }
                forwardedHops += current.Depth;
                if (deferred) deferredFlushes++;
            }
        }

        internal static ItemCarrierStats Snapshot(bool flushPending)
        {
            if (flushPending) FlushPending();

            ItemCarrierStats stats = new ItemCarrierStats();
            lock (Sync)
            {
                Array.Copy(formCounts, stats.Forms, formCounts.Length);
                stats.Births = births;
                stats.AssetChannel = assetChannel;
                stats.ByteChannel = byteChannel;
                stats.ByteChannelConflicted = byteChannelConflicted;
                stats.ForwardedHops = forwardedHops;
                stats.DeferredFlushes = deferredFlushes;
                stats.LastError = lastError;
            }

            stats.ItemStamped = ItemIdentityTable.Stamped;
            stats.ItemUnstamped = ItemIdentityTable.Unstamped;
            stats.ItemConflicted = ItemIdentityTable.Conflicted;
            stats.LiveEntries = ItemIdentityTable.LiveEntries;
            stats.SourceLabel = ItemIdentityTable.DescribeSource();
            return stats;
        }

        internal static void Reset()
        {
            lock (Sync)
            {
                Array.Clear(formCounts, 0, formCounts.Length);
                births = 0;
                assetChannel = 0;
                byteChannel = 0;
                byteChannelConflicted = 0;
                forwardedHops = 0;
                deferredFlushes = 0;
                lastError = string.Empty;
            }
            pending = null;
        }

        private static void RecordError(Exception exception)
        {
            string message = "item constructor observer failed: " + exception.Message;
            lock (Sync)
            {
                lastError = message;
            }
        }
    }
}
