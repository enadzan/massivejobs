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
    }
}
