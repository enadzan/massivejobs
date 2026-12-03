using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Convenience overloads on <see cref="IJobPublisher"/>. Every sync method has an async counterpart;
    /// prefer the async ones (the sync ones block until the broker has accepted the jobs). The async overloads that end
    /// with a <see cref="CancellationToken"/> take it positionally: <c>publisher.PublishAsync&lt;MyJob, int&gt;(42, ct)</c>.
    /// </summary>
    public static class JobPublisherExtensions
    {
        // Immediate or scheduled jobs with arguments

        public static void Publish<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, DateTime? runAtUtc = null, int? jobTimeoutMs = null)
            => publisher.Publish(new[] { JobInfo.For<TJob, TArgs>(jobArgs, runAtUtc, null, jobTimeoutMs) });

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, DateTime? runAtUtc = null, int? jobTimeoutMs = null,
            CancellationToken cancellationToken = default)
            => publisher.PublishAsync(new[] { JobInfo.For<TJob, TArgs>(jobArgs, runAtUtc, null, jobTimeoutMs) }, cancellationToken);

        public static void Publish<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, TimeSpan runIn, int? jobTimeoutMs = null)
            => publisher.Publish(new[] { JobInfo.For<TJob, TArgs>(jobArgs, publisher.TimeProvider.UtcNow().Add(runIn), null, jobTimeoutMs) });

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, TimeSpan runIn, int? jobTimeoutMs = null,
            CancellationToken cancellationToken = default)
            => publisher.PublishAsync(new[] { JobInfo.For<TJob, TArgs>(jobArgs, publisher.TimeProvider.UtcNow().Add(runIn), null, jobTimeoutMs) }, cancellationToken);

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, CancellationToken cancellationToken)
            => publisher.PublishAsync<TJob, TArgs>(jobArgs, null, null, cancellationToken);

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, DateTime? runAtUtc, CancellationToken cancellationToken)
            => publisher.PublishAsync<TJob, TArgs>(jobArgs, runAtUtc, null, cancellationToken);

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, TimeSpan runIn, CancellationToken cancellationToken)
            => publisher.PublishAsync<TJob, TArgs>(jobArgs, runIn, null, cancellationToken);

        // Many jobs of one type

        public static void Publish<TJob, TArgs>(this IJobPublisher publisher, IEnumerable<TArgs> jobArgs, DateTime? runAtUtc = null, int? jobTimeoutMs = null)
            => publisher.Publish(ForEach<TJob, TArgs>(jobArgs, runAtUtc, jobTimeoutMs));

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, IEnumerable<TArgs> jobArgs, DateTime? runAtUtc = null, int? jobTimeoutMs = null,
            CancellationToken cancellationToken = default)
            => publisher.PublishAsync(ForEach<TJob, TArgs>(jobArgs, runAtUtc, jobTimeoutMs), cancellationToken);

        public static void Publish<TJob, TArgs>(this IJobPublisher publisher, IEnumerable<TArgs> jobArgs, TimeSpan runIn, int? jobTimeoutMs = null)
            => publisher.Publish<TJob, TArgs>(jobArgs, publisher.TimeProvider.UtcNow().Add(runIn), jobTimeoutMs);

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, IEnumerable<TArgs> jobArgs, TimeSpan runIn, int? jobTimeoutMs = null,
            CancellationToken cancellationToken = default)
            => publisher.PublishAsync<TJob, TArgs>(jobArgs, publisher.TimeProvider.UtcNow().Add(runIn), jobTimeoutMs, cancellationToken);

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, IEnumerable<TArgs> jobArgs, CancellationToken cancellationToken)
            => publisher.PublishAsync<TJob, TArgs>(jobArgs, null, null, cancellationToken);

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, IEnumerable<TArgs> jobArgs, DateTime? runAtUtc,
            CancellationToken cancellationToken)
            => publisher.PublishAsync<TJob, TArgs>(jobArgs, runAtUtc, null, cancellationToken);

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, IEnumerable<TArgs> jobArgs, TimeSpan runIn,
            CancellationToken cancellationToken)
            => publisher.PublishAsync<TJob, TArgs>(jobArgs, runIn, null, cancellationToken);

        // Jobs without arguments

        public static void Publish<TJob>(this IJobPublisher publisher, DateTime? runAtUtc = null, int? jobTimeoutMs = null)
            => publisher.Publish(new[] { JobInfo.For<TJob, VoidArgs>(null, runAtUtc, null, jobTimeoutMs) });

        public static Task PublishAsync<TJob>(this IJobPublisher publisher, DateTime? runAtUtc = null, int? jobTimeoutMs = null,
            CancellationToken cancellationToken = default)
            => publisher.PublishAsync(new[] { JobInfo.For<TJob, VoidArgs>(null, runAtUtc, null, jobTimeoutMs) }, cancellationToken);

        public static void Publish<TJob>(this IJobPublisher publisher, TimeSpan runIn, int? jobTimeoutMs = null)
            => publisher.Publish(new[] { JobInfo.For<TJob, VoidArgs>(null, publisher.TimeProvider.UtcNow().Add(runIn), null, jobTimeoutMs) });

        public static Task PublishAsync<TJob>(this IJobPublisher publisher, TimeSpan runIn, int? jobTimeoutMs = null,
            CancellationToken cancellationToken = default)
            => publisher.PublishAsync(new[] { JobInfo.For<TJob, VoidArgs>(null, publisher.TimeProvider.UtcNow().Add(runIn), null, jobTimeoutMs) }, cancellationToken);

        public static Task PublishAsync<TJob>(this IJobPublisher publisher, CancellationToken cancellationToken)
            => publisher.PublishAsync<TJob>(null, null, cancellationToken);

        public static Task PublishAsync<TJob>(this IJobPublisher publisher, DateTime? runAtUtc, CancellationToken cancellationToken)
            => publisher.PublishAsync<TJob>(runAtUtc, null, cancellationToken);

        public static Task PublishAsync<TJob>(this IJobPublisher publisher, TimeSpan runIn, CancellationToken cancellationToken)
            => publisher.PublishAsync<TJob>(runIn, null, cancellationToken);

        public static void Publish(this IJobPublisher publisher, JobInfo jobInfo)
            => publisher.Publish(new[] { jobInfo });

        public static Task PublishAsync(this IJobPublisher publisher, JobInfo jobInfo, CancellationToken cancellationToken = default)
            => publisher.PublishAsync(new[] { jobInfo }, cancellationToken);

        // Retries

        /// <summary>
        /// Publishes a failed job for a retry (Sidekiq-style backoff, or the job's <see cref="JobRetryAttribute"/> delays;
        /// delayed by the broker), or to the failed queue once it has been retried <see cref="MassiveJobsOptions.MaxRetries"/>
        /// times (or its attribute's). A run message of a periodic job isn't retried (the job a run publishes is an ordinary
        /// job, and is).
        /// </summary>
        public static Task RescheduleJobAsync(this IJobPublisher publisher, JobInfo jobInfo, Exception ex, CancellationToken cancellationToken = default)
        {
            if (jobInfo.PeriodicRunInfo != null) return Task.CompletedTask;

            jobInfo.HasErrors = true;
            var retrySeconds = (publisher as DefaultJobPublisher)?.GetRetrySeconds(jobInfo);
            jobInfo.RunAtUtc = RetryTimeGenerator.GetNextRetryTime(jobInfo.Retries ?? 0, publisher.TimeProvider.UtcNow(), retrySeconds);
            jobInfo.Err = ex.GetSummary();
            jobInfo.Retries = jobInfo.Retries.HasValue ? jobInfo.Retries.Value + 1 : 1;

            return publisher.PublishAsync(new[] { jobInfo }, cancellationToken);
        }

        private static List<JobInfo> ForEach<TJob, TArgs>(IEnumerable<TArgs> jobArgs, DateTime? runAtUtc, int? jobTimeoutMs)
            => jobArgs.Select(a => JobInfo.For<TJob, TArgs>(a, runAtUtc, null, jobTimeoutMs)).ToList();
    }
}
