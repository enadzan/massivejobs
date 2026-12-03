using System;
using System.Collections.Generic;

namespace MassiveJobs.Core
{
    public static class RetryTimeGenerator
    {
        private static readonly Random Rnd = new Random();

        /// <summary>
        /// When to retry a job that failed <paramref name="retryCount"/> times before, counted from <paramref name="fromUtc"/>.
        /// </summary>
        public static DateTime GetNextRetryTime(int retryCount, DateTime fromUtc)
        {
            int randomNum;
            lock (Rnd) { randomNum = Rnd.Next(30); }

            // stolen from Sidekiq :/
            var seconds = Math.Pow(retryCount, 4) + 15 + (randomNum * (retryCount + 1));

            return fromUtc.AddSeconds(seconds);
        }

        /// <summary>
        /// When to retry a job that failed <paramref name="retryCount"/> times before: after
        /// <paramref name="retrySeconds"/>[retryCount] (the last one beyond the list, see <see cref="JobRetryAttribute"/>),
        /// or as <see cref="GetNextRetryTime(int, DateTime)"/> without them.
        /// </summary>
        internal static DateTime GetNextRetryTime(int retryCount, DateTime fromUtc, IReadOnlyList<int>? retrySeconds)
        {
            if (retrySeconds == null || retrySeconds.Count == 0) return GetNextRetryTime(retryCount, fromUtc);

            return fromUtc.AddSeconds(retrySeconds[Math.Min(retryCount, retrySeconds.Count - 1)]);
        }

        /// <summary>
        /// The longest a job waits between its attempts in all, with <paramref name="maxRetries"/> retries: the sum of the
        /// longest delays <see cref="GetNextRetryTime(int, DateTime, IReadOnlyList{int})"/> gives. At most ten years.
        /// </summary>
        internal static TimeSpan GetMaxRetryWait(int maxRetries, IReadOnlyList<int>? retrySeconds = null)
        {
            const double maxSeconds = 10 * 365 * 24 * 3600.0;
            var hasDelays = retrySeconds != null && retrySeconds.Count > 0;

            var seconds = 0.0;
            for (var retryCount = 0; retryCount < maxRetries && seconds < maxSeconds; retryCount++)
            {
                seconds += hasDelays
                    ? retrySeconds![Math.Min(retryCount, retrySeconds.Count - 1)]
                    : Math.Pow(retryCount, 4) + 15 + 29 * (retryCount + 1);
            }

            return TimeSpan.FromSeconds(Math.Min(seconds, maxSeconds));
        }
    }
}
