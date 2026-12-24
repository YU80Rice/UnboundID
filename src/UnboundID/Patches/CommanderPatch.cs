using System;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Commands;
using UnboundID.Diagnostics;

namespace UnboundID.Patches
{
    /// <summary>
    /// Commander.init() rebuilds the command list from scratch (Command/Commander.cs:94-96), which
    /// would drop a command registered from plugin Awake. The postfix re-registers it, so the
    /// command survives the vanilla initialization regardless of plugin load order.
    /// </summary>
    [HarmonyPatch(typeof(Commander), "init", new Type[0])]
    internal static class CommanderInitPatch
    {
        [HarmonyPostfix]
        internal static void Postfix()
        {
            try
            {
                if (!UnboundIdCommandRegistrar.EnsureRegistered())
                {
                    UnboundIDPlugin.SafeLogWarning("unboundid command could not be registered after Commander.init: " + UnboundIdCommandRegistrar.LastFailure);
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("Commander.init postfix failed (unboundid): " + exception);
            }

            try
            {
                if (!Rc8CommandRegistrar.EnsureRegistered())
                {
                    if (!string.IsNullOrEmpty(Rc8CommandRegistrar.LastFailure))
                    {
                        UnboundIDPlugin.SafeLogWarning("id command could not be registered after Commander.init: " + Rc8CommandRegistrar.LastFailure);
                    }
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("Commander.init postfix failed (id): " + exception);
            }
        }
    }
}
