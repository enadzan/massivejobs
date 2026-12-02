using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Cron;

namespace MassiveJobs.Core.Tests.Cron
{
    /// <summary>
    /// The next times of cron expressions in time zones, around the changes of daylight saving time (ported from XactJobs).
    /// Past dates (2025), so a new tzdata doesn't change them. Like Hangfire (Cronos) and Quartz.NET 4: the local times the
    /// clocks skip run at the end of the gap, once; a local time that occurs twice runs the first time, and also the second
    /// time if the expression has an interval in its seconds, minutes or hours.
    /// </summary>
    [TestClass]
    public class CronDaylightSavingTests
    {
        // Europe/Zagreb: 2025-03-30 02:00 CET (+1) becomes 03:00 CEST (+2), at 01:00Z; 2025-10-26 03:00 CEST becomes 02:00 CET, at 01:00Z
        private const string Zagreb = "Europe/Zagreb";

        // America/New_York: 2025-03-09 02:00 EST (-5) becomes 03:00 EDT (-4), at 07:00Z; 2025-11-02 02:00 EDT becomes 01:00 EST, at 06:00Z
        private const string NewYork = "America/New_York";

        // Australia/Sydney: 2025-10-05 02:00 AEST (+10) becomes 03:00 AEDT (+11), at 2025-10-04 16:00Z
        private const string Sydney = "Australia/Sydney";

        // Australia/Lord_Howe, half an hour: 2025-10-05 02:00 (+10:30) becomes 02:30 (+11), at 2025-10-04 15:30Z;
        // 2025-04-06 02:00 (+11) becomes 01:30 (+10:30), at 2025-04-05 15:00Z
        private const string LordHowe = "Australia/Lord_Howe";

        [TestMethod]
        [DataRow("0 0 0 * * *", "2025-01-01T10:00:00Z", "2025-01-02T00:00:00Z")]
        [DataRow("*/15 * * * * *", "2025-01-01T10:00:00Z", "2025-01-01T10:00:15Z")]
        [DataRow("*/15 * * * * *", "2025-01-01T10:00:00.5Z", "2025-01-01T10:00:15Z")]
        [DataRow("*/15 * * * * *", "2025-01-01T09:59:59.9Z", "2025-01-01T10:00:00Z")]
        [DataRow("0 30 9 * * MON", "2025-01-01T10:00:00Z", "2025-01-06T09:30:00Z")]
        [DataRow("0 0 0 29 2 *", "2025-01-01T00:00:00Z", "2028-02-29T00:00:00Z")]
        public void Utc_gives_the_next_time_after(string expression, string from, string expected)
        {
            Assert.AreEqual(Utc(expected), Next(expression, TimeZoneInfo.Utc, from));
        }

        [TestMethod]
        [DataRow("2025-01-15T12:00:00Z", "2025-01-16T08:00:00Z")] // CET, +1
        [DataRow("2025-07-15T12:00:00Z", "2025-07-16T07:00:00Z")] // CEST, +2
        public void Time_zone_runs_at_the_local_time(string from, string expected)
        {
            Assert.AreEqual(Utc(expected), Next("0 0 9 * * *", Zone(Zagreb), from));
        }

        [TestMethod]
        public void Time_zone_matches_the_day_of_the_local_time()
        {
            // 23:30 CET on Sunday is 22:30Z: a job on Mondays at 00:00 local runs half an hour later, still on Sunday in UTC
            Assert.AreEqual(Utc("2025-01-05T23:00:00Z"), Next("0 0 0 * * MON", Zone(Zagreb), "2025-01-05T22:30:00Z"));
        }

        [TestMethod]
        public void Gap_time_the_clocks_skip_runs_at_the_end_of_the_gap_once()
        {
            // 02:30 doesn't exist on 2025-03-30: it runs at 03:00 CEST, then at 02:30 CEST the next day
            AssertSequence(new[] { "2025-03-29T01:30:00Z", "2025-03-30T01:00:00Z", "2025-03-31T00:30:00Z" },
                Sequence("0 30 2 * * *", Zone(Zagreb), "2025-03-28T12:00:00Z", 3));
        }

        [TestMethod]
        public void Gap_interval_times_the_clocks_skip_run_once_at_the_end_of_the_gap()
        {
            // 01:45 CET, then 02:00, 02:15, 02:30, 02:45 and 03:00 are all 03:00 CEST, once, then 03:15 CEST
            AssertSequence(new[] { "2025-03-30T00:45:00Z", "2025-03-30T01:00:00Z", "2025-03-30T01:15:00Z" },
                Sequence("0 */15 * * * *", Zone(Zagreb), "2025-03-30T00:30:00Z", 3));
        }

        [TestMethod]
        [DataRow(NewYork, "0 30 2 * * *", "2025-03-08T12:00:00Z", "2025-03-09T07:00:00Z")]
        [DataRow(Sydney, "0 30 2 * * *", "2025-10-04T00:00:00Z", "2025-10-04T16:00:00Z")]
        [DataRow(LordHowe, "0 15 2 * * *", "2025-10-04T00:00:00Z", "2025-10-04T15:30:00Z")]
        public void Gap_in_other_time_zones_runs_at_the_end_of_the_gap(string zone, string expression, string from, string expected)
        {
            Assert.AreEqual(Utc(expected), Next(expression, Zone(zone), from));
        }

        [TestMethod]
        public void Overlap_fixed_time_runs_the_first_time_only()
        {
            // 02:30 occurs twice on 2025-10-26: at 02:30 CEST (00:30Z) and at 02:30 CET (01:30Z)
            AssertSequence(new[] { "2025-10-26T00:30:00Z", "2025-10-27T01:30:00Z" },
                Sequence("0 30 2 * * *", Zone(Zagreb), "2025-10-25T12:00:00Z", 2));
        }

        [TestMethod]
        [DataRow("2025-10-26T01:10:00Z")] // 02:10 CET, the second time through the overlap, before 02:30
        [DataRow("2025-10-26T00:50:00Z")] // 02:50 CEST, the first time through, after 02:30
        public void Overlap_fixed_time_from_within_the_overlap_skips_the_second_time(string from)
        {
            Assert.AreEqual(Utc("2025-10-27T01:30:00Z"), Next("0 30 2 * * *", Zone(Zagreb), from));
        }

        [TestMethod]
        public void Overlap_interval_runs_both_times()
        {
            // 02:00 and 02:30 CEST, then 02:00 and 02:30 CET, then 03:00 CET: every 30 minutes
            AssertSequence(
                new[] { "2025-10-26T00:00:00Z", "2025-10-26T00:30:00Z", "2025-10-26T01:00:00Z", "2025-10-26T01:30:00Z", "2025-10-26T02:00:00Z" },
                Sequence("0 */30 * * * *", Zone(Zagreb), "2025-10-25T23:45:00Z", 5));
        }

        [TestMethod]
        public void Overlap_interval_from_within_the_second_time_goes_on()
        {
            // 02:10 CET: the next is 02:30 CET
            Assert.AreEqual(Utc("2025-10-26T01:30:00Z"), Next("0 */30 * * * *", Zone(Zagreb), "2025-10-26T01:10:00Z"));
        }

        [TestMethod]
        [DataRow("0 0 1-3 * * *", true)] // a range of hours
        [DataRow("0 0 1-2,4 * * *", true)] // a range in a list
        [DataRow("0 0 2,4 * * *", false)] // a list of fixed hours
        public void Overlap_range_of_hours_is_an_interval(string expression, bool runsTwice)
        {
            var runs = Sequence(expression, Zone(Zagreb), "2025-10-25T23:30:00Z", 2);

            // 02:00 CEST, then 02:00 CET if it's an interval, otherwise 03:00 or 04:00 CET
            Assert.AreEqual(Utc("2025-10-26T00:00:00Z"), runs[0]);
            Assert.AreEqual(runsTwice, runs[1] == Utc("2025-10-26T01:00:00Z"));
        }

        [TestMethod]
        public void Overlap_in_new_york_fixed_time_runs_the_first_time_only()
        {
            // 01:30 EDT (05:30Z), not 01:30 EST (06:30Z)
            AssertSequence(new[] { "2025-11-02T05:30:00Z", "2025-11-03T06:30:00Z" },
                Sequence("0 30 1 * * *", Zone(NewYork), "2025-11-01T12:00:00Z", 2));
        }

        /// <summary>
        /// An interval stays an interval in real time across both changes, also by half an hour: every minute is 60 seconds
        /// after the one before, and every hour an hour after the one before.
        /// </summary>
        [TestMethod]
        [DataRow(Zagreb, "0 * * * * *", 60, "2025-03-29T22:00:00Z")]
        [DataRow(Zagreb, "0 * * * * *", 60, "2025-10-25T22:00:00Z")]
        [DataRow(Zagreb, "0 0 * * * *", 3600, "2025-03-29T12:00:00Z")]
        [DataRow(Zagreb, "0 0 * * * *", 3600, "2025-10-25T12:00:00Z")]
        [DataRow(NewYork, "0 * * * * *", 60, "2025-11-02T03:00:00Z")]
        [DataRow(LordHowe, "0 * * * * *", 60, "2025-10-04T12:00:00Z")]
        [DataRow(LordHowe, "0 * * * * *", 60, "2025-04-05T12:00:00Z")]
        public void Interval_keeps_its_length_in_real_time_across_the_changes(string zone, string expression, int seconds, string from)
        {
            var runs = Sequence(expression, Zone(zone), from, 24 * 3600 / seconds);

            for (var i = 1; i < runs.Count; i++)
            {
                Assert.AreEqual(TimeSpan.FromSeconds(seconds), runs[i] - runs[i - 1], $"between {runs[i - 1]:O} and {runs[i]:O}");
            }
        }

        [TestMethod]
        public void Next_utc_returns_utc_and_refuses_other_kinds()
        {
            var generator = new CronSequenceGenerator("0 0 0 * * *", Zone(Zagreb));

            Assert.AreEqual(DateTimeKind.Utc, generator.NextUtc(DateTime.UtcNow).Kind);
            Assert.ThrowsExactly<ArgumentException>(() => generator.NextUtc(DateTime.Now));
        }

        private static void AssertSequence(string[] expected, List<DateTime> actual)
        {
            CollectionAssert.AreEqual(expected.Select(Utc).ToList(), actual);
        }

        private static DateTime Next(string expression, TimeZoneInfo zone, string from)
        {
            return new CronSequenceGenerator(expression, zone).NextUtc(Utc(from));
        }

        private static List<DateTime> Sequence(string expression, TimeZoneInfo zone, string from, int count)
        {
            var generator = new CronSequenceGenerator(expression, zone);
            var runs = new List<DateTime>();
            var time = Utc(from);

            for (var i = 0; i < count; i++)
            {
                time = generator.NextUtc(time);
                runs.Add(time);
            }

            return runs;
        }

        private static DateTime Utc(string time)
        {
            return DateTime.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        }

        // .NET Framework knows only Windows time zone ids; .NET 6+ accepts both kinds on every OS.
        private static TimeZoneInfo Zone(string id)
        {
#if NETFRAMEWORK
            switch (id)
            {
                case Zagreb: id = "Central European Standard Time"; break;
                case NewYork: id = "Eastern Standard Time"; break;
                case Sydney: id = "AUS Eastern Standard Time"; break;
                case LordHowe: id = "Lord Howe Standard Time"; break;
            }
#endif
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
    }
}
