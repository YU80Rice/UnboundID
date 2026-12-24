using System.Collections.Generic;
using UnboundID.Identity;

namespace UnboundID.Index
{
    /// <summary>
    /// Total order for identity records so the index is independent of asset load order.
    /// Source key first, then the in-source relative path, then GUID/name as tie breakers.
    /// </summary>
    internal sealed class IdentityComparer : IComparer<IdentityRecord>
    {
        public static readonly IdentityComparer Instance = new IdentityComparer();

        public int Compare(IdentityRecord a, IdentityRecord b)
        {
            if (ReferenceEquals(a, b))
            {
                return 0;
            }
            if (a == null)
            {
                return -1;
            }
            if (b == null)
            {
                return 1;
            }

            int comparison = string.CompareOrdinal(a.SourceKey, b.SourceKey);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = string.CompareOrdinal(a.RelativePath, b.RelativePath);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = a.Guid.CompareTo(b.Guid);
            if (comparison != 0)
            {
                return comparison;
            }

            return string.CompareOrdinal(a.Name, b.Name);
        }
    }
}
