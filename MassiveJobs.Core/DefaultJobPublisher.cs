using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core
{
    public class DefaultJobPublisher : IJobPublisher
    {
        /// <summary>
        /// Jobs with a timeout at or above this go to the long-running queues.
        /// </summary>
        public const int LongRunningThresholdMs = 10_000;

        /// <summary>
        /// Failed jobs are retried this many times, then moved to the failed queue.
        /// </summary>
        public const int MaxRetries = 25;

        private readonly ushort _batchSize;

        private int _nextImmediateWorkerIndex;
        private int _nextScheduledWorkerIndex;
        private int _nextLongRunningWorkerIndex;

        protected readonly ILogger<DefaultJobPublisher> Logger;
        protected readonly MassiveJobsSettings Settings;
        protected readonly IMessagePublisher MessagePublisher;
        protected readonly IJobTypeProvider JobTypeProvider;
        protected readonly IJobSerializer JobSerializer;

        public DefaultJobPublisher(MassiveJobsSettings settings,
            IMessagePublisher messagePublisher,
            IJobTypeProvider jobTypeProvider,
            IJobSerializer jobSerializer,
            ILogger<DefaultJobPublisher> logger)
        {
            _batchSize = settings.PublishBatchSize > 0 ? settings.PublishBatchSize : (ushort)100;

            Settings = settings;
            MessagePublisher = messagePublisher;
            JobTypeProvider = jobTypeProvider;
            JobSerializer = jobSerializer;
            Logger = logger;

            // Start at a pseudo-random worker so that short-lived publisher instances (one per scope)
            // don't all publish to the first queue.
            var start = Environment.TickCount & int.MaxValue;

            if (settings.ImmediateWorkersCount > 0) _nextImmediateWorkerIndex = start % settings.ImmediateWorkersCount;
            if (settings.ScheduledWorkersCount > 0) _nextScheduledWorkerIndex = start % settings.ScheduledWorkersCount;
            if (settings.LongRunningWorkersCount > 0) _nextLongRunningWorkerIndex = start % settings.LongRunningWorkersCount;
        }

        public virtual void Dispose()
        {
        }

        public void Publish(IEnumerable<JobInfo> jobs)
        {
            // Sync-over-async by design (documented on IJobPublisher.Publish). Library code uses ConfigureAwait(false)
            // throughout, so this doesn't deadlock under a SynchronizationContext.
            PublishAsync(jobs).GetAwaiter().GetResult();
        }

        public async Task PublishAsync(IEnumerable<JobInfo> jobs, CancellationToken cancellationToken = default)
        {
            var jobsPerKey = new Dictionary<string, List<JobInfo>>();

            var now = DateTime.UtcNow;

            foreach (var jobInfo in jobs)
            {
                var routingKey = GetRoutingKey(jobInfo, now);

                if (!jobsPerKey.TryGetValue(routingKey, out var jobList))
                {
                    jobList = new List<JobInfo>();
                    jobsPerKey.Add(routingKey, jobList);
                }

                jobList.Add(jobInfo);
            }

            if (jobsPerKey.Count == 0) return;

            var tasks = new List<Task>(jobsPerKey.Count);

            foreach (var kvp in jobsPerKey)
            {
                tasks.Add(PublishJobsAsync(kvp.Value, kvp.Key, cancellationToken));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        protected virtual string GetRoutingKey(JobInfo jobInfo, DateTime now)
        {
            if (jobInfo.HasErrors)
            {
                return jobInfo.Retries >= MaxRetries ? Settings.FailedQueueName : Settings.ErrorQueueName;
            }

            if (jobInfo.PeriodicRunInfo != null)
            {
                if (Settings.PeriodicWorkersCount <= 0)
                {
                    throw new InvalidOperationException("Cannot publish a periodic job when PeriodicWorkersCount is 0.");
                }

                // uint arithmetic: Math.Abs(int.MinValue) would throw
                var workerIndex = (int)((uint)jobInfo.GetGroupKeyHashCode() % (uint)Settings.PeriodicWorkersCount);
                return FormatRoutingKey(Settings.PeriodicQueueNameTemplate, Settings.PeriodicWorkersCount, ref workerIndex);
            }

            if (jobInfo.RunAtUtc > now)
            {
                return FormatRoutingKey(Settings.ScheduledQueueNameTemplate, Settings.ScheduledWorkersCount, ref _nextScheduledWorkerIndex);
            }

            if (jobInfo.TimeoutMs >= LongRunningThresholdMs)
            {
                return FormatRoutingKey(Settings.LongRunningQueueNameTemplate, Settings.LongRunningWorkersCount, ref _nextLongRunningWorkerIndex);
            }

            return FormatRoutingKey(Settings.ImmediateQueueNameTemplate, Settings.ImmediateWorkersCount, ref _nextImmediateWorkerIndex);
        }

        protected string FormatRoutingKey(string template, int workersCount, ref int workerIndex)
        {
            if (workersCount <= 0) throw new InvalidOperationException($"Cannot publish a job in a queue with template {template} when workers count is 0!");

            var routingKey = string.Format(template, workerIndex);
            workerIndex = (workerIndex + 1) % workersCount;
            return routingKey;
        }

        protected async Task PublishJobsAsync(IReadOnlyList<JobInfo> jobs, string routingKey, CancellationToken cancellationToken)
        {
            if (jobs.Count == 0) return;

            var batch = new List<RawMessage>();

            foreach (var job in jobs)
            {
                batch.Add(new RawMessage
                {
                    TypeTag = JobTypeProvider.TypeToTag(job.ArgsType),
                    Body = JobSerializer.Serialize(job, JobTypeProvider),
                    IsPersistent = true
                });

                if (batch.Count >= _batchSize)
                {
                    await MessagePublisher.PublishAsync(routingKey, batch, cancellationToken).ConfigureAwait(false);
                    batch = new List<RawMessage>();
                }
            }

            if (batch.Count > 0)
            {
                await MessagePublisher.PublishAsync(routingKey, batch, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
