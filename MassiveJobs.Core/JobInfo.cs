using System;
using System.Collections.Generic;

namespace MassiveJobs.Core
{
    public sealed class JobInfo
    {
        public Type JobType { get; set; } = null!;
        public Type ArgsType { get; set; } = null!;
        public object? Args { get; set; }
        public DateTime? RunAtUtc { get; set; }

        public bool HasErrors { get; set; }
        public int? Retries { get; set; }
        public string? Err { get; set; }
        public int? TimeoutMs { get; set; }

        public string? GroupKey { get; set; }

        public PeriodicRunInfo? PeriodicRunInfo { get; set; }

        /// <summary>
        /// The periodic job whose run published this job, when it has <see cref="PeriodicJobAttribute.DisableConcurrentExecution"/>:
        /// the publisher puts it in the message's <see cref="Worker.PeriodicJobIdHeader"/>, and the worker that runs the job
        /// reports back when it has finished (<see cref="PeriodicDone"/>).
        /// </summary>
        internal string? PeriodicJobId { get; set; }

        /// <summary>
        /// The continuations of this job (<see cref="ContinueWith"/>), or those read from its message: they travel with
        /// it, and its retries, until it has finished.
        /// </summary>
        internal List<JobContinuationEntry>? Continuations { get; set; }

        /// <summary>The longest <c>delay</c> of a continuation (<see cref="ContinueWith"/>): ten years.</summary>
        internal static readonly TimeSpan MaxContinuationDelay = TimeSpan.FromDays(3650);

        /// <summary>
        /// Adds a job that's published when this one has finished: by default when it succeeded, see
        /// <see cref="JobContinuation"/>. Returns <paramref name="continuation"/>, so that a chain reads in order:
        /// <c>import.ContinueWith(rebuild).ContinueWith(mail)</c>.
        /// <para>
        /// The continuation travels in this job's message, so add it before publishing this job. It runs as an ordinary job,
        /// in the immediate or long-running queues (by its timeout): at once, or <paramref name="delay"/> after this job has
        /// finished. It can't have a run time of its own. A continuation that's skipped (its condition isn't met) counts as
        /// failed for its own continuations.
        /// </para>
        /// </summary>
        /// <param name="continuation">The job to publish.</param>
        /// <param name="when">On which outcome of this job.</param>
        /// <param name="delay">How long after this job has finished the continuation runs, in whole milliseconds (rounded);
        /// null or zero: at once. At most ten years.</param>
        public JobInfo ContinueWith(JobInfo continuation, JobContinuation when = JobContinuation.OnSuccess, TimeSpan? delay = null)
        {
            if (continuation == null) throw new ArgumentNullException(nameof(continuation));
            if (ReferenceEquals(continuation, this)) throw new ArgumentException("A job can't continue itself", nameof(continuation));

            if (delay < TimeSpan.Zero || delay > MaxContinuationDelay)
            {
                throw new ArgumentOutOfRangeException(nameof(delay), delay, "A continuation's delay must be from zero to ten years");
            }

            // The wire format has whole milliseconds: 0.5 ms is none, as it would be once read from the message.
            var delayMs = delay.HasValue ? (long)Math.Round(delay.Value.TotalMilliseconds) : 0;
            var entry = new JobContinuationEntry
            {
                When = when,
                Delay = delayMs > 0 ? TimeSpan.FromTicks(delayMs * TimeSpan.TicksPerMillisecond) : (TimeSpan?)null,
                Job = continuation
            };
            (Continuations ??= new List<JobContinuationEntry>()).Add(entry);
            return continuation;
        }

        /// <summary>A job without arguments, e.g. to continue another job with (<see cref="ContinueWith"/>).</summary>
        public static JobInfo For<TJob>()
        {
            return For<TJob, VoidArgs>(null);
        }

        public JobInfo ToImmediateJob()
        {
            return new JobInfo
            {
                JobType = JobType,
                ArgsType = ArgsType,
                Args = Args,
                Retries = Retries,
                Err = Err,
                TimeoutMs = TimeoutMs,
                HasErrors = false,
                RunAtUtc = null,
                GroupKey = null,
                PeriodicRunInfo = null
            };
        }

        public static JobInfo For<TJob, TJobArgs>(TJobArgs? jobArgs, string? groupKey = null, int? jobTimeoutMs = null, PeriodicRunInfo? periodicRunInfo = null)
        {
            return For<TJob, TJobArgs>(jobArgs, null, groupKey, jobTimeoutMs, periodicRunInfo);
        }

        public static JobInfo For<TJob, TJobArgs>(TJobArgs? jobArgs, DateTime? runAtUtc, string? groupKey = null, int? jobTimeoutMs = null, PeriodicRunInfo? periodicRunInfo = null)
        {
            return new JobInfo
            {
                RunAtUtc = runAtUtc,
                JobType = typeof(TJob),
                ArgsType = typeof(TJobArgs),
                Args = jobArgs,
                TimeoutMs = jobTimeoutMs,
                GroupKey = groupKey,
                PeriodicRunInfo = periodicRunInfo
            };
        }
    }
}
