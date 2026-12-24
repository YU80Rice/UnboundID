using System;
using System.Collections.Generic;
using HarmonyLib;
using SDG.Unturned;

namespace UnboundID.Patches
{
    /// <summary>
    /// Item-aware useable checks for the few callers that still call ItemTool.checkUseable(page, id).
    /// The stack only carries the exact item being checked by an active ServerEquip/bindHotkey/openSelection;
    /// no context means the original vanilla check runs unchanged.
    /// </summary>
    internal static class ItemUseableContext
    {
        private sealed class Frame
        {
            internal byte Page;
            internal Item Item;
            internal ItemAsset Asset;
        }

        [ThreadStatic]
        private static Stack<Frame> frames;

        internal static int DepthForTesting
        {
            get
            {
                Stack<Frame> stack = frames;
                return stack == null ? 0 : stack.Count;
            }
        }

        internal static void ResetForTesting()
        {
            Stack<Frame> stack = frames;
            if (stack != null)
            {
                stack.Clear();
            }
        }

        /// <summary>Same formula as ItemTool.checkUseable, evaluated on the real item asset.</summary>
        internal static bool IsUseable(ItemAsset asset, byte page)
        {
            if (asset == null)
            {
                return false;
            }

            if (!asset.canPlayerEquip)
            {
                return false;
            }

            return asset.slot.canEquipInPage(page);
        }

        internal static bool Push(byte page, Item item, ItemAsset asset)
        {
            if (item == null)
            {
                return false;
            }

            Stack<Frame> stack = frames;
            if (stack == null)
            {
                stack = new Stack<Frame>();
                frames = stack;
            }

            stack.Push(new Frame
            {
                Page = page,
                Item = item,
                Asset = asset
            });
            return true;
        }

        internal static bool PushFromItem(byte page, Item item)
        {
            if (item == null)
            {
                return false;
            }

            ItemAsset asset = null;
            try
            {
                asset = item.GetAsset();
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("Equip useable Item.GetAsset failed - " + exception.Message);
            }

            return Push(page, item, asset);
        }

        internal static void Pop(bool pushed)
        {
            if (!pushed)
            {
                return;
            }

            Stack<Frame> stack = frames;
            if (stack == null || stack.Count == 0)
            {
                return;
            }

            stack.Pop();
        }

        /// <summary>
        /// Returns true when the top context matches exactly (page and item id) and the override owns
        /// the result. No wildcard and no fallback to outer frames: mismatches return false so the
        /// original ItemTool.checkUseable runs. A matched context with null asset is fail-closed.
        /// </summary>
        internal static bool TryEvaluate(byte page, ushort id, out bool usable)
        {
            usable = false;
            Stack<Frame> stack = frames;
            if (stack == null || stack.Count == 0)
            {
                return false;
            }

            Frame top = stack.Peek();
            if (top == null || top.Item == null || top.Page != page || top.Item.id != id)
            {
                return false;
            }

            try
            {
                usable = IsUseable(top.Asset, page);
                return true;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("Equip useable evaluation failed - " + exception.Message);
                usable = false;
                return true;
            }
        }

        /// <summary>ServerEquip Prefix: resolve the exact jar that the vanilla body is about to check.</summary>
        internal static bool PushForServerEquip(PlayerEquipment equipment, byte page, byte x, byte y)
        {
            try
            {
                if (equipment == null)
                {
                    return false;
                }

                if (page >= PlayerInventory.PAGES - 2)
                {
                    return false;
                }

                Player player = equipment.player;
                if (player == null || player.inventory == null)
                {
                    return false;
                }

                byte index = player.inventory.getIndex(page, x, y);
                if (index == byte.MaxValue)
                {
                    return false;
                }

                ItemJar jar = player.inventory.getItem(page, index);
                if (jar == null || jar.item == null)
                {
                    return false;
                }

                return PushFromItem(page, jar.item);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("Equip useable ServerEquip context push failed - " + exception.Message);
                return false;
            }
        }

        /// <summary>bindHotkey Prefix: selected page/jar are already set by openSelection.</summary>
        internal static bool PushForHotkey(byte button)
        {
            try
            {
                if (button < PlayerInventory.SLOTS)
                {
                    return false;
                }

                if (!PlayerDashboardUI.active || !PlayerDashboardInventoryUI.active)
                {
                    return false;
                }

                byte page = PlayerDashboardInventoryUI.selectedPage;
                if (page < PlayerInventory.SLOTS || page >= PlayerInventory.STORAGE)
                {
                    return false;
                }

                ItemJar jar = PlayerDashboardInventoryUI.selectedJar;
                if (jar == null || jar.item == null)
                {
                    return false;
                }

                return PushFromItem(page, jar.item);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("Equip useable bindHotkey context push failed - " + exception.Message);
                return false;
            }
        }

        /// <summary>openSelection Prefix: derive the same jar openSelection:535 will assign to selectedJar.</summary>
        internal static bool PushForOpenSelection(byte page, byte x, byte y)
        {
            try
            {
                if (page < PlayerInventory.SLOTS || page >= PlayerInventory.STORAGE)
                {
                    return false;
                }

                Player player = Player.LocalPlayer;
                if (player == null || player.inventory == null)
                {
                    return false;
                }

                byte index = player.inventory.getIndex(page, x, y);
                if (index == byte.MaxValue)
                {
                    return false;
                }

                ItemJar jar = player.inventory.getItem(page, index);
                if (jar == null || jar.item == null)
                {
                    return false;
                }

                return PushFromItem(page, jar.item);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("Equip useable openSelection context push failed - " + exception.Message);
                return false;
            }
        }
    }

    [HarmonyPatch(typeof(PlayerEquipment), "ServerEquip")]
    internal static class PlayerEquipmentServerEquipUseablePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(PlayerEquipment __instance, byte page, byte x, byte y, out bool __state)
        {
            __state = false;
            try
            {
                __state = ItemUseableContext.PushForServerEquip(__instance, page, x, y);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("PlayerEquipment.ServerEquip equip prefix failed - " + exception.Message);
                __state = false;
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            ItemUseableContext.Pop(__state);
        }
    }

    [HarmonyPatch(typeof(PlayerEquipment), "bindHotkey")]
    internal static class PlayerEquipmentBindHotkeyUseablePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(byte button, out bool __state)
        {
            __state = false;
            try
            {
                __state = ItemUseableContext.PushForHotkey(button);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("PlayerEquipment.bindHotkey equip prefix failed - " + exception.Message);
                __state = false;
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            ItemUseableContext.Pop(__state);
        }
    }

    [HarmonyPatch(typeof(PlayerDashboardInventoryUI), "openSelection")]
    internal static class PlayerDashboardInventoryUIOpenSelectionUseablePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(byte page, byte x, byte y, out bool __state)
        {
            __state = false;
            try
            {
                __state = ItemUseableContext.PushForOpenSelection(page, x, y);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("PlayerDashboardInventoryUI.openSelection equip prefix failed - " + exception.Message);
                __state = false;
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            ItemUseableContext.Pop(__state);
        }
    }

    [HarmonyPatch(typeof(ItemTool), "checkUseable")]
    internal static class ItemToolCheckUseablePatch
    {
        [HarmonyPrefix]
        internal static bool Prefix(byte page, ushort id, ref bool __result)
        {
            try
            {
                bool usable;
                if (ItemUseableContext.TryEvaluate(page, id, out usable))
                {
                    __result = usable;
                    return false;
                }
            }
            catch (Exception exception)
            {
                // Unexpected failure before owning a result: let the original check run.
                UnboundIDPlugin.SafeLogWarning("ItemTool.checkUseable equip prefix failed - " + exception.Message);
            }

            return true;
        }
    }
}
