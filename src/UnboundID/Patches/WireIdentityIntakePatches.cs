using System;
using System.Collections.Generic;
using HarmonyLib;
using SDG.NetPak;
using SDG.Unturned;
using UnboundID.Net;

namespace UnboundID.Patches
{
    /// <summary>
    /// Stamps a wire-carried identity onto an item at the exact moment the receiving side places it.
    ///
    /// The hook is <c>Items.addItem(byte, byte, byte, Item)</c>: the single statement the SDK read loops use to
    /// place a received item (<c>PlayerInventory.cs:1084</c> for the single-item message and the inner loop of
    /// <c>:1168-1210</c> / <c>:1118-1160</c> for the batch messages). It runs BEFORE the ItemJar constructor
    /// asks the item for its asset, which is the only point where the correct asset can still decide the jar's
    /// size and therefore which slots get marked occupied.
    ///
    /// The hook never blocks: prefix and finalizer both return void, so a failure cannot drop an item or
    /// change a byte of vanilla behaviour. The refusal power for the connection lives in the handshake, not
    /// here.
    ///
    /// Prefix + finalizer bracket the call rather than a bare prefix, because <c>addItem</c> ends by invoking
    /// <c>onItemAdded</c> and <c>onStateUpdated</c> synchronously, and those may place further items. The
    /// bracket lets the service tell "the message's own placement" from "a placement a callback made while
    /// that one was running": only the former consumes an entry ordinal. A prefix alone cannot see that
    /// difference, and counting the callback's item would shift every later entry of the message by one.
    /// </summary>
    [HarmonyPatch(typeof(Items), "addItem", new Type[] { typeof(byte), typeof(byte), typeof(byte), typeof(Item) })]
    internal static class WireIntakeBindPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(Item item)
        {
            WireIdentityIntake.EnterPlacement(item);
        }

        [HarmonyFinalizer]
        internal static void Finalizer()
        {
            WireIdentityIntake.ExitPlacement();
        }
    }

    /// <summary>
    /// Opens the scope for one inbound single-item message and closes it when the read finishes.
    ///
    /// The scope is pushed in the read method's Prefix and popped in its Finalizer, so it survives exactly one
    /// message: a read that throws still pops (finalizer), and nesting works because the scopes are a stack
    /// (a mod may send during an inventory callback, which re-enters the read path on the same thread).
    /// </summary>
    [HarmonyPatch(typeof(PlayerInventory_NetMethods), "ReceiveItemAdd_Read")]
    internal static class WireIntakeItemAddReadPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(object[] __args, out bool __state)
        {
            __state = false;
            try
            {
                NetPakReader reader = WireIdentityReadScope.ReaderFrom(__args);
                __state = WireIdentityIntake.BeginScope(reader, "wire:ReceiveItemAdd");
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire intake ReceiveItemAdd_Read prefix failed - " + exception.Message);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            try
            {
                WireIdentityIntake.EndScope(__state);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire intake ReceiveItemAdd_Read finalizer failed - " + exception.Message);
            }
        }
    }

    /// <summary>Same scope bracket for the full-inventory message (7 pages, N items).</summary>
    [HarmonyPatch(typeof(PlayerInventory_NetMethods), "ReceiveInventory_Read")]
    internal static class WireIntakeInventoryReadPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(object[] __args, out bool __state)
        {
            __state = false;
            try
            {
                NetPakReader reader = WireIdentityReadScope.ReaderFrom(__args);
                __state = WireIdentityIntake.BeginBulkScope(reader, EBulkKind.Inventory, "wire:ReceiveInventory");
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire intake ReceiveInventory_Read prefix failed - " + exception.Message);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            try
            {
                WireIdentityIntake.EndScope(__state);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire intake ReceiveInventory_Read finalizer failed - " + exception.Message);
            }
        }
    }

    /// <summary>Same scope bracket for the storage/trunk message.</summary>
    [HarmonyPatch(typeof(PlayerInventory_NetMethods), "ReceiveStoraging_Read")]
    internal static class WireIntakeStoragingReadPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(object[] __args, out bool __state)
        {
            __state = false;
            try
            {
                NetPakReader reader = WireIdentityReadScope.ReaderFrom(__args);
                __state = WireIdentityIntake.BeginBulkScope(reader, EBulkKind.Storaging, "wire:ReceiveStoraging");
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire intake ReceiveStoraging_Read prefix failed - " + exception.Message);
            }
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            try
            {
                WireIdentityIntake.EndScope(__state);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("wire intake ReceiveStoraging_Read finalizer failed - " + exception.Message);
            }
        }
    }

    /// <summary>
    /// Reads the <c>NetPakReader</c> out of the generated read method's <c>in ClientInvocationContext</c>
    /// argument.
    ///
    /// Harmony hands us the boxed struct through <c>object[] __args</c>; the box holds a copy of the struct,
    /// but the <c>reader</c> field is a reference, so the reader we get is the reader vanilla is about to read
    /// from (verified with a probe, not assumed).
    /// </summary>
    internal static class WireIdentityReadScope
    {
        internal static NetPakReader ReaderFrom(object[] args)
        {
            if (args == null || args.Length == 0)
            {
                return null;
            }

            ClientInvocationContext context;
            try
            {
                context = (ClientInvocationContext)args[0];
            }
            catch (Exception)
            {
                return null;
            }

            return context.reader;
        }
    }
}
