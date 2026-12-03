using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core
{
    public class DefaultJobPublisher : IJobPublisher
    {
        private readonly ushort _batchSize;

        private int _nextImmediateWorkerIndex;
        private int _nextLongRunningWorkerIndex;

        protected readonly ILogger<DefaultJobPublisher> Logger;
        protected readonly MassiveJobsOptions Options;
        protected readonly IMessagePublisher MessagePublisher;
        protected readonly JobRegistry JobRegistry;
        protected readonly IJobSerializer JobSerializer;

        public DefaultJobPublisher(MassiveJobsOptions options,
            IMessagePublisher messagePublisher,
            JobRegistry jobRegistry,
            IJobSerializer jobSerializer,
            TimeProvider timeProvider,
            ILogger<DefaultJobPublisher> logger)
        {
            TimeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            _batchSize = options.PublishBatchSize > 0 ? options.PublishBatchSize : (ushort)100;

            Options = options;
            MessagePublisher = messagePublisher;
            JobRegistry = jobRegistry;
            JobSerializer = jobSerializer;
            Logger = logger;

            // Start at a pseudo-random worker so that short-lived publisher instances (one per scope)
            // don't all publish to the first queue.
            var start = Environment.TickCount & int.MaxValue;

            if (options.ImmediateWorkersCount > 0) _nextImmediateWorkerIndex = start % options.ImmediateWorkersCount;
            if (options.LongRunningWorkersCount > 0) _nextLongRunningWorkerIndex = start % options.LongRunningWorkersCount;
        }

        public TimeProvider TimeProvider { get; }

        public virtual void Dispose()
        {
        }

        public void Publish(IEnumerable<JobInfo> jobs)
        {
            // Sync-over-async by design (documented on IJobPublisher.Publish). Library code uses ConfigureAwait(false)
            // throughout, so this doesn't deadlock under a SynchronizationContext.
#pragma warning disable VSTHRD002 // a documented sync wrapper
            PublishAsync(jobs).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        }

        // Every publish passes here: the static API, the extension methods, batches and retries.
        private static void CheckAndNormalize(JobInfo jobInfo)
        {
            if (jobInfo.TimeoutMs <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(jobInfo), jobInfo.TimeoutMs,
                    $"The timeout of job {jobInfo.JobType} must be a positive number of milliseconds (null for the default).");
            }

            // A local time is converted; an unspecified one is taken as UTC, as the name says. Read as UTC without
            // converting, a local time ran hours early or late.
            if (jobInfo.RunAtUtc is DateTime runAt && runAt.Kind != DateTimeKind.Utc)
            {
                jobInfo.RunAtUtc = runAt.Kind == DateTimeKind.Local ? runAt.ToUniversalTime() : DateTime.SpecifyKind(runAt, DateTimeKind.Utc);
            }
        }

        // A chain of continuations deeper than this is taken for a cycle (a job that continues itself, a few links later).
        private const int MaxContinuationDepth = 100;

        /// <summary>
        /// Turns the continuations a job got with <see cref="JobInfo.ContinueWith"/> into the tag and envelope its message
        /// carries, theirs first. Those read from a message (a retry) are already.
        /// </summary>
        private void PrepareContinuations(JobInfo jobInfo, int depth)
        {
            if (!(JobSerializer is Serialization.DefaultSerializer))
            {
                throw new NotSupportedException($"Continuations need the default serializer; this app uses {JobSerializer.GetType()}");
            }

            if (jobInfo.PeriodicRunInfo != null)
            {
                throw new ArgumentException($"A run of a periodic job can't have continuations ({jobInfo.JobType})", nameof(jobInfo));
            }

            if (depth >= MaxContinuationDepth)
            {
                throw new ArgumentException($"The continuations of job {jobInfo.JobType} are nested more than {MaxContinuationDepth} deep: a cycle?", nameof(jobInfo));
            }

            foreach (var continuation in jobInfo.Continuations!)
            {
                if (continuation.Job is not JobInfo job) continue;

                if (job.RunAtUtc.HasValue || job.PeriodicRunInfo != null)
                {
                    throw new ArgumentException($"A continuation can't have a run time or be a periodic run ({job.JobType})", nameof(jobInfo));
                }

                CheckAndNormalize(job);
                if (job.Continuations != null) PrepareContinuations(job, depth + 1);

                continuation.Tag = JobRegistry.GetRegistration(job).Tag;
                continuation.Body = JobSerializer.Serialize(job);
            }
        }

        public async Task PublishAsync(IEnumerable<JobInfo> jobs, CancellationToken cancellationToken = default)
        {
            var jobsPerKey = new Dictionary<string, List<JobInfo>>();

            foreach (var jobInfo in jobs)
            {
                CheckAndNormalize(jobInfo);
                if (jobInfo.Continuations != null) PrepareContinuations(jobInfo, 0);

                var routingKey = GetRoutingKey(jobInfo);

                if (!jobsPerKey.TryGetValue(routingKey, out var jobList))
                {
                    jobList = new List<JobInfo>();
                    jobsPerKey.Add(routingKey, jobList);
                }

                jobList.Add(jobInfo);
            }

            if (jobsPerKey.Count == 0) return;

            if (jobsPerKey.Count == 1)
            {
                foreach (var kvp in jobsPerKey) await PublishJobsAsync(kvp.Value, kvp.Key, cancellationToken).ConfigureAwait(false);
                return;
            }

            var tasks = new List<Task>(jobsPerKey.Count);

            foreach (var kvp in jobsPerKey)
            {
                tasks.Add(PublishJobsAsync(kvp.Value, kvp.Key, cancellationToken));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        /// <summary>
        /// The queue of a job. Scheduled jobs and retries go to the queue they run from, delayed by the broker until
        /// <see cref="JobInfo.RunAtUtc"/>; runs of periodic jobs to the periodic queue; jobs that failed more than
        /// <see cref="MassiveJobsOptions.MaxRetries"/> times (or their <see cref="JobRetryAttribute"/>'s) to the failed queue, at once.
        /// </summary>
        protected virtual string GetRoutingKey(JobInfo jobInfo)
        {
            var names = Options.Names;

            // Retries counts the failures: the job ran Retries times, and is retried while that's at most MaxRetries.
            if (jobInfo.HasErrors && jobInfo.Retries > JobRegistry.GetRegistration(jobInfo).GetMaxRetries(Options))
            {
                return names.Failed;
            }

            if (jobInfo.PeriodicRunInfo != null)
            {
                return names.Periodic;
            }

            if (jobInfo.TimeoutMs.HasValue && TimeSpan.FromMilliseconds(jobInfo.TimeoutMs.Value) >= Options.LongRunningThreshold)
            {
                return NextQueue(names.LongRunning, "long-running", ref _nextLongRunningWorkerIndex);
            }

            return NextQueue(names.Immediate, "immediate", ref _nextImmediateWorkerIndex);
        }

        /// <summary>The delays of the job's <see cref="JobRetryAttribute"/>; null for the default ones.</summary>
        internal IReadOnlyList<int>? GetRetrySeconds(JobInfo jobInfo) => JobRegistry.GetRegistration(jobInfo).RetrySeconds;

        // Round robin over the queues of a kind.
        private static string NextQueue(string[] queues, string kind, ref int index)
        {
            if (queues.Length == 0) throw new InvalidOperationException($"Cannot publish a job to the {kind} queues: their count is 0");

            var queue = queues[index % queues.Length];
            index = (index + 1) % queues.Length;
            return queue;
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

            // A job that ran out of retries has its next retry time set; in the failed queue it must be visible at once.
            var isFailedQueue = routingKey == Options.Names.Failed;

            // The runs of the jobs link to the trace that publishes them.
            var traceParent = MassiveJobsDiagnostics.GetCurrentTraceParent();

            var batch = new List<RawMessage>();

            foreach (var job in jobs)
            {
                batch.Add(new RawMessage
                {
                    TypeTag = JobRegistry.GetRegistration(job).Tag,
                    Body = JobSerializer.Serialize(job),
                    IsPersistent = true,
                    DeliverAtUtc = isFailedQueue ? null : job.RunAtUtc,
                    Headers = GetHeaders(traceParent, job)
                });

                if (batch.Count >= _batchSize)
                {
                    await PublishBatchAsync(routingKey, batch, cancellationToken).ConfigureAwait(false);
                    batch = new List<RawMessage>();
                }
            }

            if (batch.Count > 0)
            {
                await PublishBatchAsync(routingKey, batch, cancellationToken).ConfigureAwait(false);
            }
        }

        private static Dictionary<string, object?>? GetHeaders(string? traceParent, JobInfo job)
        {
            if (traceParent == null && job.PeriodicJobId == null) return null;

            var headers = new Dictionary<string, object?>();
            if (traceParent != null) headers[MassiveJobsDiagnostics.TraceParentHeader] = traceParent;
            if (job.PeriodicJobId != null) headers[Worker.PeriodicJobIdHeader] = job.PeriodicJobId;
            return headers;
        }

        private async Task PublishBatchAsync(string routingKey, List<RawMessage> batch, CancellationToken cancellationToken)
        {
            await MessagePublisher.PublishAsync(routingKey, batch, cancellationToken).ConfigureAwait(false);

            if (!MassiveJobsDiagnostics.PublishedEnabled) return;

            foreach (var group in batch.GroupBy(m => m.TypeTag))
            {
                MassiveJobsDiagnostics.RecordPublished(routingKey, group.Key, group.Count());
            }
        }
    }
}
