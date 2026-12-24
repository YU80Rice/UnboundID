using System;

namespace UnboundID.Commands
{
    /// <summary>Reason a published index snapshot is or is not usable for RC8 numeric/selector commands.</summary>
    internal enum Rc8ReadinessReason
    {
        Ready = 0,
        NotBuilt = 1,
        EnsureNote = 2,
        Dirty = 3,
        AssetsLoading = 4,
        NoSnapshot = 5,
        LastError = 6,
        EmptyIndex = 7,
        EmptyLive = 8
    }

    internal sealed class Rc8Readiness
    {
        public bool Ready;
        public Rc8ReadinessReason Reason;
        public string Detail;
    }

    /// <summary>
    /// Pure index-freshness gate (blueprint D.2 step 2, F1a/F1b). The caller gathers the live values;
    /// this type only decides. It never resets IndexService.LastError or touches IndexService/Index*.
    /// A failed Rebuild leaves IsDirty=false while LastError is non-empty, and an empty/degraded
    /// build can publish AssetCount==0 with LiveAssetSnapshot.Empty; all three are rejected here.
    /// Recovery happens only when a later successful Rebuild clears LastError and republishes a
    /// non-empty index and live snapshot.
    /// </summary>
    internal static class Rc8IndexReadiness
    {
        internal static Rc8Readiness Evaluate(
            bool built,
            string note,
            bool loading,
            bool isDirty,
            bool snapOk,
            int indexAssetCount,
            int liveCount,
            string lastError)
        {
            if (!built)
            {
                return Result(Rc8ReadinessReason.NotBuilt, "EnsureBuilt returned false");
            }
            if (!string.IsNullOrEmpty(note))
            {
                return Result(Rc8ReadinessReason.EnsureNote, note);
            }
            if (isDirty)
            {
                return Result(Rc8ReadinessReason.Dirty, "IndexService.IsDirty is true");
            }
            if (loading)
            {
                return Result(Rc8ReadinessReason.AssetsLoading, "Assets.isLoading is true");
            }
            if (!snapOk)
            {
                return Result(Rc8ReadinessReason.NoSnapshot, "RuntimeIndexRegistry snapshot is missing");
            }
            if (!string.IsNullOrEmpty(lastError))
            {
                return Result(Rc8ReadinessReason.LastError, lastError);
            }
            if (indexAssetCount <= 0)
            {
                return Result(Rc8ReadinessReason.EmptyIndex, "index.AssetCount is zero");
            }
            if (liveCount <= 0)
            {
                return Result(Rc8ReadinessReason.EmptyLive, "liveAssets.Count is zero");
            }

            return Result(Rc8ReadinessReason.Ready, null);
        }

        private static Rc8Readiness Result(Rc8ReadinessReason reason, string detail)
        {
            return new Rc8Readiness
            {
                Ready = reason == Rc8ReadinessReason.Ready,
                Reason = reason,
                Detail = detail
            };
        }
    }
}
