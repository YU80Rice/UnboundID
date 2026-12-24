using System.Collections.Generic;
using UnboundID.Identity;

namespace UnboundID.Resolution
{
    /// <summary>
    /// How a bare (type,id) reference was resolved.
    /// Only Unique, SameSource and Dependency name a winner; Ambiguous keeps every candidate and picks none.
    /// </summary>
    internal enum ResolutionKind
    {
        NotFound = 0,
        Unique = 1,
        SameSource = 2,
        Dependency = 3,
        Ambiguous = 4
    }

    /// <summary>
    /// Outcome of one context aware resolution attempt.
    /// Resolved is null for NotFound and Ambiguous; Candidates is never null and keeps the
    /// IdentityIndex (IdentityComparer) order.
    /// </summary>
    internal sealed class ResolutionResult
    {
        private static readonly IdentityRecord[] NoCandidates = new IdentityRecord[0];

        public ResolutionKind Kind;
        public IdentityRecord Resolved;
        public IReadOnlyList<IdentityRecord> Candidates;
        public string Reason;

        public ResolutionResult()
        {
            Candidates = NoCandidates;
        }

        /// <summary>True only when the resolver committed to a single identity.</summary>
        public bool IsConfirmed
        {
            get
            {
                return Kind == ResolutionKind.Unique
                    || Kind == ResolutionKind.SameSource
                    || Kind == ResolutionKind.Dependency;
            }
        }

        public override string ToString()
        {
            return Kind + (Resolved == null ? string.Empty : " -> " + Resolved.IdentityText) + ": " + Reason;
        }
    }
}
