using SDG.Unturned;
using UnboundID.Identity;
using UnboundID.Index;

namespace UnboundID.Carriers
{
    /// <summary>
    /// Tooltip-only identity lookup. The side table is authoritative: if it contains an entry, that entry
    /// is used when Stamped, and an unconfirmed entry suppresses attribution entirely. Only when the table
    /// has NO entry for this Item and the legacy id belongs to a conflict group may the live vanilla winner
    /// be resolved for display. This is display evidence only, never a lifetime identity proof, and it never
    /// writes ItemIdentityTable.
    /// </summary>
    internal static class TooltipIdentityResolver
    {
        private static readonly LiveItemIdentitySource DisplaySource = new LiveItemIdentitySource();

        internal static bool TryResolve(Item item, out ItemIdentity identity)
        {
            identity = null;
            if (item == null)
            {
                return false;
            }

            ItemIdentity stored;
            if (ItemIdentityTable.TryGet(item, out stored))
            {
                if (stored == null || !stored.Stamped)
                {
                    // PreservedUnresolved / Corrupted / Unstamped is a recorded fact: do not replace it
                    // with the current winner, otherwise a historical non-winner would be mislabelled.
                    return false;
                }

                identity = stored;
                return true;
            }

            ushort id;
            try
            {
                id = item.id;
            }
            catch
            {
                return false;
            }

            if (id == 0 || !RuntimeIndexRegistry.IsConflictId(EAssetType.ITEM, id))
            {
                return false;
            }

            ItemIdentity fallback;
            if (!DisplaySource.TryResolve(id, out fallback) || fallback == null || !fallback.Stamped)
            {
                return false;
            }

            identity = fallback;
            return true;
        }
    }
}
