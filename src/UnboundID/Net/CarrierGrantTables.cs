using System;
using System.Collections.Generic;
using SDG.Unturned;
using UnboundID.Carriers;

namespace UnboundID.Net
{
    /// <summary>
    /// The three network-entry grant tables (design §6.4.4 "授权位置" column). A network entry writes WHAT it
    /// is authorised to deliver; the consumption point asks here before it hands anything over. The entry
    /// never pushes a generation frame and never writes a byte - it only records a fact.
    ///
    /// The table is per-thread and per-call: each entry prefix opens a level, the matching finalizer clears
    /// exactly that level. Nothing survives its own call, so a stale grant can never be handed to a later
    /// message.
    /// </summary>
    internal static class CarrierGrantTables
    {
        internal sealed class Grant
        {
            internal readonly ushort Id;
            internal readonly ItemIdentity Identity;
            internal readonly ItemAsset ExpectedAsset;
            internal readonly int Generation;

            /// <summary>
            /// Design §7.7.0 #10b: the storage that scoped this grant, or null for an unscoped one.
            ///
            /// Typed as object on purpose. InteractableStorage implements .NET Standard 2.1 default interface
            /// methods, which the desktop CLR 4.7.2 cannot load - naming it as a FIELD type would make every
            /// Grant fail to load in the offline harness (and on any non-Unity host). The identity comparison
            /// only ever needs ReferenceEquals, so the static type buys nothing.
            /// </summary>
            internal readonly object TargetStorage;

            /// <summary>
            /// Design §7.7.0 #10b/#10c: the Item #10b actually constructed under this grant. Mutable because the
            /// grant is written by the network entry and the binding is added later by the delivery hop.
            /// </summary>
            internal Item BoundItem;

            internal Grant(ushort id, ItemIdentity identity, ItemAsset expectedAsset, int generation,
                object targetStorage)
            {
                Id = id;
                Identity = identity;
                ExpectedAsset = expectedAsset;
                Generation = generation;
                TargetStorage = targetStorage;
            }
        }

        /// <summary>
        /// Design §7.3 / §7.7.0 #15: one mannequin slot ticket. Keyed by the real clothes reference plus slot
        /// plus the authorised id - an id-only key cannot tell two slots that share a bodyId apart.
        /// </summary>
        internal sealed class SlotGrant
        {
            internal readonly HumanClothes Clothes;
            internal readonly int Slot;
            internal readonly ushort AuthorizedId;
            internal readonly ItemIdentity Identity;
            internal readonly ItemAsset ExpectedAsset;
            internal readonly int Generation;

            internal SlotGrant(HumanClothes clothes, int slot, ushort authorizedId,
                ItemIdentity identity, ItemAsset expectedAsset, int generation)
            {
                Clothes = clothes;
                Slot = slot;
                AuthorizedId = authorizedId;
                Identity = identity;
                ExpectedAsset = expectedAsset;
                Generation = generation;
            }
        }

        internal sealed class GrantLevel
        {
            internal readonly List<Grant> Grants = new List<Grant>();
            internal readonly List<SlotGrant> SlotGrants = new List<SlotGrant>();
        }

        [ThreadStatic]
        private static List<GrantLevel> levels;

        private static List<GrantLevel> Levels()
        {
            if (levels == null)
            {
                levels = new List<GrantLevel>(2);
            }

            return levels;
        }

        private static GrantLevel TopLevel()
        {
            List<GrantLevel> stack = Levels();
            return stack.Count == 0 ? null : stack[stack.Count - 1];
        }

        /// <summary>Opens one grant level for a single network entry call.</summary>
        internal static GrantLevel OpenLevel()
        {
            GrantLevel level = new GrantLevel();
            Levels().Add(level);
            return level;
        }

        /// <summary>Closes exactly the level that was opened, restoring any outer level untouched.</summary>
        internal static void CloseLevel(GrantLevel level)
        {
            if (level == null)
            {
                return;
            }

            List<GrantLevel> stack = Levels();
            int top = stack.Count - 1;
            if (top >= 0 && ReferenceEquals(stack[top], level))
            {
                stack.RemoveAt(top);
            }
        }

        /// <summary>Records what this call is authorised to deliver. Entries with no identity are not recorded.</summary>
        internal static void Record(ushort id, ItemIdentity identity, ItemAsset expectedAsset)
        {
            if (identity == null || id == 0)
            {
                return;
            }

            GrantLevel level = TopLevel();
            if (level == null)
            {
                return;
            }

            level.Grants.Add(new Grant(id, identity, expectedAsset, 0, null));
        }

        /// <summary>
        /// The consumption-point lookup. Only the caller's own level is consulted, and only for the id it asked
        /// about - there is no "most recent" fallback. Returns false when nothing is authorised, which makes the
        /// wrapper run the vanilla call untouched.
        /// </summary>
        internal static bool TryTakeAuthorised(ushort id, out ItemIdentity identity, out ItemAsset expectedAsset)
        {
            identity = null;
            expectedAsset = null;
            GrantLevel level = TopLevel();
            if (level == null)
            {
                return false;
            }

            for (int i = 0; i < level.Grants.Count; i++)
            {
                Grant grant = level.Grants[i];
                if (grant.Id != id || grant.Identity == null)
                {
                    continue;
                }

                identity = grant.Identity;
                expectedAsset = grant.ExpectedAsset;
                return true;
            }

            return false;
        }

        // ============================================================================================
        // Design §7.7.0 #10b / #10c: the two-hop display handover.
        //   Hop 1 (#10b, setDisplay) knows the storage and the id -> storage-scoped grant.
        //   Hop 2 (#10c, refreshDisplay) has only the Item -> must bind back to THAT SAME grant.
        // ============================================================================================

        /// <summary>Records a grant scoped to one storage instance (design §7.7.0 #10b).</summary>
        internal static void RecordForStorage(ushort id, ItemIdentity identity, ItemAsset expectedAsset,
            object storage, int generation)
        {
            if (identity == null || id == 0)
            {
                return;
            }

            GrantLevel level = TopLevel();
            if (level == null)
            {
                return;
            }

            level.Grants.Add(new Grant(id, identity, expectedAsset, generation, storage));
        }

        /// <summary>
        /// The storage-aware lookup used by hop 1. A grant that recorded a target storage only matches that
        /// exact instance; an unscoped grant matches any caller.
        /// </summary>
        internal static bool TryTakeAuthorisedForStorage(object storage, ushort id,
            out ItemIdentity identity, out ItemAsset expectedAsset, out Grant selected)
        {
            identity = null;
            expectedAsset = null;
            selected = null;
            GrantLevel level = TopLevel();
            if (level == null)
            {
                return false;
            }

            for (int i = 0; i < level.Grants.Count; i++)
            {
                Grant grant = level.Grants[i];
                if (grant.Id != id || grant.Identity == null)
                {
                    continue;
                }

                // Design §18.2 / DE-ADDENDUM-07 review ①: STRICT instance match. A null TargetStorage must not
                // act as a wildcard - that would let one storage consume an authorisation recorded for another,
                // which is the same same-id-different-source confusion the reference match exists to prevent.
                if (!ReferenceEquals(grant.TargetStorage, storage))
                {
                    continue;
                }

                identity = grant.Identity;
                expectedAsset = grant.ExpectedAsset;
                selected = grant;
                return true;
            }

            return false;
        }

        internal static bool TryTakeAuthorisedForStorage(object storage, ushort id,
            out ItemIdentity identity, out ItemAsset expectedAsset)
        {
            Grant ignored;
            return TryTakeAuthorisedForStorage(storage, id, out identity, out expectedAsset, out ignored);
        }

        /// <summary>
        /// Design §7.7.0 #10b: binds the Item hop 1 just constructed to the SAME ticket it consumed. Takes the
        /// already-selected grant so the binding can never land on a different ticket with the same id.
        /// </summary>
        internal static void BindConstructedItem(Grant selected, Item item)
        {
            if (selected == null || item == null)
            {
                return;
            }

            selected.BoundItem = item;
        }

        /// <summary>
        /// Design §7.7.0 #10c: hop 2 lookup. Both conditions must hold - the exact Item reference and the
        /// generation on the ticket - so a reapply in between invalidates the binding.
        /// </summary>
        internal static bool TryTakeBoundItem(Item item, int currentGeneration,
            out ItemIdentity identity, out ItemAsset expectedAsset)
        {
            identity = null;
            expectedAsset = null;
            if (item == null)
            {
                return false;
            }

            GrantLevel level = TopLevel();
            if (level == null)
            {
                return false;
            }

            for (int i = 0; i < level.Grants.Count; i++)
            {
                Grant grant = level.Grants[i];
                if (grant.Identity == null || !ReferenceEquals(grant.BoundItem, item))
                {
                    continue;
                }

                if (grant.Generation != currentGeneration)
                {
                    return false;
                }

                identity = grant.Identity;
                expectedAsset = grant.ExpectedAsset;
                return true;
            }

            return false;
        }

        // ============================================================================================
        // Design §7.3 / §7.7.0 #15: mannequin slot tickets (four-way key).
        // ============================================================================================

        internal static void RecordSlot(HumanClothes clothes, int slot, ushort authorizedId,
            ItemIdentity identity, ItemAsset expectedAsset, int generation)
        {
            if (clothes == null || identity == null || slot < 0 || slot >= 7 || authorizedId == 0)
            {
                return;
            }

            GrantLevel level = TopLevel();
            if (level == null)
            {
                return;
            }

            level.SlotGrants.Add(new SlotGrant(clothes, slot, authorizedId, identity, expectedAsset, generation));
        }

        /// <summary>
        /// Design §21.1 / §18.5: returns the identity, asset and the TICKET generation. The caller compares the
        /// generation itself and owns frame open/close - this method must not open a frame.
        /// </summary>
        internal static bool TryTakeSlotGrant(HumanClothes clothes, int slot, ushort authorizedId,
            out ItemIdentity identity, out ItemAsset expectedAsset, out int grantGeneration)
        {
            identity = null;
            expectedAsset = null;
            grantGeneration = -1;
            if (clothes == null)
            {
                return false;
            }

            GrantLevel level = TopLevel();
            if (level == null)
            {
                return false;
            }

            for (int i = 0; i < level.SlotGrants.Count; i++)
            {
                SlotGrant grant = level.SlotGrants[i];
                if (!ReferenceEquals(grant.Clothes, clothes))
                {
                    continue;
                }

                if (grant.Slot != slot || grant.AuthorizedId != authorizedId)
                {
                    continue;
                }

                identity = grant.Identity;
                expectedAsset = grant.ExpectedAsset;
                grantGeneration = grant.Generation;
                return true;
            }

            return false;
        }

        internal static void ClearAll()
        {
            Levels().Clear();
        }

        internal static int LevelCount
        {
            get { return Levels().Count; }
        }
    }
}
