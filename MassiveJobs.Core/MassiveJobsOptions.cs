using System;
using System.Text.Json.Serialization.Metadata;

namespace MassiveJobs.Core
{
    /// <summary>
    /// The options of an app's MassiveJobs, set with <c>services.AddMassiveJobs(o => …)</c>. Like any
    /// <c>IOptions&lt;MassiveJobsOptions&gt;</c>, they can also be bound from configuration, e.g. with
    /// <c>services.AddOptions&lt;MassiveJobsOptions&gt;().BindConfiguration("MassiveJobs")</c>. They're validated when
    /// MassiveJobs starts.
    /// </summary>
    public sealed class MassiveJobsOptions
    {
        /// <summary>
        /// Prepended to the names of the queues and the exchange, so that several sets of queues can share a broker (or a
        /// RabbitMQ virtual host). Every app that shares the jobs must use the same prefix.
        /// </summary>
        public string NamePrefix { get; set; } = "";

        /// <summary>
        /// Whether the hosted service starts the workers. False for an app that only publishes jobs.
        /// </summary>
        public bool StartWorkers { get; set; } = true;

        /// <summary>
        /// How many jobs one worker runs at the same time. The default, 1, runs one job per queue: an app runs as many
        /// jobs at once as there are queues (<see cref="ImmediateWorkersCount"/>, <see cref="LongRunningWorkersCount"/>).
        /// On the drain benchmark (RabbitMQ, no-op jobs) four queues of one job each drained a backlog faster than two of
        /// two (about 95,000 vs 72,000 jobs/s), and one queue of four was slowest (44,000): the queues set the throughput.
        /// More per worker helps jobs that mostly wait (HTTP, database) without adding queues.
        /// </summary>
        public int MaxDegreeOfParallelismPerWorker { get; set; } = 1;

        /// <summary>
        /// How many jobs one immediate worker holds at most: received, and not acknowledged yet (the broker's prefetch
        /// count). Finished jobs are acknowledged together, half a batch at a time. Both matter when draining a backlog:
        /// with RabbitMQ on one machine (drain benchmark, no-op jobs), batch 1 ran 500 jobs/s, 8 ran 3,000, 200 ran
        /// 40,000 and 1000 ran 65,000; at the same prefetch, acknowledging together added a third. Jobs held but not
        /// finished when an app dies run again elsewhere. 0 (the default) means 250 for immediate workers (1,000 jobs held by an
        /// app with the default four queues); long-running
        /// workers always hold twice <see cref="MaxDegreeOfParallelismPerWorker"/>, so long jobs don't wait behind each other.
        /// </summary>
        public ushort BatchSize { get; set; }

        /// <summary>
        /// How many immediate queues there are, each with its worker in every app that runs workers. Publishers spread
        /// jobs over the queues, so every app that shares the jobs must use the same count. 0 for an app that neither
        /// runs nor publishes immediate jobs.
        /// </summary>
        public int ImmediateWorkersCount { get; set; } = 4;

        /// <summary>
        /// How many long-running queues there are (jobs with a timeout of 10 s or more); see <see cref="ImmediateWorkersCount"/>.
        /// </summary>
        public int LongRunningWorkersCount { get; set; } = 2;

        /// <summary>
        /// The most messages sent to the broker in one call when publishing many jobs.
        /// </summary>
        public ushort PublishBatchSize { get; set; } = 100;

        public string ImmediateQueueNameTemplate => NamePrefix + "massivejobs.immediate.{0:#00}";

        public string LongRunningQueueNameTemplate => NamePrefix + "massivejobs.long-running.{0:#00}";

        /// <summary>
        /// The one queue of all periodic runs. Every app that defines periodic jobs consumes it, one at a time (single
        /// active consumer), so all copies of a run reach the same consumer and run once.
        /// </summary>
        public string PeriodicQueueName => NamePrefix + "massivejobs.periodic";

        /// <summary>
        /// Jobs that ran out of retries, and messages that couldn't be read as a job.
        /// </summary>
        public string FailedQueueName => NamePrefix + "massivejobs.failed";

        private QueueNames? _queueNames;

        /// <summary>
        /// The queue names, formatted once: publishing reads them for every job. Formatted again if the prefix or a count
        /// changes.
        /// </summary>
        internal QueueNames Names
        {
            get
            {
                var names = _queueNames;
                if (names == null || !names.IsFor(this)) _queueNames = names = new QueueNames(this);
                return names;
            }
        }

        internal sealed class QueueNames
        {
            public QueueNames(MassiveJobsOptions options)
            {
                Prefix = options.NamePrefix;
                Immediate = Format(options.ImmediateQueueNameTemplate, options.ImmediateWorkersCount);
                LongRunning = Format(options.LongRunningQueueNameTemplate, options.LongRunningWorkersCount);
                Periodic = options.PeriodicQueueName;
                Failed = options.FailedQueueName;
            }

            public string Prefix { get; }

            public string[] Immediate { get; }

            public string[] LongRunning { get; }

            public string Periodic { get; }

            public string Failed { get; }

            public bool IsFor(MassiveJobsOptions options)
                => ReferenceEquals(Prefix, options.NamePrefix)
                   && Immediate.Length == Math.Max(0, options.ImmediateWorkersCount)
                   && LongRunning.Length == Math.Max(0, options.LongRunningWorkersCount);

            private static string[] Format(string template, int count)
            {
                var names = new string[Math.Max(0, count)];
                for (var i = 0; i < names.Length; i++) names[i] = string.Format(template, i);
                return names;
            }
        }

        /// <summary>
        /// The most messages a queue holds (RabbitMQ <c>x-max-length</c>); publishing to a full queue fails.
        /// <see cref="QueueLength.NoLimit"/> for no limit.
        /// </summary>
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
        /// When the workers stop (the host stops), how long running jobs get to finish. The workers take no new jobs
        /// meanwhile. Then the jobs still running are cancelled, and the workers wait at most 5 s more for them; their
        /// messages are redelivered, and no retry is counted. Make it fit, with those 5 s, in the host's shutdown timeout
        /// (<c>HostOptions.ShutdownTimeout</c>, 30 s by default): when the host's own timeout is over first, the jobs are
        /// cancelled then. Default 20 s.
        /// </summary>
        public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(20);

        /// <summary>
        /// How many times a failed job is retried (with growing delays, Sidekiq's: the 25th retry comes about three weeks
        /// after the first failure) before it goes to the failed queue (<see cref="IFailedJobs"/>). 0: failed jobs aren't
        /// retried. The app that runs the job decides. Default 25.
        /// </summary>
        public int MaxRetries { get; set; } = 25;

        /// <summary>
        /// Jobs published with a timeout of at least this go to the long-running queues, so they don't hold up short
        /// jobs. The app that publishes the job decides. Default 10 s.
        /// </summary>
        public TimeSpan LongRunningThreshold { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The System.Text.Json metadata of the jobs' arguments types, e.g. <c>MyJobsJsonContext.Default</c> for
        /// <c>[JsonSerializable(typeof(MyArgs))] partial class MyJobsJsonContext : JsonSerializerContext</c>. Needed under
        /// Native AOT and trimming; otherwise null uses reflection. Strings and the other primitive types need none.
        /// MassiveJobs checks at start that every registered job's arguments type has metadata.
        /// </summary>
        public IJsonTypeInfoResolver? JsonTypeInfoResolver { get; set; }

        internal const int DefaultBatchSize = 250;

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
