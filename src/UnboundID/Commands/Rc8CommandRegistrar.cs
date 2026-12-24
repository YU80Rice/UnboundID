using System;
using System.Collections.Generic;
using SDG.Unturned;

namespace UnboundID.Commands
{
    /// <summary>
    /// Registers /id alongside /unboundid using the existing Commander semantics. If another
    /// command already owns the id name, only log and skip: never override or steal it. This
    /// registrar never changes command permissions.
    /// </summary>
    internal static class Rc8CommandRegistrar
    {
        private static readonly object SyncRoot = new object();

        internal static string LastFailure { get; private set; }

        internal static bool IsRegistered()
        {
            lock (SyncRoot)
            {
                return IsRegisteredLocked();
            }
        }

        internal static bool EnsureRegistered()
        {
            lock (SyncRoot)
            {
                try
                {
                    List<Command> commands = Commander.commands;
                    if (commands == null)
                    {
                        LastFailure = "Commander.commands is null (Commander.init has not run yet)";
                        return false;
                    }
                    if (IsRegisteredLocked())
                    {
                        return true;
                    }
                    for (int index = 0; index < commands.Count; index++)
                    {
                        Command existing = commands[index];
                        if (existing == null) continue;
                        string name = existing.command;
                        if (string.Equals(name, "id", StringComparison.OrdinalIgnoreCase))
                        {
                            LastFailure = "id command already registered by " + existing.GetType().FullName + "; RC8 /id will not override it";
                            UnboundIDPlugin.SafeLogWarning(LastFailure);
                            return false;
                        }
                    }
                    Commander.register(new IdCommand());
                    LastFailure = null;
                    return true;
                }
                catch (Exception exception)
                {
                    LastFailure = "Registering the id command failed: " + exception.Message;
                    UnboundIDPlugin.SafeLogWarning(LastFailure);
                    return false;
                }
            }
        }

        private static bool IsRegisteredLocked()
        {
            try
            {
                List<Command> commands = Commander.commands;
                if (commands == null) return false;
                for (int index = 0; index < commands.Count; index++)
                {
                    if (commands[index] is IdCommand) return true;
                }
            }
            catch (Exception exception)
            {
                LastFailure = "Reading Commander.commands failed: " + exception.Message;
            }
            return false;
        }
    }
}
