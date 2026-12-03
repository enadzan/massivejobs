using System;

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
        /// The longest a job waits between its attempts in all, with <paramref name="maxRetries"/> retries: the sum of the
        /// longest delays <see cref="GetNextRetryTime"/> gives. At most ten years.
        /// </summary>
        internal static TimeSpan GetMaxRetryWait(int maxRetries)
        {
            const double maxSeconds = 10 * 365 * 24 * 3600.0;

            var seconds = 0.0;
            for (var retryCount = 0; retryCount < maxRetries && seconds < maxSeconds; retryCount++)
            {
                seconds += Math.Pow(retryCount, 4) + 15 + 29 * (retryCount + 1);
            }

            return TimeSpan.FromSeconds(Math.Min(seconds, maxSeconds));
        }
    }
}
