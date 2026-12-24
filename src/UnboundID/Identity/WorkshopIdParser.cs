using System.Globalization;

namespace UnboundID.Identity
{
    /// <summary>
    /// Extracts the numeric workshop file id from strings Unturned builds for workshop origins.
    /// Format evidence: Bundles/Assets.cs around FindOrAddWorkshopFileOrigin sets
    /// name = $"Workshop File ({workshopFileId})", and Provider/Services/TempSteamworksWorkshop.cs
    /// passes the same id into Assets.load. The legacy origin is named "Workshop File (Legacy)",
    /// so a digit-only payload is required.
    /// </summary>
    internal static class WorkshopIdParser
    {
        public static bool TryParse(string originName, out ulong workshopFileId)
        {
            workshopFileId = 0UL;
            if (string.IsNullOrEmpty(originName))
            {
                return false;
            }

            int close = originName.LastIndexOf(')');
            if (close < 0)
            {
                return false;
            }

            int open = originName.LastIndexOf('(', close);
            if (open < 0 || close - open < 2)
            {
                return false;
            }

            string digits = originName.Substring(open + 1, close - open - 1).Trim();
            if (digits.Length == 0)
            {
                return false;
            }

            for (int index = 0; index < digits.Length; index++)
            {
                if (digits[index] < '0' || digits[index] > '9')
                {
                    return false;
                }
            }

            ulong parsed;
            if (!ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out parsed))
            {
                return false;
            }

            if (parsed == 0UL)
            {
                return false;
            }

            workshopFileId = parsed;
            return true;
        }
    }
}
