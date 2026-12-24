using System;
using System.Collections.Generic;
using HarmonyLib;
using SDG.NetPak;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Handshake;
using UnboundID.Net;

namespace UnboundID.Patches
{
    /// <summary>
    /// Remembers the identity of the item about to be written, for the duration of one outbound message.
    ///
    /// The generated write method only receives the legacy id, not the Item, so the identity has to be
    /// collected one frame earlier at the business call site where the ItemJar still exists. Both run
    /// synchronously on the same thread inside one Invoke, which is what makes a thread-static stash safe.
    ///
    /// Cleared on every entry so a message that throws cannot leave an identity behind for the next message
    /// to claim: attributing item A's identity to item B is exactly the silent wrong-source failure this
    /// project exists to prevent.
    /// </summary>
    internal static class WireIdentityOutbound
    {
        [ThreadStatic]
        private static Item pendingItem;

        /// <summary>
        /// True when the inventory that is about to send belongs to the local player (singleplayer or a host
        /// listening to itself). Such a message never crosses the wire, so it must stay byte-identical to
        /// vanilla - see <see cref="WireWriteOutcome.SkippedLocalOwner"/>.
        /// </summary>
        [ThreadStatic]
        private static bool pendingLocalOwner;

        internal static void Remember(Item item)
        {
            Remember(item, false);
        }

        internal static void Remember(Item item, bool isLocalOwner)
        {
            pendingItem = item;
            pendingLocalOwner = isLocalOwner;
        }

        internal static Item Take()
        {
            bool ignoredLocalOwner;
            return Take(out ignoredLocalOwner);
        }

        internal static Item Take(out bool isLocalOwner)
        {
            Item item = pendingItem;
            isLocalOwner = pendingLocalOwner;
            pendingItem = null;
            pendingLocalOwner = false;
            return item;
        }

        internal static void Clear()
        {
            pendingItem = null;
            pendingLocalOwner = false;
        }

        internal static void ResetForTesting()
        {
            Clear();
        }
    }

    /// <summary>
    /// Server side of the inventory item-add channel: remember which Item is being sent.
    ///
    /// <c>PlayerInventory.sendItemAdd</c> is the only caller that reaches <c>ReceiveItemAdd_Write</c> for a
    /// player's own inventory, and it is the last place the ItemJar (and therefore the Item, and therefore
    /// the identity table entry) is still in hand. It is private, which is fine: Harmony binds by type and
    /// name, and the name is unique on the type.
    /// </summary>
    [HarmonyPatch(typeof(PlayerInventory), "sendItemAdd")]
    internal static class WireItemAddSendPrefixPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(PlayerInventory __instance, ItemJar jar)
        {
            try
            {
                WireIdentityOutbound.Clear();
                if (jar != null)
                {
                    WireIdentityOutbound.Remember(jar.item, IsLocalOwner(__instance));
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire sendItemAdd prefix failed - " + exception.Message);
            }
        }

        /// <summary>
        /// True when this inventory belongs to the local player, i.e. singleplayer or the host of a listen
        /// server sending to itself. Vanilla's only caller already guards with the same value, so this is a
        /// second, independent check rather than a restatement: exempting the loopback here keeps a local
        /// message byte-identical to vanilla even if a future caller path drops that guard.
        ///
        /// SCOPE, stated explicitly so nobody later reads this as a general "local traffic" rule: the
        /// exemption covers exactly the boundary vanilla already draws. <c>PlayerInventory.onItemAdded</c>
        /// is the one caller of <c>sendItemAdd</c>, and it gates on
        /// <c>!channel.IsLocalPlayer &amp;&amp; Provider.isServer &amp;&amp; ownerHasInventory</c>. So
        /// <c>IsLocalPlayer</c> here is the same single bit vanilla uses, not a broader notion of "this
        /// machine", and a listen-server player who is NOT the host is unaffected (their channel reports
        /// false, so their messages carry identity as before). Anything vanilla itself would have sent on the
        /// loopback is left byte-identical; nothing else is excluded.
        /// </summary>
        private static bool IsLocalOwner(PlayerInventory inventory)
        {
            if (inventory == null)
            {
                return false;
            }

            SteamChannel channel = inventory.channel;
            return channel != null && channel.IsLocalPlayer;
        }
    }

    /// <summary>
    /// Server side of the inventory item-add channel: append the identity tail to the finished message.
    ///
    /// A Postfix is used rather than a Prefix because the tail must be the LAST thing in the message: the
    /// vanilla writer has to lay down its own fields first, and <c>ClientMethodHandle</c> flushes and sends
    /// only after the write delegate returns. Appending here therefore lands exactly at the end of the
    /// segment, which is where the reader looks.
    ///
    /// When nothing may be carried - no handshake yet, a stale table, no table, no conflict id - this
    /// method appends zero bytes and the message stays byte-identical to vanilla.
    /// </summary>
    [HarmonyPatch(typeof(PlayerInventory_NetMethods), "ReceiveItemAdd_Write")]
    internal static class WireItemAddWritePostfixPatch
    {
        [HarmonyPostfix]
        internal static void Postfix(NetPakWriter writer)
        {
            bool isLocalOwner;
            Item item = WireIdentityOutbound.Take(out isLocalOwner);
            try
            {
                if (writer == null || item == null)
                {
                    return;
                }

                if (isLocalOwner)
                {
                    // Loopback: the message never crosses the wire, so it stays vanilla byte for byte.
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedLocalOwner);
                    return;
                }

                WireWriteOutcome gate;
                HandshakeSessionTable table = WireIdentitySession.TableForCarrying(out gate);
                if (table == null)
                {
                    WireIdentitySession.RecordWrite(gate);
                    return;
                }

                List<Item> single = new List<Item>(1);
                single.Add(item);
                WireWriteOutcome outcome;
                List<WireIdentityBinding> bindings = WireIdentitySession.BuildBindings(
                    table, single, OneBasedSingleEntry, out outcome);
                if (bindings == null)
                {
                    WireIdentitySession.RecordWrite(outcome);
                    return;
                }

                byte[] tail = new byte[WireIdentityTail.TailLengthFor(bindings.Count)];
                int written = WireIdentityTail.TryWrite(tail, 0, bindings);
                if (written <= 0)
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedTooMany);
                    return;
                }

                if (!writer.WriteBytes(tail, written))
                {
                    WireIdentitySession.RecordWrite(WireWriteOutcome.SkippedTooMany);
                    return;
                }

                WireIdentitySession.RecordWrite(WireWriteOutcome.Carried);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire ReceiveItemAdd_Write postfix failed - " + exception.Message);
            }
            finally
            {
                WireIdentityOutbound.Clear();
            }
        }

        private static int OneBasedSingleEntry(int index)
        {
            return 1;
        }
    }
}
