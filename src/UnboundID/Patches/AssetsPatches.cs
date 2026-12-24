using System;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Index;

namespace UnboundID.Patches
{
    /// <summary>
    /// Observation only. RequestAddSearchLocation is the single entry point every origin uses to
    /// register a directory (Bundles/Assets.cs:1529, called by reload :1542 and the startup
    /// enumerations around :1996-:2334). The prefix records origin -> root so relative paths are
    /// stable; the postfix only marks the index dirty. Neither patch changes arguments, results,
    /// or the vanilla asset registration decision.
    /// </summary>
    [HarmonyPatch(typeof(Assets), "RequestAddSearchLocation", new Type[] { typeof(string), typeof(AssetOrigin) })]
    internal static class RequestAddSearchLocationPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(string absoluteDirectoryPath, AssetOrigin origin)
        {
            try
            {
                IndexService.RememberOriginRoot(origin, absoluteDirectoryPath);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("RequestAddSearchLocation prefix failed: " + exception);
            }
        }

        [HarmonyPostfix]
        internal static void Postfix(string absoluteDirectoryPath, AssetOrigin origin)
        {
            try
            {
                IndexService.MarkDirty("add search location: " + absoluteDirectoryPath);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("RequestAddSearchLocation postfix failed: " + exception);
            }
        }
    }
}
