using System;

namespace MassiveJobs.Core
{
    public class MassiveJobsSettings
    {
        public MassiveJobsSettings(string namePrefix = "")
        {
            NamePrefix = namePrefix;
            ImmediateQueueNameTemplate = namePrefix + "massivejobs.immediate.{0:#00}";
            LongRunningQueueNameTemplate = namePrefix + "massivejobs.long-running.{0:#00}";
            PeriodicQueueName = namePrefix + "massivejobs.periodic";
            FailedQueueName = namePrefix + "massivejobs.failed";
        }

        /// <summary>
        /// How many jobs one worker runs at the same time.
        /// </summary>
        public int MaxDegreeOfParallelismPerWorker { get; set; } = 2;

        /// <summary>
        /// How many jobs one immediate worker holds at most: received, and not acknowledged yet (the broker's prefetch
        /// count). Finished jobs are acknowledged together, half a batch at a time. Both matter when draining a backlog:
        /// with RabbitMQ on one machine (drain benchmark, no-op jobs), batch 1 ran 500 jobs/s, 8 ran 3,000, 200 ran
        /// 40,000 and 1000 ran 65,000; at the same prefetch, acknowledging together added a third. Jobs held but not
        /// finished when an app dies run again elsewhere. 0 (the default) means 200 for immediate workers; long-running
        /// workers always hold twice <see cref="MaxDegreeOfParallelismPerWorker"/>, so long jobs don't wait behind each other.
        /// </summary>
        public ushort BatchSize { get; set; }

        public int ImmediateWorkersCount { get; set; } = 2;
        public int LongRunningWorkersCount { get; set; } = 1;

        /// <summary>
        /// The most messages sent to the broker in one call when publishing many jobs.
        /// </summary>
        public ushort PublishBatchSize { get; set; } = 100;

        public string ImmediateQueueNameTemplate { get; }
        public string LongRunningQueueNameTemplate { get; }

        /// <summary>
        /// The one queue of all periodic runs. Every app that defines periodic jobs consumes it, one at a time (single
        /// active consumer), so all copies of a run reach the same consumer and run once.
        /// </summary>
        public string PeriodicQueueName { get; }

        /// <summary>
        /// Jobs that ran out of retries, and messages that couldn't be read as a job.
        /// </summary>
        public string FailedQueueName { get; }

        public int MaxQueueLength { get; set; } = QueueLength.Default;

        /// <summary>
        /// How often each running app makes sure that the next run of each of its periodic jobs is in the broker.
        /// Normally each run schedules the next one; this restores a chain that was lost (e.g. dropped by an app with an
        /// older definition during a deployment).
        /// </summary>
        public TimeSpan PeriodicSeedInterval { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// How long a worker keeps a message whose job tag it doesn't know before moving it to the failed queue. During a
        /// rolling deploy an app can receive a job only the new version registers: it delays the message (5 s, growing to
        /// 1 min) so that an app that knows the job gets it. Default 30 minutes.
        /// </summary>
        public TimeSpan UnknownJobTimeout { get; set; } = TimeSpan.FromMinutes(30);

        /// <summary>
        /// Prefix to be appended to all the queue names.
        /// </summary>
        public string NamePrefix { get; }

        internal const int DefaultBatchSize = 200;

        internal int GetBatchSize(bool longRunning)
        {
            var twiceTheParallelism = Math.Min(ushort.MaxValue, 2 * Math.Max(1, MaxDegreeOfParallelismPerWorker));
            if (longRunning) return twiceTheParallelism;

            return Math.Max(BatchSize > 0 ? BatchSize : DefaultBatchSize, Math.Max(1, MaxDegreeOfParallelismPerWorker));
        }
    }

    public static class QueueLength
    {
        public const int NoLimit = -1;
        public const int Default = 50_000;
    }
}
