using System;
using System.Collections.Generic;

namespace MassiveJobs.Core
{
    /// <summary>
    /// The retries of a job, in place of <see cref="MassiveJobsOptions.MaxRetries"/> and the default delays: up to
    /// <see cref="MaxRetries"/> retries, waiting <see cref="RetrySeconds"/> before each one.
    /// <para>
    /// <c>[JobRetry(0)]</c> runs the job once: a failure sends it to the failed queue. <c>[JobRetry(3, new[] { 10, 60, 300 })]</c>
    /// retries it up to 3 times: 10 seconds, a minute, then 5 minutes after each failed attempt. Without delays, the default
    /// ones apply (growing, like Sidekiq's).
    /// </para>
    /// <para>
    /// The app that runs the job decides, as with <see cref="MassiveJobsOptions.MaxRetries"/>: apps that share a job should
    /// register it with the same attribute. An invalid one (negative retries or delays) fails at startup. Derived job
    /// classes inherit it.
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
    public sealed class JobRetryAttribute : Attribute
    {
        /// <param name="maxRetries">The retries after the first attempt: 0 is none.</param>
        /// <param name="retrySeconds">The delay before each retry, in seconds, the last one for the retries beyond the list.
        /// None: the default delays.</param>
        public JobRetryAttribute(int maxRetries, int[]? retrySeconds = null)
        {
            MaxRetries = maxRetries;
            RetrySeconds = retrySeconds != null ? (int[])retrySeconds.Clone() : Array.Empty<int>();
        }

        /// <summary>The retries after the first attempt: 0 is none.</summary>
        public int MaxRetries { get; }

        /// <summary>The delay before each retry, in seconds; empty for the default delays.</summary>
        public IReadOnlyList<int> RetrySeconds { get; }
    }
}
