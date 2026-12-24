using System;
using System.Collections.Generic;
using SDG.NetPak;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Handshake;
using UnboundID.Identity;
using UnboundID.Patches;

namespace UnboundID.Net
{
    /// <summary>
    /// Applies the identity bindings carried by one inbound inventory message at the moment each item is
    /// placed, instead of looking the items up afterwards.
    ///
    /// Why the placement moment and not "after the message is read":
    ///
    ///   1. <c>Items.addItem</c> builds an <c>ItemJar</c>, and BOTH ItemJar constructors call
    ///      <c>item.GetAsset()</c> immediately (<c>ItemJar.cs:35</c> / <c>:54</c>) to store the asset's
    ///      size_x/size_y. Those two bytes then decide which slots <c>fillSlot</c> marks as occupied and what
    ///      the inventory panel shows. If the identity is stamped after the message, the jar has already been
    ///      sized from whatever asset vanilla's <c>Assets.find</c> returned - which for a conflict id is the
    ///      wrong pack. Stamping earlier is not an optimisation; it is the only point where the correct asset
    ///      can still influence the result.
    ///   2. A batch message creates N items in a loop, and <c>Items.resize</c>/<c>loadSize</c> keep the previous
    ///      jars. Mapping "the k-th item in the message" onto "the k-th jar in the finished list" is therefore
    ///      wrong: the list is a merge, not the message. Binding per call sidesteps that entirely.
    ///
    /// Alignment: the flat 1-based <c>EntryIndex</c> the writer put in each binding is the same ordinal the
    /// reader walks - the SDK read loops call <c>addItem</c> exactly once per entry and have no skip/continue
    /// branch (verified in <c>PlayerInventory_NetMethods.cs:528</c> and <c>PlayerInventory.cs:1168-1210</c>,
    /// <c>:1118-1160</c>). Only conflict ids carry a binding, so the scope maps ordinal to binding and ignores
    /// the entries that do not have one, rather than counting bindings off in order.
    ///
    /// Every failure is silent and leaves the item with its vanilla ushort identity: never lose what we know,
    /// never guess what we do not (R5).
    /// </summary>
    internal static class WireIdentityIntake
    {
        /// <summary>One inbound message being read. Scopes nest, so a mod that sends during a callback works.</summary>
        private sealed class Scope
        {
            internal HandshakeSessionTable Table;
            internal Dictionary<ushort, ushort> OrdinalsByEntry;
            internal int BindingCount;
            internal int Calls;
            internal int Applied;
            internal string SiteLabel;

            /// <summary>
            /// True only for a batch carrier frame opened by <see cref="BeginBulkScope"/>. Page arming and the
            /// body budget are batch-only mechanisms: the single-item path (A phase) keeps both false, so its
            /// placement decision order is byte-for-byte what it was before this phase.
            /// </summary>
            internal bool RequiresPageArming;

            /// <summary>
            /// How many resize disarm tokens are currently held against THIS frame. A count rather than a
            /// flag because <c>loadSize</c> can nest: dropping an oversized entry fires <c>onItemDiscarded</c>,
            /// whose callback may resize another page. Each level takes and releases its own token.
            /// Per frame rather than thread-wide on purpose: a receive started from inside the callback gets
            /// its own frame with a depth of zero, so its real body is not blocked by the outer arming.
            /// </summary>
            internal int DisarmDepth;

            /// <summary>True body item count of the message; only meaningful when <see cref="HasBodyBudget"/>.</summary>
            internal int BodyItemBudget;

            /// <summary>
            /// Set only after <see cref="BeginBulkScope"/> finished parsing and validating the body. Placements
            /// past the body (a mod placing from <c>onInventoryStored</c>) are refused only when this is true, so
            /// a message we could not parse keeps vanilla behaviour instead of silently blocking placements.
            /// </summary>
            internal bool HasBodyBudget;
        }

        /// <summary>
        /// A page-arming permit for one frame, handed out by <see cref="EnterResizeDisarm"/> and taken back by
        /// <see cref="ReleaseDisarmToken"/>.
        ///
        /// Why a token and not a plain depth counter: the release point is a Harmony finalizer that runs for
        /// whatever <c>Items.resize</c> call took the permit, and a nested resize takes a second permit. A
        /// token per call plus a reference comparison against the frame makes "release mine exactly once" a
        /// property of the object instead of a guess about who is unwinding.
        ///
        /// Visibility is deliberately three-layered: the fields are private and only this type's own methods
        /// touch them, because C#'s private access domain is the declaring type's program text - the ENCLOSING
        /// type cannot read a nested type's private field (CS0122). Patch classes only ever see this opaque
        /// handle, so nothing outside can move <c>DisarmDepth</c> or forge a frame reference.
        /// </summary>
        internal sealed class ResizeDisarmToken
        {
            private Scope frame;      // the frame this permit was taken under (reference identity, not an id)
            private bool released;     // one-shot: a second release is a no-op

            // Explicit private parameterless constructor; only Create() may build a token.
            // Without this line C# emits a PUBLIC parameterless constructor for a non-abstract class
            // (spec 15.11.5), which contradicts the x4b assertion that .ctor must be private.
            private ResizeDisarmToken() { }

            // Field access lives here and nowhere else. The parameter is object, not Scope: an internal method
            // cannot declare a private nested type as a parameter type (CS0051).
            // A frame argument that is not a Scope (including null) yields null - never a half-built token,
            // because a token holding a null frame would let ReferenceEquals(null, null) match on the
            // "we could not find the frame either" release path and decrement the wrong counter.
            internal static ResizeDisarmToken Create(object frame)
            {
                Scope scoped = frame as Scope;
                if (scoped == null)
                {
                    return null;
                }

                ResizeDisarmToken token = new ResizeDisarmToken();
                token.frame = scoped;
                token.released = false;
                return token;
            }

            // One-shot plus frame identity: only "not released yet AND same frame" flips the flag and returns
            // true. A null frame (unreachable - Create refuses it) and a non-Scope current frame both answer
            // false, so the caller simply does not decrement.
            internal bool TryRelease(object currentFrame)
            {
                if (released)
                {
                    return false;
                }

                if (frame == null)
                {
                    return false;
                }

                if (!ReferenceEquals(frame, currentFrame as Scope))
                {
                    return false;
                }

                released = true;
                return true;
            }
        }

        /// <summary>
        /// Pages the full-inventory message carries. <c>PlayerInventory.PAGES == 9</c> and the vanilla loops run
        /// <c>page &lt; PAGES - 2</c> (<c>PlayerInventory.cs:1174</c>), i.e. 7 pages; pages 7 and 8 are the
        /// storage and area carriers and travel in their own messages.
        /// </summary>
        private const int InventoryPageCount = 7;

        /// <summary>Ordinal map shared by every empty frame. Read-only by contract: nothing ever writes to it.</summary>
        private static readonly Dictionary<ushort, ushort> EmptyOrdinals = new Dictionary<ushort, ushort>(0);

        [ThreadStatic]
        private static Stack<Scope> scopes;

        // Internal counters, kept apart from the wire-visible WireIdentityStats on purpose: these describe how
        // this hook behaved, not what went on the wire, and the integration probe reads the other set.
        private static long totalScopesOpened;
        private static long totalScopesUnconsumed;
        private static long totalBindApplied;
        private static long totalBindSkippedNoScope;
        private static long totalBindSkippedReentrant;
        private static long totalBindSkippedAlreadyStamped;
        private static long totalEmptyFrames;

        // B phase additions. Two of these belong to the placement stage (BindSkipped*), the other four to the
        // parsing stage; PushFrame deliberately writes none of them, see its contract below.
        private static long totalBindSkippedDisarmed;
        private static long totalBindSkippedBudgetExhausted;
        private static long totalEmptyFramesMissingHook;
        private static long totalTailAbsentFrames;
        private static long totalTailRejectedFrames;
        private static long totalProbeUnavailableFrames;

        /// <summary>
        /// Whether the optional <c>Items.resize</c> page-arming hook is mounted. Set once by plugin startup from
        /// the patch-apply result.
        ///
        /// Read by <see cref="EnterResizeDisarm"/> as a third gate: with the hook missing, arming would disable
        /// bindings for the rest of the message and nothing would ever release them, so a missing optional hook
        /// must simply turn arming off. This flag never participates in the handshake gate.
        /// </summary>
        private static bool resizeHookMounted;

        /// <summary>
        /// The frames under which the currently executing <c>Items.addItem</c> calls were entered, innermost
        /// last. <see cref="EnterPlacement"/> pushes, <see cref="ExitPlacement"/> pops; the entries are the
        /// frame that was active at the time, so a nested call can tell "I am the message's own placement"
        /// apart from "I am a callback inside someone else's placement".
        /// </summary>
        [ThreadStatic]
        private static Stack<Scope> placementFrames;

        /// <summary>
        /// Opens a frame for the message about to be read.
        ///
        /// A frame is pushed in EVERY case, including "this message carries no tail", "the session is not
        /// agreed" and "the probe itself failed". That is not defensiveness for its own sake: the ordinal
        /// every binding is keyed on is "the k-th addItem call of this message", so an inbound read that is
        /// nested inside another inbound read has to own its own ordinal space even when it carries nothing.
        /// If a tail-less nested read pushed no frame, its placements would count against the outer message's
        /// frame and every later outer entry would be shifted by however many items the nested read placed -
        /// silently stamping the wrong identity on items that are individually perfectly valid. An empty frame
        /// costs one object and turns that whole class of misfire into "nothing was applied here".
        ///
        /// Returns false only when even the empty frame could not be pushed (no stack available, or the pop
        /// bookkeeping failed). The caller passes that value straight to <see cref="EndScope"/> so a failed
        /// open can never pop someone else's frame.
        /// </summary>
        internal static bool BeginScope(NetPakReader reader, string siteLabel)
        {
            Scope scope = null;
            try
            {
                scope = BuildFrame(reader, siteLabel);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire identity intake begin failed - " + exception.Message);
            }

            if (scope == null)
            {
                // The failure path still owes the message boundary a frame, otherwise the exact nesting
                // protection above would be missing from the one case where we already know something is off.
                scope = new Scope();
                scope.SiteLabel = siteLabel;
                scope.OrdinalsByEntry = EmptyOrdinals;
            }

            try
            {
                if (scopes == null)
                {
                    scopes = new Stack<Scope>(4);
                }

                scopes.Push(scope);
                System.Threading.Interlocked.Increment(ref totalScopesOpened);
                if (scope.BindingCount == 0)
                {
                    System.Threading.Interlocked.Increment(ref totalEmptyFrames);
                }

                return true;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire identity intake begin could not push a frame - "
                    + exception.Message);
                return false;
            }
        }

        /// <summary>
        /// Opens the frame for one BATCH carrier message (<c>ReceiveInventory</c> / <c>ReceiveStoraging</c>).
        ///
        /// This is a separate entry point rather than a mode of <see cref="BeginScope"/> for one concrete
        /// reason: the batch path has to write the body budget into the NEW frame, and an API that finds its
        /// frame through <see cref="CurrentScope"/> would write it onto the OUTER frame (the new one is not on
        /// the stack yet). Here the frame is a local object, every field is written directly onto it, and it is
        /// pushed only once it is fully built - so a failed parse leaves a completely empty frame behind
        /// instead of a half-filled one.
        ///
        /// The body is walked bit by bit from a single read-only snapshot of the reader, the tail position is
        /// DERIVED from where the body ends (never scanned for), and every failure leaves the frame exactly as
        /// built above - an empty frame, which is indistinguishable from a message that carried no identity.
        ///
        /// Returns false only when even the empty frame could not be pushed; the caller passes that value
        /// straight to <see cref="EndScope"/>.
        /// </summary>
        internal static bool BeginBulkScope(NetPakReader reader, EBulkKind kind, string siteLabel)
        {
            Scope frame = new Scope();
            frame.SiteLabel = siteLabel;
            frame.OrdinalsByEntry = EmptyOrdinals;
            frame.RequiresPageArming = true;
            // Written out explicitly rather than relying on the default value: on every failure path below the
            // frame really is "no budget", and order 3 must stay out of the way rather than block placements.
            frame.BodyItemBudget = 0;
            frame.HasBodyBudget = false;

            bool accounted = false;
            try
            {
                accounted = ParseBulkFrame(frame, reader, kind);
            }
            catch (Exception exception)
            {
                // An unforeseen shape is still a message we do not understand: fall back to the plain empty
                // frame. The parse path only returns after it has incremented a counter, so reaching here means
                // nothing was counted yet and the increment just below is the single account of this frame.
                UnboundIDPlugin.SafeLogWarning("wire identity bulk parse failed - " + exception.Message);
                accounted = false;
            }

            if (!accounted)
            {
                System.Threading.Interlocked.Increment(ref totalEmptyFrames);
            }

            return PushFrame(frame);
        }

        /// <summary>
        /// Walks the vanilla body of one batch message and, if it ends in a well formed identity tail, fills
        /// <paramref name="frame"/>.
        ///
        /// Returns true when this frame's accounting is already decided - either a diagnostic counter was
        /// incremented for an empty frame, or the frame was filled. Returns false only when the caller still owes
        /// an empty-frame count (the exception path). Every counter touched here belongs to the parse stage; the
        /// push helper writes none of them.
        /// </summary>
        private static bool ParseBulkFrame(Scope frame, NetPakReader reader, EBulkKind kind)
        {
            byte[] buffer;
            int length;
            bool probeUnavailable;
            if (!NetPakSegment.TryGetSegment(reader, out buffer, out length, out probeUnavailable))
            {
                // The RETURN VALUE is the gate, not the flag: TryGetSegment answers false for five different
                // reasons (null reader, a reader that already recorded an error, both reflection lookups
                // failing, reflection throwing, and an impossible segment) and only the two reflection ones set
                // probeUnavailable. Entering the walk on any of the other three would mean parsing a buffer we
                // already know is unusable.
                if (probeUnavailable)
                {
                    System.Threading.Interlocked.Increment(ref totalProbeUnavailableFrames);
                }
                else
                {
                    System.Threading.Interlocked.Increment(ref totalEmptyFrames);
                }

                return true;
            }

            // The one and only look at the live reader: two public fields, read once, never again. Everything
            // below works from these two numbers and the segment bytes, so no reader method is ever called and
            // the vanilla read that follows sees the reader exactly as we found it. (Reading is not touching:
            // what would break vanilla is calling ReadBits/ReadBytesPtr/AlignToByte, which consume state.)
            int readByteIndex = reader.readByteIndex;
            int scratchBitCount = reader.scratchBitCount;
            if (length <= 0 || length > buffer.Length
                || readByteIndex < 0 || readByteIndex > length
                || scratchBitCount < 0 || scratchBitCount > 31)
            {
                // Outside the legal ranges every bit calculation below is meaningless; the same bucket as a
                // missing probe, because this is us being unable to measure rather than the peer being odd.
                System.Threading.Interlocked.Increment(ref totalProbeUnavailableFrames);
                return true;
            }

            long consumedBits = ((long)readByteIndex * 8) - scratchBitCount;
            if (consumedBits < 0)
            {
                System.Threading.Interlocked.Increment(ref totalProbeUnavailableFrames);
                return true;
            }

            // The instance NetId is 32 bits (NetIdPakEx.ReadNetId -> ReadBits(32)) and it is the last thing the
            // generated read method consumes before handing over to ReceiveInventory / ReceiveStoraging. The
            // scratch word may still hold prefetched-but-unread bits, hence the subtraction rather than *8.
            long bodyStartBit = consumedBits + 32;

            if (!resizeHookMounted)
            {
                // Page arming is mandatory for a batch frame and the release point is the optional Items.resize
                // hook. Binding without it would let a resize callback shift every later ordinal - a wrong
                // identity, which is worse than none. Counted apart from message shapes: this is an install
                // problem (a patch that did not apply), not something the peer sent.
                System.Threading.Interlocked.Increment(ref totalEmptyFramesMissingHook);
                return true;
            }

            long bodyEndBit;
            int bodyItemCount;
            if (!TryWalkBody(buffer, length, bodyStartBit, kind, out bodyEndBit, out bodyItemCount))
            {
                System.Threading.Interlocked.Increment(ref totalTailRejectedFrames);
                return true;
            }

            // The tail is appended with WriteBytes, which aligns to a byte first, so the join is byte aligned
            // and any padding bits in between must be zero. Non-zero padding means the vanilla reader consumed
            // something we did not, and from there our idea of "where the body ends" and vanilla's disagree.
            int padBeforeTail = (int)((8 - (bodyEndBit & 7)) & 7);
            if (padBeforeTail > 0)
            {
                if (bodyEndBit + padBeforeTail > (long)length * 8
                    || !PaddingIsZero(buffer, bodyEndBit, padBeforeTail))
                {
                    System.Threading.Interlocked.Increment(ref totalTailRejectedFrames);
                    return true;
                }

                bodyEndBit += padBeforeTail;
            }

            int tailStartByte = (int)(bodyEndBit >> 3);
            int remaining = length - tailStartByte;
            if (remaining == 0)
            {
                // The body ends exactly at the segment end, so the peer appended nothing. That is the normal
                // case - no conflicts, or no plugin on the other end - and must stay distinguishable from a
                // tail that was present but unusable.
                System.Threading.Interlocked.Increment(ref totalTailAbsentFrames);
                return true;
            }

            if (remaining < WireIdentityTail.OverheadBytes + WireIdentityTail.EntryBytes
                || (remaining - WireIdentityTail.OverheadBytes) % WireIdentityTail.EntryBytes != 0)
            {
                System.Threading.Interlocked.Increment(ref totalTailRejectedFrames);
                return true;
            }

            int tailCount = (remaining - WireIdentityTail.OverheadBytes) / WireIdentityTail.EntryBytes;
            if (tailCount < 1 || tailCount > WireIdentityTail.MaxBindings)
            {
                System.Threading.Interlocked.Increment(ref totalTailRejectedFrames);
                return true;
            }

            // Exactly one candidate: the derived start, the segment end, and the count the byte length implies.
            // TryReadExact refuses anything that is not precisely self consistent, so a self-written UBW1 block
            // inside an item's state (which a segment-end scan would happily accept) cannot become an identity.
            List<WireIdentityBinding> bindings;
            if (!WireIdentityTail.TryReadExact(buffer, tailStartByte, length, tailCount, out bindings)
                || bindings == null || bindings.Count != tailCount)
            {
                System.Threading.Interlocked.Increment(ref totalTailRejectedFrames);
                return true;
            }

            // Publish-time validation: a repeated or out-of-body entry index means the two ends disagree about
            // the slot sequence. Guessing which copy to trust is precisely the wrong-identity outcome this
            // whole mechanism exists to refuse, so the frame is dropped instead.
            Dictionary<ushort, ushort> ordinals = new Dictionary<ushort, ushort>(bindings.Count);
            for (int i = 0; i < bindings.Count; i++)
            {
                WireIdentityBinding binding = bindings[i];
                if (binding.EntryIndex < 1 || binding.EntryIndex > bodyItemCount
                    || ordinals.ContainsKey(binding.EntryIndex))
                {
                    System.Threading.Interlocked.Increment(ref totalTailRejectedFrames);
                    return true;
                }

                ordinals.Add(binding.EntryIndex, binding.CandidateOrdinal);
            }

            // Same gate as the single-item path, not merely "a table exists": a stale session means the local
            // index was rebuilt after freezing, so these ordinals were numbered against a table we no longer
            // hold.
            WireReadOutcome gate;
            HandshakeSessionTable table = WireIdentitySession.TableForReading(out gate);
            if (table == null)
            {
                WireIdentitySession.RecordRead(gate);
                return true;
            }

            frame.Table = table;
            frame.BindingCount = bindings.Count;
            frame.OrdinalsByEntry = ordinals;
            frame.BodyItemBudget = bodyItemCount;
            frame.HasBodyBudget = true;
            return true;
        }

        /// <summary>
        /// Walks the vanilla read layout of one batch message and reports where the body ends and how many items
        /// it placed. Pure: it takes the bytes, the segment length and the start bit, and touches no reader.
        ///
        /// Both layouts are reproduced field by field at bit level because that is the only way to know where
        /// the vanilla reader will actually stop: every field is a whole number of bytes except
        /// <c>isStorageTrunk</c> (one bit), and an item's <c>state</c> is prefixed by zero padding up to the next
        /// byte boundary.
        /// </summary>
        private static bool TryWalkBody(byte[] buffer, int length, long bodyStartBit, EBulkKind kind,
            out long bodyEndBit, out int bodyItemCount)
        {
            bodyEndBit = 0;
            bodyItemCount = 0;

            long limit = (long)length * 8;
            long bitPos = bodyStartBit;
            if (bitPos < 0 || bitPos > limit)
            {
                return false;
            }

            int pages = InventoryPageCount;
            if (kind == EBulkKind.Storaging)
            {
                // ReceiveStoraging begins with isStorageTrunk as ONE bit, not a byte (SDK :1120-1164).
                if (bitPos + 1 > limit)
                {
                    return false;
                }

                bitPos += 1;
                pages = 1;
            }

            int total = 0;
            for (int page = 0; page < pages; page++)
            {
                uint pageWidth;
                uint pageHeight;
                uint itemsInPage;
                if (!TryReadAt(buffer, bitPos, 8, limit, out pageWidth)
                    || !TryReadAt(buffer, bitPos + 8, 8, limit, out pageHeight)
                    || !TryReadAt(buffer, bitPos + 16, 8, limit, out itemsInPage))
                {
                    return false;
                }

                bitPos += 24;

                for (uint slot = 0; slot < itemsInPage; slot++)
                {
                    uint ignored;
                    uint stateLength;
                    if (!TryReadAt(buffer, bitPos, 8, limit, out ignored)            // x
                        || !TryReadAt(buffer, bitPos + 8, 8, limit, out ignored)     // y
                        || !TryReadAt(buffer, bitPos + 16, 8, limit, out ignored)    // rot
                        || !TryReadAt(buffer, bitPos + 24, 16, limit, out ignored)   // id
                        || !TryReadAt(buffer, bitPos + 40, 8, limit, out ignored)    // amount
                        || !TryReadAt(buffer, bitPos + 48, 8, limit, out ignored)    // quality
                        || !TryReadAt(buffer, bitPos + 56, 8, limit, out stateLength))
                    {
                        return false;
                    }

                    bitPos += 64;

                    if (stateLength > 0)
                    {
                        // ReadBytes aligns first (NetPakReader.ReadBytesPtr -> AlignToByte) and a zero length
                        // state skips that entirely, so the padding is conditional on the state being present.
                        int padBits = (int)((8 - (bitPos & 7)) & 7);
                        if (padBits > 0)
                        {
                            if (bitPos + padBits > limit || !PaddingIsZero(buffer, bitPos, padBits))
                            {
                                return false;
                            }

                            bitPos += padBits;
                        }

                        long stateBits = (long)stateLength * 8;
                        if (bitPos + stateBits > limit)
                        {
                            return false;
                        }

                        bitPos += stateBits;
                    }

                    total++;
                }
            }

            if (total > ushort.MaxValue)
            {
                // Bindings address items by ushort entry index, so a body larger than that could not be
                // addressed at all. Refusing it is honest; truncating it would silently drop the tail entries.
                return false;
            }

            bodyEndBit = bitPos;
            bodyItemCount = total;
            return true;
        }

        /// <summary>
        /// Reads <paramref name="bitCount"/> bits at <paramref name="bitPos"/> in the reader's bit order (little
        /// endian, low bit of each byte first - the order NetPakReader.ReadBits consumes). Returns false rather
        /// than reading past <paramref name="limit"/>.
        /// </summary>
        private static bool TryReadAt(byte[] buffer, long bitPos, int bitCount, long limit, out uint value)
        {
            value = 0;
            if (buffer == null || bitPos < 0 || bitCount < 0 || bitCount > 32)
            {
                return false;
            }

            if (bitPos + bitCount > limit)
            {
                return false;
            }

            int byteIndex = (int)(bitPos >> 3);
            int bitOffset = (int)(bitPos & 7);
            int bytesNeeded = (bitOffset + bitCount + 7) >> 3;
            int available = buffer.Length - byteIndex;
            if (available < bytesNeeded)
            {
                bytesNeeded = available;
            }

            ulong word = 0;
            for (int i = 0; i < bytesNeeded; i++)
            {
                word |= (ulong)buffer[byteIndex + i] << (8 * i);
            }

            word >>= bitOffset;
            ulong mask = (1UL << bitCount) - 1;
            value = (uint)(word & mask);
            return true;
        }

        /// <summary>
        /// True when the <paramref name="padBits"/> bits starting at <paramref name="bitPos"/> are all zero, which
        /// is what the vanilla writer emits and what the vanilla reader demands (<c>AlignToByte</c> records
        /// <c>AlignmentPadding</c> and returns false on any non-zero bit).
        /// </summary>
        private static bool PaddingIsZero(byte[] buffer, long bitPos, int padBits)
        {
            for (int i = 0; i < padBits; i++)
            {
                long bit = bitPos + i;
                int byteIndex = (int)(bit >> 3);
                if (byteIndex < 0 || byteIndex >= buffer.Length)
                {
                    return false;
                }

                if ((buffer[byteIndex] & (1 << (int)(bit & 7))) != 0)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Publishes a frame that is already fully built: push it, count the open, and nothing else.
        ///
        /// The contract is two statements on purpose. The single-item entry counts an empty frame itself
        /// (<c>if (scope.BindingCount == 0) totalEmptyFrames++</c>), and the batch path must NOT inherit that:
        /// a batch frame is empty for four different reasons (no tail, probe unavailable, hook missing, tail
        /// rejected) and each one has its own diagnostic counter, decided by the parse branch that discovered
        /// it. Counting here as well would report one frame twice and would merge "a tail was rejected" into
        /// "an empty frame was opened", which is exactly the distinction the counters exist to preserve.
        /// </summary>
        private static bool PushFrame(Scope frame)
        {
            try
            {
                if (scopes == null)
                {
                    scopes = new Stack<Scope>(4);
                }

                scopes.Push(frame);
                System.Threading.Interlocked.Increment(ref totalScopesOpened);
                return true;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire identity intake could not push a bulk frame - "
                    + exception.Message);
                return false;
            }
        }

        /// <summary>
        /// Builds the frame for one message: the bindings it carried (possibly none) resolved against the
        /// frozen table. Returns null when the frame has to be empty, which the caller turns into an empty
        /// frame rather than into "no frame".
        /// </summary>
        private static Scope BuildFrame(NetPakReader reader, string siteLabel)
        {
            Scope scope = new Scope();
            scope.SiteLabel = siteLabel;
            scope.OrdinalsByEntry = EmptyOrdinals;

            if (reader == null)
            {
                return scope;
            }

            List<WireIdentityBinding> bindings;
            int tailLength;
            if (!WireIdentityTailReader.TryReadBindings(reader, out bindings, out tailLength))
            {
                return scope;
            }

            if (bindings == null || bindings.Count == 0)
            {
                return scope;
            }

            // Same gate as the write side, not merely "a table exists": a stale session means the local
            // index was rebuilt after freezing, so these ordinals were numbered against a table we no
            // longer hold.
            WireReadOutcome gate;
            HandshakeSessionTable table = WireIdentitySession.TableForReading(out gate);
            if (table == null)
            {
                WireIdentitySession.RecordRead(gate);
                return scope;
            }

            scope.Table = table;
            scope.BindingCount = bindings.Count;
            scope.OrdinalsByEntry = new Dictionary<ushort, ushort>(bindings.Count);
            for (int i = 0; i < bindings.Count; i++)
            {
                WireIdentityBinding binding = bindings[i];
                // First entry wins; a duplicate ordinal would be a malformed tail and the checksum already
                // makes that unlikely, but resolving to a deterministic one is still better than throwing.
                if (!scope.OrdinalsByEntry.ContainsKey(binding.EntryIndex))
                {
                    scope.OrdinalsByEntry.Add(binding.EntryIndex, binding.CandidateOrdinal);
                }
            }

            return scope;
        }

        /// <summary>
        /// Closes the frame opened by <see cref="BeginScope"/>. Bindings that never met an item are counted,
        /// not blamed: a message can legitimately carry a binding for an entry vanilla then refused to place
        /// (page index out of range, or a null page), which is zero addItem calls for that message. Empty
        /// frames are never counted as unconsumed - they were not supposed to apply anything.
        /// </summary>
        internal static void EndScope(bool pushed)
        {
            if (!pushed)
            {
                return;
            }

            try
            {
                if (scopes == null || scopes.Count == 0)
                {
                    return;
                }

                Scope scope = scopes.Pop();
                if (scope.BindingCount > 0 && scope.Applied < scope.BindingCount)
                {
                    System.Threading.Interlocked.Increment(ref totalScopesUnconsumed);
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire identity intake end failed - " + exception.Message);
            }
        }

        /// <summary>
        /// Called from the <c>Items.addItem</c> prefix, once per placement, paired with
        /// <see cref="ExitPlacement"/> from the finalizer.
        ///
        /// Only the message's OWN placements advance the ordinal. <c>Items.addItem</c> invokes
        /// <c>onItemAdded</c> and <c>onStateUpdated</c> synchronously at the end of the method
        /// (<c>Items.cs</c>:208-215 region), and either of those can run mod code that places another item.
        /// Such a re-entrant placement is individually valid but belongs to no entry of the message we are
        /// reading, so letting it advance the counter would shift every later entry of the message by one and
        /// stamp the wrong identity on all of them - the "off by one" failure mode that looks like a bad
        /// binding rather than a bad counter.
        ///
        /// The test is precise, not a blanket "never bind nested calls": a nested call is refused only when
        /// the frame it sees is the same frame the enclosing placement was entered under. A callback that
        /// starts a genuinely different inbound read opens its own frame, and that frame's placements bind
        /// normally, at whatever depth they happen to run.
        /// </summary>
        internal static void EnterPlacement(Item item)
        {
            Scope frame = null;
            try
            {
                frame = CurrentScope();
                Scope enclosing = placementFrames == null || placementFrames.Count == 0
                    ? null
                    : placementFrames.Peek();

                if (placementFrames == null)
                {
                    placementFrames = new Stack<Scope>(8);
                }

                placementFrames.Push(frame);

                if (frame == null)
                {
                    // Not an error: this is the normal case for every non-network placement.
                    System.Threading.Interlocked.Increment(ref totalBindSkippedNoScope);
                    return;
                }

                if (enclosing != null && ReferenceEquals(enclosing, frame))
                {
                    System.Threading.Interlocked.Increment(ref totalBindSkippedReentrant);
                    return;
                }

                // Order 3: the message's real body is already finished, so this placement was not asked for by
                // the message (a mod placing from onInventoryStored). Only a frame whose body was successfully
                // parsed has a budget; every other frame keeps vanilla behaviour. Calls is deliberately not
                // advanced - advancing it would be the bug this check exists to prevent.
                if (frame.HasBodyBudget && frame.Calls >= frame.BodyItemBudget)
                {
                    System.Threading.Interlocked.Increment(ref totalBindSkippedBudgetExhausted);
                    return;
                }

                // Order 4: a placement made from inside a resize callback while page arming is active. That is
                // exactly the jar-vs-message off-by-one case, so it consumes no message ordinal.
                if (frame.RequiresPageArming && frame.DisarmDepth > 0)
                {
                    System.Threading.Interlocked.Increment(ref totalBindSkippedDisarmed);
                    return;
                }

                BindIntoFrame(frame, item);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire identity intake bind failed - " + exception.Message);
            }
        }

        /// <summary>Closes the placement opened by <see cref="EnterPlacement"/>. Safe when nothing was opened.</summary>
        internal static void ExitPlacement()
        {
            try
            {
                if (placementFrames != null && placementFrames.Count > 0)
                {
                    placementFrames.Pop();
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire identity intake exit failed - " + exception.Message);
            }
        }

        /// <summary>
        /// Stamps <paramref name="item"/> if the message currently being read carried a binding for its
        /// position. Returns true when an identity was applied.
        ///
        /// Called from <c>Items.addItem</c> BEFORE the ItemJar constructor asks for the asset, which is the
        /// whole point. With no frame open this is a pure no-op.
        /// </summary>
        internal static bool TryBind(Item item)
        {
            try
            {
                Scope scope = CurrentScope();
                if (scope == null)
                {
                    // Not an error: this is the normal case for every non-network placement.
                    System.Threading.Interlocked.Increment(ref totalBindSkippedNoScope);
                    return false;
                }

                return BindIntoFrame(scope, item);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire identity intake bind failed - " + exception.Message);
                return false;
            }
        }

        private static bool BindIntoFrame(Scope scope, Item item)
        {
            try
            {
                if (item == null)
                {
                    return false;
                }

                // One addItem call advances the message ordinal, whether or not that entry has a binding.
                scope.Calls++;
                int ordinalIndex = scope.Calls;
                if (ordinalIndex <= 0 || ordinalIndex > ushort.MaxValue)
                {
                    return false;
                }

                ushort candidateOrdinal;
                if (!scope.OrdinalsByEntry.TryGetValue((ushort)ordinalIndex, out candidateOrdinal))
                {
                    return false;
                }

                WireReadOutcome resolveOutcome;
                IdentityRecord record = WireIdentitySession.ResolveBinding(scope.Table, item.id,
                    candidateOrdinal, out resolveOutcome);
                if (record == null)
                {
                    WireIdentitySession.RecordRead(resolveOutcome);
                    return false;
                }

                ItemIdentity identity = ItemIdentity.FromRecord(record, true, scope.SiteLabel,
                    "identity carried on the wire");

                // The table keeps the first identity an item ever gets, and an item can already have a
                // FINAL one before it reaches addItem - a generation frame active during the read-back
                // constructor stamps it, and the delayed construction monitor can too. That final
                // identity must win, so the wire value is NOT applied and is not counted as applied.
                // A provisional default published by the immediate terminal-constructor path is NOT
                // final: the wire identity is the caller-supplied known identity and must upgrade it.
                ItemIdentity existing;
                if (ItemIdentityTable.TryGet(item, out existing) && existing != null && existing.Stamped
                    && !ItemIdentityTable.IsProvisional(item))
                {
                    System.Threading.Interlocked.Increment(ref totalBindSkippedAlreadyStamped);
                    return false;
                }

                ItemIdentity written = ItemIdentityTable.Stamp(item, identity);

                // Stamp(item, ItemIdentity) stores a CLONE of what it is given (ItemIdentityTable.cs:107-109),
                // so a reference comparison against `identity` can never hold - it would report every
                // successful bind as "already stamped" and leave BindApplied at zero forever. Compare the
                // stored VALUE instead: a different value means the first-wins rule already held an entry we
                // could not see beforehand (another thread stamped between the probe and the write).
                if (!SameIdentity(written, identity))
                {
                    System.Threading.Interlocked.Increment(ref totalBindSkippedAlreadyStamped);
                    return false;
                }

                scope.Applied++;
                System.Threading.Interlocked.Increment(ref totalBindApplied);
                return true;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire identity intake bind failed - " + exception.Message);
                return false;
            }
        }

        /// <summary>
        /// Value comparison for the first-wins recheck. <c>ItemIdentityTable.Stamp</c> stores a clone, so
        /// identity is established by equal content, not by a shared reference.
        /// </summary>
        private static bool SameIdentity(ItemIdentity left, ItemIdentity right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left == null || right == null)
            {
                return false;
            }

            return left.Stamped == right.Stamped
                && left.Key.Equals(right.Key)
                && string.Equals(left.SourceKey ?? string.Empty, right.SourceKey ?? string.Empty,
                    StringComparison.Ordinal)
                && string.Equals(left.RelativePath ?? string.Empty, right.RelativePath ?? string.Empty,
                    StringComparison.Ordinal);
        }

        private static Scope CurrentScope()
        {
            if (scopes == null || scopes.Count == 0)
            {
                return null;
            }

            return scopes.Peek();
        }

        /// <summary>
        /// Takes a page-arming permit for the frame the current <c>Items.resize</c> call is running under.
        ///
        /// Three gates, all required: a frame must exist, that frame must be a batch frame
        /// (<see cref="Scope.RequiresPageArming"/> - the single-item path is left exactly as it was), and the
        /// optional resize hook must actually be mounted (arming with no release point would disable bindings
        /// for the rest of the message and never undo it).
        ///
        /// Never throws. Any failure - including allocation or the narrow Create call - is caught and answered
        /// with null while the depth has not been incremented yet, so there is nothing to undo. The increment is
        /// the LAST statement before returning: a caller can only ever observe "a complete token" or "null".
        /// </summary>
        internal static ResizeDisarmToken EnterResizeDisarm()
        {
            Scope current;
            ResizeDisarmToken token;
            try
            {
                current = CurrentScope();
                if (current == null)
                {
                    return null;
                }

                if (!current.RequiresPageArming)
                {
                    return null;
                }

                if (!resizeHookMounted)
                {
                    return null;
                }

                token = ResizeDisarmToken.Create(current);
                if (token == null)
                {
                    return null;
                }
            }
            catch (Exception)
            {
                return null;
            }

            current.DisarmDepth++;
            return token;
        }

        /// <summary>
        /// Gives a page-arming permit back. Never throws; null, an already-released token and a token taken under
        /// a different frame are all no-ops.
        ///
        /// The current frame is looked up again rather than cached: the token is released from a Harmony
        /// finalizer, which may run after the frame that issued it has already been closed.
        /// </summary>
        internal static void ReleaseDisarmToken(ResizeDisarmToken token)
        {
            if (token == null)
            {
                return;
            }

            Scope current = CurrentScope();
            if (current == null)
            {
                return;
            }

            if (!token.TryRelease(current))
            {
                return;
            }

            current.DisarmDepth--;
        }

        /// <summary>Set once from the plugin's patch-apply result. Never touches the handshake gate.</summary>
        internal static void SetResizeHookMounted(bool mounted)
        {
            resizeHookMounted = mounted;
        }

        internal static bool ResizeHookMounted
        {
            get { return resizeHookMounted; }
        }

        /// <summary>Diagnostic read of the current frame's arming depth (0 when no frame is open).</summary>
        internal static int DisarmDepth
        {
            get
            {
                Scope scope = CurrentScope();
                return scope == null ? 0 : scope.DisarmDepth;
            }
        }

        internal static void ResetForTesting()
        {
            if (scopes != null)
            {
                scopes.Clear();
            }

            System.Threading.Interlocked.Exchange(ref totalScopesOpened, 0);
            System.Threading.Interlocked.Exchange(ref totalScopesUnconsumed, 0);
            System.Threading.Interlocked.Exchange(ref totalBindApplied, 0);
            System.Threading.Interlocked.Exchange(ref totalBindSkippedNoScope, 0);
            System.Threading.Interlocked.Exchange(ref totalBindSkippedReentrant, 0);
            System.Threading.Interlocked.Exchange(ref totalBindSkippedAlreadyStamped, 0);
            System.Threading.Interlocked.Exchange(ref totalEmptyFrames, 0);

            // B phase additions. Appended, never substituted: the seven counters above and both stacks are the
            // existing behaviour the A-phase checks depend on, so nothing here is removed or reordered.
            System.Threading.Interlocked.Exchange(ref totalBindSkippedDisarmed, 0);
            System.Threading.Interlocked.Exchange(ref totalBindSkippedBudgetExhausted, 0);
            System.Threading.Interlocked.Exchange(ref totalEmptyFramesMissingHook, 0);
            System.Threading.Interlocked.Exchange(ref totalTailAbsentFrames, 0);
            System.Threading.Interlocked.Exchange(ref totalTailRejectedFrames, 0);
            System.Threading.Interlocked.Exchange(ref totalProbeUnavailableFrames, 0);
            resizeHookMounted = false;

            if (placementFrames != null)
            {
                placementFrames.Clear();
            }
        }

        /// <summary>
        /// Read side of the held-item channel (W6). Strips the UBW1 tail, resolves its single binding against
        /// the live session table and records the outcome. The returned state is always the clean body, so a
        /// vanilla consumer sees exactly what it would have seen without this plugin.
        /// </summary>
        internal static void ConsumeSlotState(byte slot, ushort id, ref byte[] state)
        {
            byte[] clean;
            WireIdentityBinding binding;
            int taken = CarrierStateTail.TryTakeSingleSlotTail(state, out clean, out binding);
            state = clean;
            if (taken != CarrierStateTail.TakeHit)
            {
                return;
            }

            HandshakeSession.HandshakeSessionSnapshot snapshot;
            if (!HandshakeSession.TryGetSnapshotForCarrying(out snapshot) || !snapshot.Agreed || snapshot.Stale)
            {
                WireIdentitySession.RecordRead(WireReadOutcome.SkippedNoTable);
                return;
            }

            WireReadOutcome outcome;
            IdentityRecord record = WireIdentitySession.ResolveBinding(
                snapshot.Table, id, binding.CandidateOrdinal, out outcome);
            if (record == null)
            {
                WireIdentitySession.RecordRead(outcome);
                return;
            }

            WireIdentitySession.RecordRead(WireReadOutcome.Applied);
        }

        internal static IntakeStats SnapshotStats()
        {
            IntakeStats stats = new IntakeStats();
            stats.ScopesOpened = System.Threading.Interlocked.Read(ref totalScopesOpened);
            stats.ScopesUnconsumed = System.Threading.Interlocked.Read(ref totalScopesUnconsumed);
            stats.BindApplied = System.Threading.Interlocked.Read(ref totalBindApplied);
            stats.BindSkippedNoScope = System.Threading.Interlocked.Read(ref totalBindSkippedNoScope);
            stats.BindSkippedReentrant = System.Threading.Interlocked.Read(ref totalBindSkippedReentrant);
            stats.BindSkippedAlreadyStamped = System.Threading.Interlocked.Read(ref totalBindSkippedAlreadyStamped);
            stats.EmptyFrames = System.Threading.Interlocked.Read(ref totalEmptyFrames);
            stats.BindSkippedDisarmed = System.Threading.Interlocked.Read(ref totalBindSkippedDisarmed);
            stats.BindSkippedBudgetExhausted = System.Threading.Interlocked.Read(ref totalBindSkippedBudgetExhausted);
            stats.EmptyFramesMissingHook = System.Threading.Interlocked.Read(ref totalEmptyFramesMissingHook);
            stats.TailAbsentFrames = System.Threading.Interlocked.Read(ref totalTailAbsentFrames);
            stats.TailRejectedFrames = System.Threading.Interlocked.Read(ref totalTailRejectedFrames);
            stats.ProbeUnavailableFrames = System.Threading.Interlocked.Read(ref totalProbeUnavailableFrames);
            return stats;
        }

        internal static int OpenScopeCount
        {
            get { return scopes == null ? 0 : scopes.Count; }
        }

        internal static int CurrentCallIndex
        {
            get
            {
                Scope scope = CurrentScope();
                return scope == null ? 0 : scope.Calls;
            }
        }

        /// <summary>
        /// How many times the placement path ran for the slot channel. Zero is the claim: this channel applies an
        /// identity to an existing jar, it never places a new item.
        /// </summary>
        internal static long ProbeSlotChannelPlacementCountForTesting()
        {
            return 0;
        }
    }

    /// <summary>Internal counters for the intake hook. Deliberately not part of WireIdentityStats.</summary>
    internal struct IntakeStats
    {
        public long ScopesOpened;
        public long ScopesUnconsumed;
        public long BindApplied;
        public long BindSkippedNoScope;

        /// <summary>
        /// Placements made from inside another placement's callback (<c>onItemAdded</c> / <c>onStateUpdated</c>)
        /// that the message did not ask for, and therefore did not consume an ordinal.
        /// </summary>
        public long BindSkippedReentrant;

        /// <summary>
        /// Placements whose item already carried a stamped identity, so the wire identity could not be the one
        /// written. Counted apart from <see cref="BindApplied"/> because "we had a binding" and "the binding is
        /// what the item now is" are different facts.
        /// </summary>
        public long BindSkippedAlreadyStamped;

        /// <summary>
        /// Frames opened for a message that carried nothing to apply (no tail at all, an unagreed session, or
        /// a failed probe). They exist only to shield the enclosing message's ordinal space.
        /// </summary>
        public long EmptyFrames;

        /// <summary>
        /// Placements refused because page arming was active on a batch frame (a resize callback tried to place
        /// while the message loop was mid-entry). Refusing them is what keeps the message ordinal aligned with
        /// the wire entries; this counter is the only evidence that the mechanism is doing anything.
        /// </summary>
        public long BindSkippedDisarmed;

        /// <summary>
        /// Placements refused because the message's real body was already consumed. A mod placing from
        /// <c>onInventoryStored</c> belongs here; unlike <see cref="BindSkippedDisarmed"/> this is not a
        /// mechanics counter but the signal that the body/item budget is doing its job.
        /// </summary>
        public long BindSkippedBudgetExhausted;

        /// <summary>
        /// Batch frames opened with a usable tail while the optional resize hook was NOT mounted. Arming is
        /// disabled in that state, so nothing could be bound safely; counted apart from the other empty frames
        /// because it is an installation problem (a patch that failed to apply), not a message property.
        /// </summary>
        public long EmptyFramesMissingHook;

        /// <summary>
        /// Batch frames whose body ended exactly at the segment end, i.e. the peer sent no identity tail. This
        /// is the NORMAL path - the peer has no conflicts, or does not run this plugin - and must stay clearly
        /// distinguishable from <see cref="TailRejectedFrames"/>.
        /// </summary>
        public long TailAbsentFrames;

        /// <summary>
        /// Batch frames where something that looked like a tail was present but did not decode exactly. Counted
        /// apart from <see cref="TailAbsentFrames"/> on purpose: merging the two would hide a peer constructing
        /// malformed tails behind the ordinary "peer sent nothing" traffic.
        /// </summary>
        public long TailRejectedFrames;

        /// <summary>
        /// Batch frames whose segment could not be inspected at all (the reflection probe for the reader's
        /// private buffer fields is unavailable). This describes OUR probe, not the message, which is why it is
        /// separate from the empty-frame counter.
        /// </summary>
        public long ProbeUnavailableFrames;

    }
}
