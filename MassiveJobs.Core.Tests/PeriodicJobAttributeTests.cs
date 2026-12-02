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
            var registration = JobRegistration.Create(typeof(TwoSchedulesJob));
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
            foreach (var type in new[]
                     {
                         typeof(BadCronJob), typeof(UnknownTimeZoneJob), typeof(ConfigWithoutStringJob), typeof(IntArgsJob),
                         typeof(EmptyIdJob), typeof(TimeZoneOnIntervalJob), typeof(ZeroIntervalJob)
                     })
            {
                var ex = Assert.ThrowsExactly<ArgumentException>(() => JobRegistration.Create(type), type.Name);
                StringAssert.Contains(ex.Message, "[PeriodicJob]", type.Name);
            }
        }

        [TestMethod]
        public void Periodic_jobs_of_a_registered_job_run_with_their_configs()
        {
            while (Configs.TryDequeue(out _)) { }

            Build(services => services.AddMassiveJobs().WithJob<ConfigJob>());

            WaitFor(() => Configs.Contains("a") && Configs.Contains("b"), 3000);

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
        private class TwoSchedulesJob
        {
            public void Perform(string config)
            {
            }
        }

        [PeriodicJob("a", 1, Config = "a")]
        [PeriodicJob("b", 1, Config = "b")]
        private class ConfigJob
        {
            public void Perform(string config) => Configs.Enqueue(config);
        }

        [PeriodicJob("same", 60)]
        private class SameIdJob1
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("same", 60)]
        private class SameIdJob2
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("bad-cron", "not a cron")]
        private class BadCronJob
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("unknown-tz", "0 0 3 * * ?", TimeZone = "No/Such_Zone")]
        private class UnknownTimeZoneJob
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("config", 60, Config = "x")]
        private class ConfigWithoutStringJob
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("int-args", 60)]
        private class IntArgsJob
        {
            public void Perform(int args)
            {
            }
        }

        [PeriodicJob(" ", 60)]
        private class EmptyIdJob
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("tz-interval", 60, TimeZone = "UTC")]
        private class TimeZoneOnIntervalJob
        {
            public void Perform()
            {
            }
        }

        [PeriodicJob("zero", 0)]
        private class ZeroIntervalJob
        {
            public void Perform()
            {
            }
        }
    }
}
