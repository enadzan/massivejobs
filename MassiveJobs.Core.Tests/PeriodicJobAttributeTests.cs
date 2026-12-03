using System;
using System.Collections.Concurrent;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static MassiveJobs.Core.Tests.TestUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// The jobs here aren't derived from Job, so the assembly scan of the other tests doesn't register them (their periodic
    /// jobs would run there too): each test registers what it needs.
    /// </summary>
    [TestClass]
    public class PeriodicJobAttributeTests : InMemoryTestBase
    {
        private static readonly ConcurrentQueue<string> Configs = new ConcurrentQueue<string>();

        [TestMethod]
        public void Registering_a_job_reads_its_periodic_jobs()
        {
            var registration = JobRegistration.Create<TwoSchedulesJob>();
            var jobs = registration.PeriodicJobs.OrderBy(d => d.Id).ToList();

            Assert.AreEqual(2, jobs.Count);

            Assert.AreEqual("nightly", jobs[0].Id);
            Assert.AreEqual("0 0 3 * * ?", jobs[0].Schedule.CronExpression);
            Assert.AreEqual("UTC", jobs[0].Schedule.TimeZoneId);
            Assert.AreEqual("night", jobs[0].Args);
            Assert.AreEqual(60000, jobs[0].TimeoutMs);

            Assert.AreEqual("often", jobs[1].Id);
            Assert.AreEqual(30, jobs[1].Schedule.IntervalSeconds);
            Assert.IsNull(jobs[1].Args);
            Assert.IsNull(jobs[1].TimeoutMs);

            Assert.IsTrue(jobs.All(d => d.JobType == typeof(TwoSchedulesJob) && d.ArgsType == typeof(string)));
        }

        [TestMethod]
        public void Invalid_attributes_fail_the_registration()
        {
            foreach (var (name, create) in new (string, Func<JobRegistration>)[]
                     {
                         (nameof(BadCronJob), () => JobRegistration.Create<BadCronJob>()),
                         (nameof(UnknownTimeZoneJob), () => JobRegistration.Create<UnknownTimeZoneJob>()),
                         (nameof(ConfigWithoutStringJob), () => JobRegistration.Create<ConfigWithoutStringJob>()),
                         (nameof(IntArgsJob), () => JobRegistration.Create<IntArgsJob>()),
                         (nameof(EmptyIdJob), () => JobRegistration.Create<EmptyIdJob>()),
                         (nameof(TimeZoneOnIntervalJob), () => JobRegistration.Create<TimeZoneOnIntervalJob>()),
                         (nameof(ZeroIntervalJob), () => JobRegistration.Create<ZeroIntervalJob>())
                     })
            {
                var ex = Assert.ThrowsExactly<ArgumentException>(() => create(), name);
                StringAssert.Contains(ex.Message, "[PeriodicJob]", name);
            }
        }

        [TestMethod]
        public void Periodic_jobs_of_a_registered_job_run_with_their_configs()
        {
            while (Configs.TryDequeue(out _)) { }

            // On the fake clock: on the real one, a slow CI machine could miss the 3 s for the runs of both.
            UseFakeTime();
            Build(services => services.AddMassiveJobs().WithJob<ConfigJob>());

            // The seeder publishes the first run of each, at the next whole second.
            WaitFor(() => Messages.GetDelayedCount(PeriodicQueue) == 2, 5000);
            Assert.AreEqual(2, Messages.GetDelayedCount(PeriodicQueue), "the first runs of a and b");

            Time.Advance(TimeSpan.FromSeconds(1));
            WaitFor(() => Configs.Contains("a") && Configs.Contains("b"), 5000);

            CollectionAssert.IsSubsetOf(new[] { "a", "b" }, Configs.Distinct().ToList());
        }

        [TestMethod]
        public void A_periodic_job_id_on_two_jobs_fails_at_startup()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                Build(services => services.AddMassiveJobs().WithJob<SameIdJob1>().WithJob<SameIdJob2>()));
        }

        [PeriodicJob("often", 30)]
        [PeriodicJob("nightly", "0 0 3 * * ?", TimeZone = "UTC", Config = "night", TimeoutMs = 60000)]
        internal class TwoSchedulesJob
        {
            public void Perform(string config)
            {
            }
        }

        [PeriodicJob("a", 1, Config = "a")]
        [PeriodicJob("b", 1, Config = "b")]
        internal class ConfigJob
        {
            public void Perform(string config) => Configs.Enqueue(config);
        }

        [PeriodicJob("same", 60)]
        internal class SameIdJob1
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("same", 60)]
        internal class SameIdJob2
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("bad-cron", "not a cron")]
        internal class BadCronJob
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("unknown-tz", "0 0 3 * * ?", TimeZone = "No/Such_Zone")]
        internal class UnknownTimeZoneJob
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("config", 60, Config = "x")]
        internal class ConfigWithoutStringJob
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("int-args", 60)]
        internal class IntArgsJob
        {
            public void Perform(int args)
            {
            }
        }

        [PeriodicJob(" ", 60)]
        internal class EmptyIdJob
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("tz-interval", 60, TimeZone = "UTC")]
        internal class TimeZoneOnIntervalJob
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("zero", 0)]
        internal class ZeroIntervalJob
        {
            public void Perform()
            {
            }
        }
    }
}
