using System;
using System.Collections.Generic;
using System.Threading;
using HarmonyLib;
using SDG.NetPak;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Handshake;
using UnboundID.Net;

namespace UnboundID.Patches
{
    /// <summary>
    /// Call-level snapshot of the pages one bulk inventory message is about to write.
    ///
    /// Lives in a Harmony <c>__state</c> parameter rather than a thread static, which is what makes it
    /// safe under re-entry and self-cleaning when the vanilla writer throws: each call owns its own copy
    /// and the copy dies with the stack frame. A <c>null</c> snapshot means "this call is not trustworthy"
    /// and the postfix appends nothing at all.
    ///
    /// Every field below exists because the postfix has to prove the list did not change while vanilla was
    /// writing: page identity, per-page counts, jar identity, item identity, the id VALUE (a mod can rewrite
    /// <c>jar.item._id</c> in place without touching any reference) and the state length (the writer emits
    /// <c>(byte) state.Length</c>, so a longer array would silently desynchronise the slot layout).
    /// </summary>
    internal sealed class BulkSnapshot
    {
        internal EBulkKind Kind;
        internal int FirstPage;
        internal int PageCount;
        internal Items[] Pages;
        internal byte[] PageItemCounts;
        internal ItemJar[] Jars;
        internal Item[] Items;
        internal ushort[] Ids;
        internal int[] StateLengths;
    }

    /// <summary>
    /// Write side of the two bulk inventory channels (<c>SendInventory_Write</c> / <c>SendStoraging_Write</c>).
    ///
    /// The vanilla writer only ever hands out the legacy id, and the write callback is the last moment the
    /// <c>Item</c> objects (and therefore their stamped identities) still exist in the order vanilla will
    /// enumerate them. So the prefix snapshots that order and the postfix, after vanilla finished writing,
    /// appends one tail for the conflict ids in it.
    ///
    /// Two invariants hold this together:
    ///   1. <see cref="TryFinish"/> is the ONLY place that records the outcome of a message, and it records
    ///      exactly once per message on every return path. <c>Carried</c> is recorded only after the bytes
    ///      really went into the writer.
    ///   2. When nothing can be carried the postfix returns before it touches the writer, so the message
    ///      stays byte-identical to vanilla.
    /// </summary>
    internal static class WireIdentityBulkOutbound
    {
        /// <summary>
        /// Pages the full-inventory message carries. <c>PlayerInventory.PAGES == 9</c> and the vanilla loop runs
        /// <c>page &lt; PAGES - 2</c>, i.e. 0..6 (<c>PlayerInventory.cs:1236-1265</c>).
        /// </summary>
        private const int InventoryFirstPage = 0;
        private const int InventoryPageCount = 7;

        /// <summary>
        /// The storage page. Spelled as a local constant instead of <c>PlayerInventory.STORAGE</c> on purpose:
        /// reading a static field of an Unturned type runs that type's static constructor, which is not
        /// loadable in the offline harness. The value is fixed by vanilla (<c>PlayerInventory.cs:70</c>,
        /// <c>STORAGE = 7</c>) and the message itself always targets <c>items[STORAGE]</c>.
        /// </summary>
        private const int StoragePage = 7;

        /// <summary>
        /// Snapshots whose items carry an identity but whose id has no candidate in the frozen table. Kept here
        /// rather than in <see cref="WireIdentitySession"/> because it is a bulk-channel diagnosis: the shared
        /// outcome bucket cannot distinguish "nothing had an identity" from "identities had no candidate".
        /// </summary>
        private static long totalSkippedIdentityNoCandidate;

        internal static long TotalSkippedIdentityNoCandidate
        {
            get { return Interlocked.Read(ref totalSkippedIdentityNoCandidate); }
        }

        internal static void ResetForTesting()
        {
            Interlocked.Exchange(ref totalSkippedIdentityNoCandidate, 0);
        }

        /// <summary>
        /// Prefix half: freezes the order vanilla is about to write. Returns null for every shape it cannot
        /// vouch for, and never throws.
        /// </summary>
        internal static BulkSnapshot Capture(PlayerInventory inventory, EBulkKind kind)
        {
            try
            {
                if (inventory == null)
                {
                    return null;
                }

                Items[] pages = inventory.items;
                if (pages == null)
                {
                    return null;
                }

                int firstPage;
                int pageCount;
                if (kind == EBulkKind.Inventory)
                {
                    firstPage = InventoryFirstPage;
                    pageCount = InventoryPageCount;
                }
                else if (kind == EBulkKind.Storaging)
                {
                    firstPage = StoragePage;
                    pageCount = 1;
                }
                else
                {
                    return null;
                }

                // The array is always PAGES long for every message; its length only ever guards the index range.
                if (firstPage < 0 || pageCount < 1 || pages.Length < firstPage + pageCount)
                {
                    return null;
                }

                Items[] snapshotPages = new Items[pageCount];
                byte[] counts = new byte[pageCount];
                int total = 0;
                for (int page = 0; page < pageCount; page++)
                {
                    Items current = pages[firstPage + page];
                    if (current == null)
                    {
                        return null;
                    }

                    List<ItemJar> jars = current.items;
                    if (jars == null)
                    {
                        return null;
                    }

                    // getItemCount() narrows to byte, so a page holding more than 255 jars would make the
                    // vanilla loop and our flat numbering disagree. Refused rather than guessed.
                    if (jars.Count > byte.MaxValue)
                    {
                        return null;
                    }

                    snapshotPages[page] = current;
                    counts[page] = (byte)jars.Count;
                    total += jars.Count;
                }

                ItemJar[] snapshotJars = new ItemJar[total];
                Item[] snapshotItems = new Item[total];
                ushort[] ids = new ushort[total];
                int[] stateLengths = new int[total];

                int flat = 0;
                for (int page = 0; page < pageCount; page++)
                {
                    List<ItemJar> jars = snapshotPages[page].items;
                    for (int index = 0; index < jars.Count; index++)
                    {
                        ItemJar jar = jars[index];
                        if (jar == null)
                        {
                            return null;
                        }

                        Item item = jar.item;
                        if (item == null)
                        {
                            return null;
                        }

                        int stateLength = item.state == null ? 0 : item.state.Length;
                        if (stateLength > byte.MaxValue)
                        {
                            // The vanilla writer casts the length to one byte; a longer state would be
                            // truncated on the wire and every following slot would be read one field off.
                            return null;
                        }

                        snapshotJars[flat] = jar;
                        snapshotItems[flat] = item;
                        ids[flat] = item.id;
                        stateLengths[flat] = stateLength;
                        flat++;
                    }
                }

                BulkSnapshot snapshot = new BulkSnapshot();
                snapshot.Kind = kind;
                snapshot.FirstPage = firstPage;
                snapshot.PageCount = pageCount;
                snapshot.Pages = snapshotPages;
                snapshot.PageItemCounts = counts;
                snapshot.Jars = snapshotJars;
                snapshot.Items = snapshotItems;
                snapshot.Ids = ids;
                snapshot.StateLengths = stateLengths;
                return snapshot;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire bulk snapshot failed - " + exception.Message);
                return null;
            }
        }

        /// <summary>
        /// Postfix half: confirms the list is still the one that was written, builds the bindings, and appends
        /// the tail. Records exactly one outcome per call, on every path, and only after the result is final.
        /// </summary>
        internal static WireWriteOutcome TryFinish(PlayerInventory inventory, NetPakWriter writer, BulkSnapshot snapshot)
        {
            try
            {
                // Stage 1: decisions that are already final when they are taken. Each records once and returns.
                if (snapshot == null || !IsWriterUsable(writer))
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedNoSnapshot);
                    return WireWriteOutcome.SkippedNoSnapshot;
                }

                if (!ListUnchanged(inventory, snapshot))
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedListChanged);
                    return WireWriteOutcome.SkippedListChanged;
                }

                WireWriteOutcome gate;
                HandshakeSessionTable table = WireIdentitySession.TableForCarrying(out gate);
                if (table == null)
                {
                    WireIdentitySession.RecordWrite(gate);
                    return gate;
                }

                // Only the snapshot is inspected here: BuildBindings and RecordWrite are shared with the
                // single-item path and must not grow a reason parameter for a bulk-only diagnosis.
                int stampedCount = CountStamped(snapshot.Items);

                WireWriteOutcome outcome;
                Dictionary<ushort, HandshakeKeyEntry> keyMap = WireIdentitySession.BuildKeyMap(table);
                List<WireIdentityBinding> bindings = WireIdentitySession.BuildBindings(
                    table, keyMap, snapshot.Items, EntryIndexOf, out outcome);

                if (bindings == null)
                {
                    // Terminal: the message carries nothing, and no byte will be appended. Two very different
                    // reasons collapse into one shared outcome, so they are separated here instead of in the
                    // shared bucket: a message whose items all HAVE identities that the table cannot place is
                    // an operational fault, not the ordinary "no conflict ids here" case.
                    if (outcome == WireWriteOutcome.SkippedNoConflictId && stampedCount > 0)
                    {
                        Interlocked.Increment(ref totalSkippedIdentityNoCandidate);
                    }
                    else
                    {
                        WireIdentitySession.RecordWrite(outcome);
                    }

                    return outcome;
                }

                // Stage 2: the bindings exist but "did the bytes go out" is not decided yet, so nothing may be
                // recorded as Carried here. TryEncodeAndAppend only executes; this method records the result.
                WireWriteOutcome failure;
                if (TryEncodeAndAppend(writer, bindings, out failure))
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.Carried);
                    return WireWriteOutcome.Carried;
                }

                WireIdentitySession.RecordWrite(failure);
                return failure;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire bulk append failed - " + exception.Message);
                WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedInternalFailure);
                return WireWriteOutcome.SkippedInternalFailure;
            }
        }

        /// <summary>
        /// Stage 0 of the capacity check (section 3.5): the writer must be clean before anything is encoded,
        /// because a writer that already carries an error or a nonsense cursor cannot be reasoned about, and a
        /// half-written tail on top of it would be worse than no tail at all.
        /// </summary>
        private static bool IsWriterUsable(NetPakWriter writer)
        {
            if (writer == null)
            {
                return false;
            }

            byte[] buffer = writer.buffer;
            if (buffer == null || buffer.Length == 0)
            {
                return false;
            }

            if (writer.errors != NetPakWriter.EErrorFlags.None)
            {
                return false;
            }

            if (writer.writeByteIndex < 0 || writer.writeByteIndex > buffer.Length)
            {
                return false;
            }

            if (writer.scratchBitCount < 0 || writer.scratchBitCount > 31)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// The five comparisons of section 3.3: proves the list vanilla just wrote is still the list the snapshot
        /// was taken from. Anything that moved - a page replaced, a count changed, a jar swapped, an item swapped,
        /// an id rewritten in place, a state array resized - makes the flat entry numbering unreliable, and an
        /// unreliable entry number would stamp an identity onto the wrong item. That is the one failure this
        /// project exists to prevent, so ANY difference refuses the whole message.
        ///
        /// The id and state-length checks are value comparisons on purpose: a mod can rewrite item._id or swap
        /// the state array during the write without touching a single reference.
        /// </summary>
        private static bool ListUnchanged(PlayerInventory inventory, BulkSnapshot snapshot)
        {
            if (inventory == null || snapshot == null)
            {
                return false;
            }

            Items[] pages = inventory.items;
            if (pages == null)
            {
                return false;
            }

            // Length only bounds the index range here; the array is always PAGES (9) long, so comparing it to
            // the message page count would reject every normal message (section 3.3.0).
            if (pages.Length < snapshot.FirstPage + snapshot.PageCount)
            {
                return false;
            }

            for (int page = 0; page < snapshot.PageCount; page++)
            {
                Items current = pages[snapshot.FirstPage + page];
                if (!ReferenceEquals(current, snapshot.Pages[page]))
                {
                    return false;
                }

                if (current == null)
                {
                    return false;
                }

                List<ItemJar> jars = current.items;
                if (jars == null)
                {
                    return false;
                }

                if (jars.Count != snapshot.PageItemCounts[page])
                {
                    return false;
                }

                if (current.getItemCount() != snapshot.PageItemCounts[page])
                {
                    return false;
                }
            }

            int flat = 0;
            for (int page = 0; page < snapshot.PageCount; page++)
            {
                List<ItemJar> jars = snapshot.Pages[page].items;
                for (int index = 0; index < jars.Count; index++)
                {
                    if (flat >= snapshot.Jars.Length)
                    {
                        return false;
                    }

                    ItemJar jar = jars[index];
                    if (!ReferenceEquals(jar, snapshot.Jars[flat]))
                    {
                        return false;
                    }

                    Item item = jar.item;
                    if (!ReferenceEquals(item, snapshot.Items[flat]))
                    {
                        return false;
                    }

                    if (item == null)
                    {
                        return false;
                    }

                    if (item.id != snapshot.Ids[flat])
                    {
                        return false;
                    }

                    int stateLength = item.state == null ? 0 : item.state.Length;
                    if (stateLength != snapshot.StateLengths[flat])
                    {
                        return false;
                    }

                    flat++;
                }
            }

            return flat == snapshot.Jars.Length;
        }

        /// <summary>
        /// How many items in the snapshot carry a stamped identity. Used only to tell the two zero-binding
        /// causes apart (see TryFinish), never to decide what to carry.
        /// </summary>
        private static int CountStamped(Item[] items)
        {
            if (items == null)
            {
                return 0;
            }

            int count = 0;
            for (int index = 0; index < items.Length; index++)
            {
                ItemIdentity identity;
                if (ItemIdentityTable.TryGet(items[index], out identity) && identity != null && identity.Stamped)
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>
        /// Flat slot number as it appears on the wire: 1-based over the pages the message carries, in the exact
        /// order vanilla enumerates them. Both sides derive it the same way from the same page range, which is
        /// what makes the number meaningful to the reader.
        /// </summary>
        private static int EntryIndexOf(int index)
        {
            return index + 1;
        }

        /// <summary>
        /// Encodes the tail into a buffer of its own, proves it fits, and only then hands it to the writer.
        ///
        /// This is a pure executor: it reports what happened and never records an outcome, so a message is
        /// accounted for in exactly one place. The stage names below are what appears in the log - encode,
        /// pre-write, write, post-write - because "the bytes may already be in the writer" is a different
        /// situation from "they definitely were not".
        ///
        /// The capacity comparison is a subtraction, never an addition: writeByteIndex + length could overflow,
        /// and an overflow would read as plenty of room.
        /// </summary>
        private static bool TryEncodeAndAppend(NetPakWriter writer, List<WireIdentityBinding> bindings,
                                               out WireWriteOutcome failure)
        {
            failure = WireWriteOutcome.SkippedInternalFailure;
            string stage = "encode";
            try
            {
                if (writer == null || bindings == null || bindings.Count == 0)
                {
                    return false;
                }

                int encodedLength = WireIdentityTail.TailLengthFor(bindings.Count);
                if (encodedLength <= 0)
                {
                    return false;
                }

                byte[] tail = new byte[encodedLength];
                int written = WireIdentityTail.TryWrite(tail, 0, bindings);
                if (written != encodedLength)
                {
                    UnboundIDPlugin.SafeLogWarning("wire identity bulk encode mismatch - expected=" + encodedLength
                        + " written=" + written);
                    return false;
                }

                stage = "pre-write";
                int scratchBytes = (writer.scratchBitCount + 7) / 8;
                int remaining = writer.buffer.Length - writer.writeByteIndex;
                if (scratchBytes + encodedLength > remaining)
                {
                    // Nothing has been handed to the writer yet, so the message is still vanilla-exact.
                    failure = WireWriteOutcome.SkippedNoCapacity;
                    UnboundIDPlugin.SafeLogWarning("wire identity bulk append refused - remaining=" + remaining
                        + " scratchBytes=" + scratchBytes + " encodedLength=" + encodedLength
                        + " writeByteIndex=" + writer.writeByteIndex);
                    return false;
                }

                stage = "write";
                if (!writer.WriteBytes(tail, encodedLength))
                {
                    // From here on the writer buffer may already be part-written: never claim otherwise.
                    UnboundIDPlugin.SafeLogWarning("wire identity bulk write failed - stage=write length=" + encodedLength);
                    return false;
                }

                return true;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire identity bulk append threw - stage=" + stage + " - " + exception.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// Full-inventory channel (SendInventory_Write): the message that carries the player entire backpack, vest,
    /// shirt, pants and the two slot pages at join time.
    ///
    /// Prefix and postfix bracket the vanilla writer and share a call-level snapshot, so no state outlives the
    /// call and a throwing writer simply never reaches the postfix. There is deliberately NO finalizer here: the
    /// write side owns nothing a finalizer would have to undo, and an empty one would only invite someone to put
    /// cleanup in it.
    /// </summary>
    [HarmonyPatch(typeof(PlayerInventory), "SendInventory_Write")]
    internal static class WireBulkInventoryWritePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(PlayerInventory __instance, out BulkSnapshot __state)
        {
            __state = WireIdentityBulkOutbound.Capture(__instance, EBulkKind.Inventory);
        }

        [HarmonyPostfix]
        internal static void Postfix(PlayerInventory __instance, NetPakWriter writer, BulkSnapshot __state)
        {
            WireIdentityBulkOutbound.TryFinish(__instance, writer, __state);
        }
    }

    /// <summary>
    /// Storage channel (SendStoraging_Write): one page, plus the leading isStorageTrunk bit the reader has to
    /// skip. Same bracket as the inventory channel, different page range.
    /// </summary>
    [HarmonyPatch(typeof(PlayerInventory), "SendStoraging_Write")]
    internal static class WireBulkStoragingWritePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(PlayerInventory __instance, out BulkSnapshot __state)
        {
            __state = WireIdentityBulkOutbound.Capture(__instance, EBulkKind.Storaging);
        }

        [HarmonyPostfix]
        internal static void Postfix(PlayerInventory __instance, NetPakWriter writer, BulkSnapshot __state)
        {
            WireIdentityBulkOutbound.TryFinish(__instance, writer, __state);
        }
    }

    /// <summary>
    /// Page arming for the receiving side: while Items.resize runs, the batch reader own placements must not
    /// consume binding ordinals.
    ///
    /// Why a bracket rather than a bare prefix: resize is where the page dimensions are applied and where
    /// loadSize can discard out-of-bounds jars, and a discard callback may resize another page. Each nesting
    /// level takes its own token and releases exactly that one, so the depth is a count, not a flag, and it
    /// always returns to zero.
    ///
    /// Prefix and finalizer each hold a single statement. All the judgement - whether to arm at all, whether
    /// this token was already released, whether it belongs to the current frame - lives inside
    /// WireIdentityIntake.EnterResizeDisarm and WireIdentityIntake.ReleaseDisarmToken, both of which never
    /// throw. So neither of these two methods can fail on its own.
    /// </summary>
    [HarmonyPatch(typeof(Items), "resize")]
    internal static class WireBulkResizeArmPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(out WireIdentityIntake.ResizeDisarmToken __state)
        {
            __state = WireIdentityIntake.EnterResizeDisarm();
        }

        [HarmonyFinalizer]
        internal static void Finalizer(WireIdentityIntake.ResizeDisarmToken __state)
        {
            WireIdentityIntake.ReleaseDisarmToken(__state);
        }
    }
}


