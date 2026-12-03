using System;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Makes the job run periodically, in every app that registers it (<see cref="MassiveJobsBuilder.WithJob{TJob}"/> or
    /// <see cref="MassiveJobsBuilder.WithJobsFromAssembly"/>). A class can have several, each with its own id, e.g. with
    /// different configs.
    /// <para>
    /// The job takes no arguments, or a string, which gets <see cref="Config"/>. The run times depend only on the schedule:
    /// a cron expression (with seconds) in UTC or in <see cref="TimeZone"/>, or an interval aligned to multiples of it since
    /// 1970-01-01 UTC (every 60 s runs at each full minute). Every app computes the same ones.
    /// </para>
    /// <para>
    /// Changing the attribute (schedule, config, timeout) or the job's tag makes a new version of the periodic job, which
    /// replaces the old one. Removing it stops the periodic job: its pending run is dropped when it comes due.
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public sealed class PeriodicJobAttribute : Attribute
    {
        /// <param name="id">The periodic job's id: the same in every app, unique among the app's periodic jobs.</param>
        /// <param name="cronExpression">With seconds, e.g. <c>0 0/5 * ? * *</c> (every 5 minutes).</param>
        public PeriodicJobAttribute(string id, string cronExpression)
        {
            Id = id;
            CronExpression = cronExpression;
        }

        /// <param name="id">The periodic job's id: the same in every app, unique among the app's periodic jobs.</param>
        /// <param name="intervalSeconds">Runs at multiples of the interval since 1970-01-01 UTC.</param>
        public PeriodicJobAttribute(string id, int intervalSeconds)
        {
            Id = id;
            IntervalSeconds = intervalSeconds;
        }

        public string Id { get; }

        /// <summary>The cron expression, or null for an interval.</summary>
        public string? CronExpression { get; }

        /// <summary>The interval in seconds, or 0 for a cron expression.</summary>
        public int IntervalSeconds { get; }

        /// <summary>
        /// The time zone of the cron expression; UTC if it's not set. .NET 6+ accepts IANA (<c>Europe/Sarajevo</c>) and
        /// Windows ids on every OS, .NET Framework only Windows ids. The id is part of the version: apps sharing the job must
        /// use the same string.
        /// </summary>
        public string? TimeZone { get; set; }

        /// <summary>Passed to the job's string argument, which it needs then.</summary>
        public string? Config { get; set; }

        /// <summary>The job's timeout in milliseconds; 0 (the default) for none.</summary>
        public int TimeoutMs { get; set; }

        /// <summary>
        /// Skips runs while the job of an earlier run hasn't finished, instead of running them at the same time. The job has
        /// finished when it succeeded, or failed and ran out of retries: runs are skipped while it waits for a retry too.
        /// With the default 25 retries a job that keeps failing blocks its runs for about three weeks: you might want to
        /// change the max retries with <see cref="JobRetryAttribute"/>.
        /// <para>
        /// Needs a <see cref="TimeoutMs"/>. In case the job's report that it finished is lost, it counts as finished once all
        /// its attempts could have run: each one's timeout, plus the delays between the retries. The job should stop when its
        /// timeout cancels it: a job that runs on after it was abandoned can overlap the next run.
        /// </para>
        /// </summary>
        public bool DisableConcurrentExecution { get; set; }
    }
}
