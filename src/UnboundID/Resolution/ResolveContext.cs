using System.Collections.Generic;

namespace UnboundID.Resolution
{
    /// <summary>
    /// Supplies the set of source keys a given source depends on.
    /// P2-1 deliberately ships only this interface plus NullDependencyProvider:
    /// filling it from Steam children (published file detail / UGC dependency queries) needs
    /// Steamworks initialization and network access, neither of which has been verified inside the
    /// Unturned client / dedicated server runtime yet. That belongs to a later phase, so the resolver
    /// already accepts the signal while only the provider implementation changes later.
    /// </summary>
    internal interface IDependencyProvider
    {
        /// <summary>
        /// Returns the source keys that <paramref name="sourceKey"/> depends on.
        /// Implementations must never return null; return an empty collection when nothing is known.
        /// A null source key means the caller is unknown and should yield an empty collection.
        /// </summary>
        IReadOnlyCollection<string> GetDependencySourceKeys(string sourceKey);
    }

    /// <summary>
    /// Default dependency provider: reports no known dependencies, so the dependency signal never fires.
    /// Used by the console command and the self test until the Steam children query is validated.
    /// </summary>
    internal sealed class NullDependencyProvider : IDependencyProvider
    {
        public static readonly NullDependencyProvider Instance = new NullDependencyProvider();

        private static readonly string[] NoKeys = new string[0];

        public IReadOnlyCollection<string> GetDependencySourceKeys(string sourceKey)
        {
            return NoKeys;
        }
    }

    /// <summary>
    /// Everything the resolver knows about the reference site: the asset that contains the bare id.
    /// Every field is optional; a missing signal is removed instead of guessed.
    /// </summary>
    internal sealed class ResolveContext
    {
        /// <summary>Source key of the asset doing the referencing; null or empty means unknown.</summary>
        public string CallerSourceKey;

        /// <summary>Whether the referencing asset is a map (groundwork for map spawn table references).</summary>
        public bool CallerIsMap;

        /// <summary>Optional dependency lookup; null means the dependency signal is unavailable.</summary>
        public IDependencyProvider Dependencies;
    }
}
