using System;
using SDG.Unturned;

namespace UnboundID.Diagnostics
{
    /// <summary>
    /// Registers the console command. Commander.init() replaces Commander.commands with a fresh
    /// list (Command/Commander.cs:94-96), so registration must happen after that call; this type
    /// is therefore invoked from plugin Awake and again from a Commander.init postfix.
    /// </summary>
    internal static class UnboundIdCommandRegistrar
    {
        private static readonly object SyncRoot = new object();

        public static string LastFailure { get; private set; }

        public static bool IsRegistered()
        {
            try
            {
                System.Collections.Generic.List<Command> commands = Commander.commands;
                if (commands == null)
                {
                    return false;
                }

                for (int index = 0; index < commands.Count; index++)
                {
                    if (commands[index] is UnboundIdCommand)
                    {
                        return true;
                    }
                }
            }
            catch (Exception exception)
            {
                LastFailure = "Reading Commander.commands failed: " + exception;
            }

            return false;
        }

        public static bool EnsureRegistered()
        {
            lock (SyncRoot)
            {
                try
                {
                    if (Commander.commands == null)
                    {
                        LastFailure = "Commander.commands is null (Commander.init has not run yet)";
                        return false;
                    }

                    if (IsRegistered())
                    {
                        return true;
                    }

                    Commander.register(new UnboundIdCommand());
                    LastFailure = null;
                    return true;
                }
                catch (Exception exception)
                {
                    LastFailure = "Registering the unboundid command failed: " + exception;
                    UnboundIDPlugin.SafeLogWarning(LastFailure);
                    return false;
                }
            }
        }
    }
}
