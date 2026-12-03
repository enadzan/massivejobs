using System;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Marks a message as one run of a periodic job (the message's <see cref="JobInfo.GroupKey"/> is the periodic job's
    /// id). The periodic worker turns it into the job to run and publishes the next run as a delayed message.
    /// The property names and order are the wire format.
    /// </summary>
    public sealed class PeriodicRunInfo
    {
        /// <summary>The time of this run.</summary>
        public DateTime RunTimeUtc { get; set; }

        /// <summary>
        /// The version of the definition that scheduled this run. A run whose version isn't the definition an app has
        /// for the id (or whose id it doesn't have at all) is dropped: the definition changed or was removed.
        /// </summary>
        public string Version { get; set; } = null!;

        /// <summary>The schedule's interval in seconds (0 for cron). For information only.</summary>
        public int IntervalSeconds { get; set; }

        /// <summary>The schedule's cron expression. For information only.</summary>
        public string? CronExpression { get; set; }

        /// <summary>The schedule's time zone id. For information only.</summary>
        public string? TimeZoneId { get; set; }

        /// <summary>
        /// For a periodic job with <see cref="PeriodicJobAttribute.DisableConcurrentExecution"/>: until when the job of an
        /// earlier run may still be running, as the app that published this run knew it. An app that hasn't handled runs of
        /// the job yet (it just took over the periodic queue) skips the run until then. Null for other jobs, and in the
        /// runs the apps publish at start.
        /// </summary>
        public DateTime? InFlightUntilUtc { get; set; }
    }
}
