using System;

using MassiveJobs.Core.Cron;

namespace MassiveJobs.Core
{
    /// <summary>
    /// When a periodic job runs: a cron expression in a time zone (UTC by default), or a fixed interval.
    /// The run times depend only on the schedule, never on when an app started, so every app computes the same ones
    /// (that's how copies of the same run from several apps are recognized as one).
    /// </summary>
    internal sealed class PeriodicSchedule
    {
        private readonly CronSequenceGenerator? _cron;

        private PeriodicSchedule(string? cronExpression, string? timeZoneId, int intervalSeconds)
        {
            CronExpression = cronExpression;
            TimeZoneId = timeZoneId;
            IntervalSeconds = intervalSeconds;

            if (cronExpression != null)
            {
                var timeZone = string.IsNullOrWhiteSpace(timeZoneId) ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
                _cron = new CronSequenceGenerator(cronExpression, timeZone);
            }
        }

        /// <summary>The cron expression (6 fields, with seconds), or null for an interval schedule.</summary>
        public string? CronExpression { get; }

        /// <summary>The time zone of the cron expression; null is UTC.</summary>
        public string? TimeZoneId { get; }

        /// <summary>The interval of an interval schedule, or 0 for a cron schedule.</summary>
        public int IntervalSeconds { get; }

        /// <summary>
        /// A cron expression with seconds, e.g. <c>0 0/5 * ? * *</c> (every 5 minutes), in <paramref name="timeZoneId"/>
        /// (a system time zone id; null is UTC).
        /// </summary>
        /// <remarks>
        /// .NET 6+ accepts IANA (<c>Europe/Sarajevo</c>) and Windows (<c>Central European Standard Time</c>) ids on every OS;
        /// .NET Framework only Windows ids. The id is part of the definition's version, so apps sharing a periodic job must
        /// use the same id string: a fleet that mixes .NET Framework and Linux apps needs the Windows id everywhere.
        /// </remarks>
        public static PeriodicSchedule Cron(string cronExpression, string? timeZoneId = null)
        {
            if (!CronSequenceGenerator.IsValidExpression(cronExpression))
            {
                throw new ArgumentException($"Invalid cron expression ('{cronExpression}')", nameof(cronExpression));
            }

            return new PeriodicSchedule(cronExpression, string.IsNullOrWhiteSpace(timeZoneId) ? null : timeZoneId, 0);
        }

        /// <summary>
        /// Every <paramref name="seconds"/> seconds, at multiples of the interval since 1970-01-01 UTC (every 60 s runs at
        /// each full minute).
        /// </summary>
        public static PeriodicSchedule Every(int seconds)
        {
            if (seconds <= 0) throw new ArgumentOutOfRangeException(nameof(seconds), "The interval must be positive");
            return new PeriodicSchedule(null, null, seconds);
        }

        /// <inheritdoc cref="Every(int)"/>
        public static PeriodicSchedule Every(TimeSpan interval)
        {
            if (interval.Ticks % TimeSpan.TicksPerSecond != 0) throw new ArgumentException("The interval must be whole seconds", nameof(interval));
            return Every(checked((int)interval.TotalSeconds));
        }

        public static implicit operator PeriodicSchedule(string cronExpression) => Cron(cronExpression);

        /// <summary>
        /// The first run time after <paramref name="afterUtc"/>.
        /// </summary>
        public DateTime NextAfter(DateTime afterUtc)
        {
            if (afterUtc.Kind != DateTimeKind.Utc) afterUtc = DateTime.SpecifyKind(afterUtc, DateTimeKind.Utc);

            if (_cron != null) return _cron.NextUtc(afterUtc);

            var intervalTicks = IntervalSeconds * TimeSpan.TicksPerSecond;
            var sinceEpoch = afterUtc.Ticks - UnixEpochTicks;
            var next = (sinceEpoch / intervalTicks + 1) * intervalTicks;

            return new DateTime(UnixEpochTicks + next, DateTimeKind.Utc);
        }

        public override string ToString()
        {
            return CronExpression != null
                ? $"cron '{CronExpression}' {TimeZoneId ?? "UTC"}"
                : $"every {IntervalSeconds} s";
        }

        private static readonly long UnixEpochTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
    }
}
