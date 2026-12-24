using System;
using System.Globalization;
using SDG.Unturned;

namespace UnboundID.Identity
{
    internal static class MapSourceKeyResolver
    {
        internal static string BuildFromPublishedFileId(ulong publishedFileId, bool isFromWorkshop)
        {
            if (!isFromWorkshop || publishedFileId == 0UL)
            {
                return null;
            }

            return "workshop:" + publishedFileId.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Builds the map referencer source key for map-owned entries.
        /// Workshop maps keep workshop:&lt;publishedFileId&gt;. A local (non-workshop) map with a
        /// non-empty name uses the same origin key the index assigns to its Map origin:
        /// "origin:" + SourceKeyResolver.NormalizeName("Map \"" + levelInfo.name + "\"").
        /// Empty/null names return null as an explicit fail-closed exception; whitespace names
        /// ("   ") are non-empty and keep the quoted Map "   " form. BuildFromPublishedFileId is
        /// unchanged (r3-b3-18 contract).
        /// </summary>
        internal static string Build(LevelInfo levelInfo)
        {
            if (levelInfo == null)
            {
                return null;
            }

            try
            {
                if (levelInfo.isFromWorkshop && levelInfo.publishedFileId != 0UL)
                {
                    return BuildFromPublishedFileId(levelInfo.publishedFileId, levelInfo.isFromWorkshop);
                }

                if (!levelInfo.isFromWorkshop && levelInfo.publishedFileId == 0UL
                    && !string.IsNullOrEmpty(levelInfo.name))
                {
                    return "origin:" + SourceKeyResolver.NormalizeName("Map \"" + levelInfo.name + "\"");
                }

                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
