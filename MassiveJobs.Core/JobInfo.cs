using System;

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
