using System;
using SDG.Unturned;
using UnboundID.Identity;
using UnboundID.Index;

namespace UnboundID.Resolution
{
    /// <summary>
    /// Referencer plumbing shared by the generation entries whose referencer is the loaded map.
    /// Every member is defensive: a generation entry runs on the game's hot paths and must degrade to
    /// vanilla behaviour rather than throw when no level is loaded (main menu, headless harness).
    /// </summary>
    internal static class GenerationContext
    {
        internal static string TryGetMapSourceKey(LevelInfo levelInfo)
        {
            try
            {
                return MapSourceKeyResolver.Build(levelInfo);
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static string TryGetCurrentMapSourceKey()
        {
            try
            {
                return MapSourceKeyResolver.Build(Level.info);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Map referencer context, or null when the current map cannot contribute a stable source key.
        /// A null return keeps the entry on vanilla behaviour instead of guessing.
        /// </summary>
        internal static ResolveContext TryBuildMapContext()
        {
            string sourceKey = TryGetCurrentMapSourceKey();
            if (string.IsNullOrEmpty(sourceKey))
            {
                return null;
            }

            return new ResolveContext
            {
                CallerSourceKey = sourceKey,
                CallerIsMap = true,
                Dependencies = AssetsQueryInterceptor.DefaultDependencyProvider
            };
        }
    }
}
