using System;
using System.Collections.Generic;
using System.Text;
using SDG.Unturned;
using UnboundID.Identity;
using UnboundID.Index;

namespace UnboundID.Resolution
{
    /// <summary>
    /// Resolves a bare 16 bit asset id in the context of the asset that references it.
    /// Signals are tried from strongest to weakest: a single candidate, the caller's own source,
    /// then a declared dependency. Anything still ambiguous keeps every candidate and never guesses.
    /// The candidate order is exactly the IdentityIndex (IdentityComparer) order.
    /// </summary>
    internal static class ContextResolver
    {
        public static ResolutionResult Resolve(IdentityIndex index, EAssetType type, ushort id, ResolveContext context)
        {
            try
            {
                return ResolveCore(index, type, id, context);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("ContextResolver.Resolve failed for " + type + ":" + id + ": " + exception);
                ResolutionResult failed = new ResolutionResult();
                failed.Kind = ResolutionKind.Ambiguous;
                failed.Reason = "resolution threw " + exception.GetType().Name + ": " + exception.Message;
                return failed;
            }
        }

        private static ResolutionResult ResolveCore(IdentityIndex index, EAssetType type, ushort id, ResolveContext context)
        {
            ResolutionResult result = new ResolutionResult();

            if (index == null)
            {
                result.Kind = ResolutionKind.NotFound;
                result.Reason = "no identity index is available";
                return result;
            }

            List<IdentityRecord> members;
            if (!index.TryGet(new AssetIdKey(type, id), out members) || members == null || members.Count == 0)
            {
                result.Kind = ResolutionKind.NotFound;
                result.Reason = "no identity is registered for " + type + ":" + id;
                return result;
            }

            result.Candidates = members;

            if (members.Count == 1)
            {
                result.Kind = ResolutionKind.Unique;
                result.Resolved = members[0];
                result.Reason = "only one candidate exists: " + Describe(members[0]);
                return result;
            }

            string callerSourceKey = context == null ? null : context.CallerSourceKey;
            bool hasCallerSource = !string.IsNullOrEmpty(callerSourceKey);

            int sameSourceCount = 0;
            IdentityRecord sameSource = null;
            if (hasCallerSource)
            {
                for (int memberIndex = 0; memberIndex < members.Count; memberIndex++)
                {
                    if (string.Equals(members[memberIndex].SourceKey, callerSourceKey, StringComparison.Ordinal))
                    {
                        sameSourceCount++;
                        sameSource = members[memberIndex];
                    }
                }
            }

            if (sameSourceCount == 1)
            {
                result.Kind = ResolutionKind.SameSource;
                result.Resolved = sameSource;
                result.Reason = "caller " + DescribeCaller(context) + " owns exactly one of the "
                    + members.Count + " candidates: " + Describe(sameSource);
                return result;
            }

            if (sameSourceCount > 1)
            {
                result.Kind = ResolutionKind.Ambiguous;
                result.Reason = "同来源内又有 " + sameSourceCount + " 个候选 (caller " + callerSourceKey
                    + "); refusing to pick one of the " + members.Count + " candidates";
                return result;
            }

            IDependencyProvider dependencies = context == null ? null : context.Dependencies;
            int dependencyKeyCount = 0;
            int dependencyCount = 0;
            IdentityRecord dependencyMatch = null;
            string dependencyError = null;

            if (dependencies != null)
            {
                try
                {
                    IReadOnlyCollection<string> dependencyKeys = dependencies.GetDependencySourceKeys(callerSourceKey);
                    HashSet<string> dependencySet = new HashSet<string>(StringComparer.Ordinal);
                    if (dependencyKeys != null)
                    {
                        foreach (string dependencyKey in dependencyKeys)
                        {
                            if (!string.IsNullOrEmpty(dependencyKey))
                            {
                                dependencySet.Add(dependencyKey);
                            }
                        }
                    }

                    dependencyKeyCount = dependencySet.Count;
                    for (int memberIndex = 0; memberIndex < members.Count; memberIndex++)
                    {
                        if (!string.IsNullOrEmpty(members[memberIndex].SourceKey) && dependencySet.Contains(members[memberIndex].SourceKey))
                        {
                            dependencyCount++;
                            dependencyMatch = members[memberIndex];
                        }
                    }
                }
                catch (Exception exception)
                {
                    dependencyError = exception.GetType().Name + ": " + exception.Message;
                    UnboundIDPlugin.SafeLogWarning("ContextResolver dependency lookup failed for caller "
                        + (callerSourceKey ?? "(null)") + ": " + exception);
                }
            }

            if (dependencyError == null && dependencyCount == 1)
            {
                result.Kind = ResolutionKind.Dependency;
                result.Resolved = dependencyMatch;
                result.Reason = "caller " + DescribeCaller(context) + " depends on " + dependencyMatch.SourceKey
                    + " and exactly one of the " + members.Count + " candidates comes from it: " + Describe(dependencyMatch);
                return result;
            }

            result.Kind = ResolutionKind.Ambiguous;
            result.Reason = BuildAmbiguousReason(context, hasCallerSource, sameSourceCount, members.Count,
                dependencies != null, dependencyKeyCount, dependencyCount, dependencyError);
            return result;
        }

        private static string BuildAmbiguousReason(ResolveContext context, bool hasCallerSource, int sameSourceCount,
            int candidateCount, bool hasDependencyProvider, int dependencyKeyCount, int dependencyCount, string dependencyError)
        {
            StringBuilder reason = new StringBuilder();
            reason.Append(candidateCount).Append(" candidates; ");

            if (hasCallerSource)
            {
                reason.Append("caller ").Append(DescribeCaller(context)).Append(" owns ").Append(sameSourceCount).Append(" of them");
            }
            else
            {
                reason.Append("no caller source was supplied");
            }

            reason.Append("; ");

            if (!hasDependencyProvider)
            {
                reason.Append("no dependency provider is available");
            }
            else if (dependencyError != null)
            {
                reason.Append("dependency provider failed (").Append(dependencyError).Append(')');
            }
            else if (dependencyKeyCount == 0)
            {
                reason.Append("dependency lookup returned no sources for caller ").Append(DescribeCaller(context));
            }
            else
            {
                reason.Append("dependency lookup returned ").Append(dependencyKeyCount).Append(" sources and matched ")
                    .Append(dependencyCount).Append(" candidates");
            }

            reason.Append("; no signal selects exactly one candidate, so the reference stays ambiguous");
            return reason.ToString();
        }

        private static string DescribeCaller(ResolveContext context)
        {
            if (context == null || string.IsNullOrEmpty(context.CallerSourceKey))
            {
                return "(no caller source)";
            }

            return context.CallerSourceKey + (context.CallerIsMap ? " (map)" : string.Empty);
        }

        private static string Describe(IdentityRecord record)
        {
            if (record == null)
            {
                return "(null record)";
            }

            return record.SourceKey + " :: " + record.RelativePath + " (" + record.Name + ")";
        }
    }
}
