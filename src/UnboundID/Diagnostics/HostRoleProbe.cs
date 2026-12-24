using System;
using System.Reflection;
using SDG.Unturned;

namespace UnboundID.Diagnostics
{
    /// <summary>
    /// Cross-SKU answer to "is this process the dedicated server?".
    ///
    /// The two builds ship different members for the same fact: the U3DS server assembly compiles
    /// Dedicator.IsDedicatedServer as a static literal field with no getter, while the client assembly
    /// exposes it as a static property getter. A direct C# reference therefore emits a MemberRef for a
    /// member that does not exist on the other SKU and the JIT fails at first use, so the read has to
    /// go through reflection on both paths (same contract as ReportFormatter.DescribeHost).
    ///
    /// The answer decides whether carrier wire channels may carry UnboundID token bytes at all: a
    /// dedicated server sends those messages to remote peers that may not run the plugin, so nothing
    /// may be appended there. Non-dedicated processes only ever loop back into themselves, which is
    /// where the token round-trip is closed.
    /// </summary>
    internal static class HostRoleProbe
    {
        internal const int RoleUnknown = 0;
        internal const int RoleClient = 1;
        internal const int RoleDedicatedServer = 2;
        internal const int RoleUnsupported = 3;

        /// <summary>Test seam: replays every Dedicator member shape without touching the real game type.</summary>
        internal static Type DedicatorTypeOverride = null;

        private static volatile int cachedRole = RoleUnknown;

        /// <summary>Clears the cached answer so a test override takes effect immediately.</summary>
        internal static void ResetCacheForTesting()
        {
            cachedRole = RoleUnknown;
        }

        /// <summary>
        /// True only when the process is known to be a dedicated server. An unreadable or unsupported
        /// Dedicator shape answers false so the plugin keeps its existing single-process behaviour
        /// instead of silently muting a channel it cannot classify.
        /// </summary>
        internal static bool IsDedicatedServer()
        {
            int role = ResolveRole();
            return role == RoleDedicatedServer;
        }

        internal static int ResolveRole()
        {
            Type overrideType = DedicatorTypeOverride;
            if (overrideType != null)
            {
                return Classify(overrideType);
            }

            int cached = cachedRole;
            if (cached != RoleUnknown)
            {
                return cached;
            }

            int resolved = Classify(typeof(Dedicator));
            cachedRole = resolved;
            return resolved;
        }

        private static int Classify(Type dedicatorType)
        {
            bool isDedicated;
            try
            {
                if (!ReportFormatter.TryReadIsDedicatedServer(dedicatorType, out isDedicated))
                {
                    return dedicatorType == null ? RoleUnknown : RoleUnsupported;
                }
            }
            catch (Exception)
            {
                // A shape the host refuses to answer (throwing getter, unloaded dependency) is not a
                // dedicated server verdict: answer unknown so callers keep their previous behaviour.
                return RoleUnsupported;
            }

            return isDedicated ? RoleDedicatedServer : RoleClient;
        }
    }
}
