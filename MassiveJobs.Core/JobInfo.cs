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

        /// <summary>
        /// Adds a job that's published when this one has finished: by default when it succeeded, see
        /// <see cref="JobContinuation"/>. Returns <paramref name="continuation"/>, so that a chain reads in order:
        /// <c>import.ContinueWith(rebuild).ContinueWith(mail)</c>.
        /// <para>
        /// The continuation travels in this job's message, so add it before publishing this job. It runs as an ordinary job,
        /// now, in the immediate or long-running queues (by its timeout): it can't have a run time. A continuation that's
        /// skipped (its condition isn't met) counts as failed for its own continuations.
        /// </para>
        /// </summary>
        public JobInfo ContinueWith(JobInfo continuation, JobContinuation when = JobContinuation.OnSuccess)
        {
            if (continuation == null) throw new ArgumentNullException(nameof(continuation));
            if (ReferenceEquals(continuation, this)) throw new ArgumentException("A job can't continue itself", nameof(continuation));

            (Continuations ??= new List<JobContinuationEntry>()).Add(new JobContinuationEntry { When = when, Job = continuation });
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
