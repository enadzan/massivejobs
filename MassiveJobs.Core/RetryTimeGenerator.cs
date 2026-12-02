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
    }
}
