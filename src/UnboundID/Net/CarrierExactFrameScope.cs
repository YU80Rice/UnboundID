using System;
using System.Threading;

namespace UnboundID.Net
{
    /// <summary>
    /// Accounting for exact generation frame delivery scopes (design §6.4.4 hard rule 2: one slot, one frame,
    /// depth goes outer+1 then back to outer).
    ///
    /// The real frame lives in AssetsQueryInterceptor; this type only counts what the delivery points did, so a
    /// test can assert the depth sequence without reaching into the interceptor's private stack.
    /// </summary>
    internal static class CarrierExactFrameScope
    {
        private static long totalOpened;
        private static long totalHits;
        private static long totalMissed;
        private static long totalGenerationDrift;

        [ThreadStatic]
        private static int activeDepth;

        [ThreadStatic]
        private static int peakDepth;

        internal static long TotalOpened
        {
            get { return Interlocked.Read(ref totalOpened); }
        }

        internal static long TotalHits
        {
            get { return Interlocked.Read(ref totalHits); }
        }

        internal static long TotalMissed
        {
            get { return Interlocked.Read(ref totalMissed); }
        }

        internal static long TotalGenerationDrift
        {
            get { return Interlocked.Read(ref totalGenerationDrift); }
        }

        /// <summary>How many delivery frames this thread currently holds. Zero outside a delivery point.</summary>
        internal static int ActiveDepth
        {
            get { return activeDepth; }
        }

        /// <summary>Highest depth this thread reached since the last reset.</summary>
        internal static int PeakDepth
        {
            get { return peakDepth; }
        }

        internal static void RecordOpened()
        {
            Interlocked.Increment(ref totalOpened);
        }

        internal static void RecordHit()
        {
            Interlocked.Increment(ref totalHits);
        }

        internal static void RecordMissed()
        {
            Interlocked.Increment(ref totalMissed);
        }

        internal static void RecordGenerationDrift()
        {
            Interlocked.Increment(ref totalGenerationDrift);
        }

        /// <summary>
        /// Enters one delivery frame. Returns the depth after entering, so the caller can assert it only ever
        /// moves by one; the real frame open/close is the wrapper's business.
        /// </summary>
        internal static int Enter()
        {
            activeDepth++;
            if (activeDepth > peakDepth)
            {
                peakDepth = activeDepth;
            }

            return activeDepth;
        }

        internal static void Exit()
        {
            if (activeDepth > 0)
            {
                activeDepth--;
            }
        }

        internal static void ResetForTesting()
        {
            Interlocked.Exchange(ref totalOpened, 0);
            Interlocked.Exchange(ref totalHits, 0);
            Interlocked.Exchange(ref totalMissed, 0);
            Interlocked.Exchange(ref totalGenerationDrift, 0);
            activeDepth = 0;
            peakDepth = 0;
        }
    }
}
