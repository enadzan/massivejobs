using System;
using System.Diagnostics;
using System.Threading;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core;

namespace MassiveJobs.RabbitMqBroker.Tests
{
    /// <summary>
    /// The scheduling redesign against a real broker: delay tiers (TTL + dead-lettering) and periodic refreshes.
    /// Uses its own name prefix, so its queues don't mix with the other tests' queues.
    /// </summary>
    [TestClass]
    public class RabbitMqSchedulingTest
    {
        private static int _performCount;
        private ServiceProvider _services;

        [TestInitialize]
        public void TestInit()
        {
            _performCount = 0;
        }

        [TestCleanup]
        public void TestCleanup()
        {
            JobsBuilder.DisposeJobs();
            _services?.Dispose();
        }

        private void Build(string prefix, Action<MassiveJobsSettings> configure = null)
        {
            var settings = new MassiveJobsSettings(prefix)
            {
                ImmediateWorkersCount = 1,
                ScheduledWorkersCount = 1,
                PeriodicWorkersCount = 1,
                LongRunningWorkersCount = 1
            };
            configure?.Invoke(settings);

            var services = new ServiceCollection();
            services.AddLogging();

            var builder = JobsBuilder.Configure(services)
                .WithDefaultImplementations(settings)
                .WithRabbitMqBroker(s => s.VirtualHost = "massivejobs.tests");

            _services = services.BuildServiceProvider();
            builder.Build(_services);
        }

        [TestMethod]
        [TestCategory("Slow")]
        public void Job_scheduled_beyond_the_horizon_round_trips_through_the_delay_tier()
        {
            Build("tiers.");

            var stopwatch = Stopwatch.StartNew();

            // Beyond the 1-minute horizon: goes to the 1m delay tier, is dead-lettered back to the scheduled queue
            // after 60 s, then held for the remaining 5 s. Nothing is held unacknowledged for longer than that.
            CountingJob.Publish(TimeSpan.FromSeconds(65), null);

            Thread.Sleep(TimeSpan.FromSeconds(55));
            Assert.AreEqual(0, _performCount, "must not run early");

            var deadline = Stopwatch.StartNew();
            while (_performCount == 0 && deadline.Elapsed < TimeSpan.FromSeconds(25))
            {
                Thread.Sleep(100);
            }

            Assert.AreEqual(1, _performCount);
            Assert.IsTrue(stopwatch.Elapsed >= TimeSpan.FromSeconds(64.5), $"ran after {stopwatch.Elapsed}");
        }

        [TestMethod]
        public void Periodic_job_keeps_its_rate_while_its_definition_is_refreshed()
        {
            Build("refresh.", s => s.PeriodicRefreshInterval = TimeSpan.FromMilliseconds(700));

            CountingJob.PublishPeriodic("refreshed", 2);
            CountingJob.PublishPeriodic("refreshed", 2); // duplicate, ignored

            // About 10 refreshes through the broker in this time; each must replace the held definition.
            Thread.Sleep(TimeSpan.FromSeconds(7));

            Assert.IsTrue(_performCount >= 2 && _performCount <= 4, $"expected about 3 runs in 7 s, got {_performCount}");

            CountingJob.CancelPeriodic("refreshed");
            Thread.Sleep(TimeSpan.FromSeconds(1));
            var afterCancel = _performCount;

            Thread.Sleep(TimeSpan.FromSeconds(3));
            Assert.AreEqual(afterCancel, _performCount, "a cancelled periodic job must not run again");
        }

        private class CountingJob : Job<CountingJob>
        {
            public override void Perform()
            {
                Interlocked.Increment(ref _performCount);
            }
        }
    }
}
