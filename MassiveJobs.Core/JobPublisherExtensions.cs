using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Convenience overloads on <see cref="IJobPublisher"/>. Every sync method has an async counterpart;
    /// prefer the async ones (the sync ones block until the broker has accepted the jobs).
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
            => publisher.Publish(new[] { JobInfo.For<TJob, TArgs>(jobArgs, DateTime.UtcNow.Add(runIn), null, jobTimeoutMs) });

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, TimeSpan runIn, int? jobTimeoutMs = null,
            CancellationToken cancellationToken = default)
            => publisher.PublishAsync(new[] { JobInfo.For<TJob, TArgs>(jobArgs, DateTime.UtcNow.Add(runIn), null, jobTimeoutMs) }, cancellationToken);

        public static void Publish<TJob, TArgs>(this IJobPublisher publisher, IEnumerable<TArgs> jobArgs, DateTime? runAtUtc = null, int? jobTimeoutMs = null,
            PeriodicRunInfo periodicRunInfo = null)
            => publisher.Publish(ForEach<TJob, TArgs>(jobArgs, runAtUtc, jobTimeoutMs, periodicRunInfo));

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, IEnumerable<TArgs> jobArgs, DateTime? runAtUtc = null, int? jobTimeoutMs = null,
            PeriodicRunInfo periodicRunInfo = null, CancellationToken cancellationToken = default)
            => publisher.PublishAsync(ForEach<TJob, TArgs>(jobArgs, runAtUtc, jobTimeoutMs, periodicRunInfo), cancellationToken);

        public static void Publish<TJob, TArgs>(this IJobPublisher publisher, IEnumerable<TArgs> jobArgs, TimeSpan runIn, int? jobTimeoutMs = null)
            => publisher.Publish<TJob, TArgs>(jobArgs, DateTime.UtcNow.Add(runIn), jobTimeoutMs);

        public static Task PublishAsync<TJob, TArgs>(this IJobPublisher publisher, IEnumerable<TArgs> jobArgs, TimeSpan runIn, int? jobTimeoutMs = null,
            CancellationToken cancellationToken = default)
            => publisher.PublishAsync<TJob, TArgs>(jobArgs, DateTime.UtcNow.Add(runIn), jobTimeoutMs, null, cancellationToken);

        // Jobs without arguments

        public static void Publish<TJob>(this IJobPublisher publisher, DateTime? runAtUtc = null, int? jobTimeoutMs = null)
            => publisher.Publish(new[] { JobInfo.For<TJob, VoidArgs>(null, runAtUtc, null, jobTimeoutMs) });

        public static Task PublishAsync<TJob>(this IJobPublisher publisher, DateTime? runAtUtc = null, int? jobTimeoutMs = null,
            CancellationToken cancellationToken = default)
            => publisher.PublishAsync(new[] { JobInfo.For<TJob, VoidArgs>(null, runAtUtc, null, jobTimeoutMs) }, cancellationToken);

        public static void Publish<TJob>(this IJobPublisher publisher, TimeSpan runIn, int? jobTimeoutMs = null)
            => publisher.Publish(new[] { JobInfo.For<TJob, VoidArgs>(null, DateTime.UtcNow.Add(runIn), null, jobTimeoutMs) });

        public static Task PublishAsync<TJob>(this IJobPublisher publisher, TimeSpan runIn, int? jobTimeoutMs = null,
            CancellationToken cancellationToken = default)
            => publisher.PublishAsync(new[] { JobInfo.For<TJob, VoidArgs>(null, DateTime.UtcNow.Add(runIn), null, jobTimeoutMs) }, cancellationToken);

        public static void Publish(this IJobPublisher publisher, JobInfo jobInfo)
            => publisher.Publish(new[] { jobInfo });

        public static Task PublishAsync(this IJobPublisher publisher, JobInfo jobInfo, CancellationToken cancellationToken = default)
            => publisher.PublishAsync(new[] { jobInfo }, cancellationToken);

        // Periodic jobs

        public static void PublishPeriodic<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, string groupKey, int repeatSeconds,
            DateTime? runAtUtc = null, DateTime? endAtUtc = null, int? jobTimeoutMs = null)
            => publisher.Publish(new[] { PeriodicJob<TJob, TArgs>(jobArgs, groupKey, repeatSeconds, runAtUtc, endAtUtc, jobTimeoutMs) });

        public static Task PublishPeriodicAsync<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, string groupKey, int repeatSeconds,
            DateTime? runAtUtc = null, DateTime? endAtUtc = null, int? jobTimeoutMs = null, CancellationToken cancellationToken = default)
            => publisher.PublishAsync(new[] { PeriodicJob<TJob, TArgs>(jobArgs, groupKey, repeatSeconds, runAtUtc, endAtUtc, jobTimeoutMs) }, cancellationToken);

        public static void PublishPeriodic<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, string groupKey, string cronExpression,
            TimeZoneInfo timeZoneInfo = null, DateTime? runAtUtc = null, DateTime? endAtUtc = null, int? jobTimeoutMs = null)
            => publisher.Publish(new[] { CronJob<TJob, TArgs>(jobArgs, groupKey, cronExpression, timeZoneInfo, runAtUtc, endAtUtc, jobTimeoutMs) });

        public static Task PublishPeriodicAsync<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, string groupKey, string cronExpression,
            TimeZoneInfo timeZoneInfo = null, DateTime? runAtUtc = null, DateTime? endAtUtc = null, int? jobTimeoutMs = null,
            CancellationToken cancellationToken = default)
            => publisher.PublishAsync(new[] { CronJob<TJob, TArgs>(jobArgs, groupKey, cronExpression, timeZoneInfo, runAtUtc, endAtUtc, jobTimeoutMs) }, cancellationToken);

        public static void PublishPeriodic<TJob>(this IJobPublisher publisher, string groupKey, int repeatSeconds,
            DateTime? runAtUtc = null, DateTime? endAtUtc = null, int? jobTimeoutMs = null)
            => PublishPeriodic<TJob, VoidArgs>(publisher, null, groupKey, repeatSeconds, runAtUtc, endAtUtc, jobTimeoutMs);

        public static Task PublishPeriodicAsync<TJob>(this IJobPublisher publisher, string groupKey, int repeatSeconds,
            DateTime? runAtUtc = null, DateTime? endAtUtc = null, int? jobTimeoutMs = null, CancellationToken cancellationToken = default)
            => PublishPeriodicAsync<TJob, VoidArgs>(publisher, null, groupKey, repeatSeconds, runAtUtc, endAtUtc, jobTimeoutMs, cancellationToken);

        public static void PublishPeriodic<TJob>(this IJobPublisher publisher, string groupKey, string cronExpression,
            TimeZoneInfo timeZoneInfo = null, DateTime? runAtUtc = null, DateTime? endAtUtc = null, int? jobTimeoutMs = null)
            => PublishPeriodic<TJob, VoidArgs>(publisher, null, groupKey, cronExpression, timeZoneInfo, runAtUtc, endAtUtc, jobTimeoutMs);

        public static Task PublishPeriodicAsync<TJob>(this IJobPublisher publisher, string groupKey, string cronExpression,
            TimeZoneInfo timeZoneInfo = null, DateTime? runAtUtc = null, DateTime? endAtUtc = null, int? jobTimeoutMs = null,
            CancellationToken cancellationToken = default)
            => PublishPeriodicAsync<TJob, VoidArgs>(publisher, null, groupKey, cronExpression, timeZoneInfo, runAtUtc, endAtUtc, jobTimeoutMs, cancellationToken);

        public static void CancelPeriodic<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, string groupKey)
            => publisher.Publish(new[] { CancelJob<TJob, TArgs>(jobArgs, groupKey) });

        public static Task CancelPeriodicAsync<TJob, TArgs>(this IJobPublisher publisher, TArgs jobArgs, string groupKey,
            CancellationToken cancellationToken = default)
            => publisher.PublishAsync(new[] { CancelJob<TJob, TArgs>(jobArgs, groupKey) }, cancellationToken);

        public static void CancelPeriodic<TJob>(this IJobPublisher publisher, string groupKey)
            => CancelPeriodic<TJob, VoidArgs>(publisher, null, groupKey);

        public static Task CancelPeriodicAsync<TJob>(this IJobPublisher publisher, string groupKey, CancellationToken cancellationToken = default)
            => CancelPeriodicAsync<TJob, VoidArgs>(publisher, null, groupKey, cancellationToken);

        // Retries

        /// <summary>
        /// Publishes a failed job for a retry (Sidekiq-style backoff), or to the failed queue after
        /// <see cref="DefaultJobPublisher.MaxRetries"/> attempts. Periodic jobs aren't retried: their next run is scheduled anyway.
        /// </summary>
        public static Task RescheduleJobAsync(this IJobPublisher publisher, JobInfo jobInfo, Exception ex, CancellationToken cancellationToken = default)
        {
            if (jobInfo.PeriodicRunInfo != null) return Task.CompletedTask;

            jobInfo.HasErrors = true;
            jobInfo.RunAtUtc = RetryTimeGenerator.GetNextRetryTime(jobInfo.Retries ?? 0);
            jobInfo.Err = ex.GetSummary();
            jobInfo.Retries = jobInfo.Retries.HasValue ? jobInfo.Retries.Value + 1 : 1;

            return publisher.PublishAsync(new[] { jobInfo }, cancellationToken);
        }

        // Builders, shared with the static Job<TJob, TArgs> API

        internal static JobInfo PeriodicJob<TJob, TArgs>(TArgs jobArgs, string groupKey, int repeatSeconds,
            DateTime? runAtUtc, DateTime? endAtUtc, int? jobTimeoutMs)
        {
            var periodicRunInfo = new PeriodicRunInfo
            {
                RepeatSeconds = repeatSeconds,
                NextRunTime = runAtUtc ?? DateTime.UtcNow.AddSeconds(repeatSeconds),
                EndAtUtc = endAtUtc
            };

            return JobInfo.For<TJob, TArgs>(jobArgs, periodicRunInfo.NextRunTime, groupKey, jobTimeoutMs, periodicRunInfo);
        }

        internal static JobInfo CronJob<TJob, TArgs>(TArgs jobArgs, string groupKey, string cronExpression,
            TimeZoneInfo timeZoneInfo, DateTime? runAtUtc, DateTime? endAtUtc, int? jobTimeoutMs)
        {
            if (!Cron.CronSequenceGenerator.IsValidExpression(cronExpression))
            {
                throw new ArgumentException($"Invalid cron expression ('{cronExpression}')", nameof(cronExpression));
            }

            var periodicRunInfo = new PeriodicRunInfo
            {
                NextRunTime = runAtUtc ?? DateTime.UtcNow,
                EndAtUtc = endAtUtc,
                CronExp = cronExpression,
                TzId = timeZoneInfo?.Id
            };

            return JobInfo.For<TJob, TArgs>(jobArgs, periodicRunInfo.NextRunTime, groupKey, jobTimeoutMs, periodicRunInfo);
        }

        internal static JobInfo CancelJob<TJob, TArgs>(TArgs jobArgs, string groupKey)
        {
            var periodicRunInfo = new PeriodicRunInfo
            {
                NextRunTime = DateTime.MinValue,
                LastRunTimeUtc = DateTime.MinValue, // a job with LastRunTimeUtc replaces the existing one
            };

            return JobInfo.For<TJob, TArgs>(jobArgs, periodicRunInfo.NextRunTime, groupKey, null, periodicRunInfo);
        }

        private static List<JobInfo> ForEach<TJob, TArgs>(IEnumerable<TArgs> jobArgs, DateTime? runAtUtc, int? jobTimeoutMs, PeriodicRunInfo periodicRunInfo)
            => jobArgs.Select(a => JobInfo.For<TJob, TArgs>(a, runAtUtc, null, jobTimeoutMs, periodicRunInfo)).ToList();
    }
}
