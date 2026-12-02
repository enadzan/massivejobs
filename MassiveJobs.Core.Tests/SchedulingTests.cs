using System;
using System.Diagnostics;
using System.Threading;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Memory;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// Scheduled jobs and retries are delayed by the broker in the queue they run from; periodic jobs are defined in
    /// code and chain their runs as delayed messages.
    /// </summary>
    [TestClass]
    public class SchedulingTests : InMemoryTestBase
    {
        // .NET Framework knows only Windows time zone ids; .NET 6+ accepts both kinds on every OS.
        private const string SarajevoTimeZoneId =
#if NETFRAMEWORK
            "Central European Standard Time";
#else
            "Europe/Sarajevo";
#endif

        private FailingRoutePublisher _publisher;

        private void BuildCountingDelays(Action<IServiceCollection> configure = null)
        {
            Build(services =>
            {
                services.AddSingleton<InMemoryMessagePublisher>();
                services.AddSingleton<IMessagePublisher>(sp =>
                    _publisher = new FailingRoutePublisher(sp.GetRequiredService<InMemoryMessagePublisher>(), null));
                configure?.Invoke(services);
            });
        }

        private void BuildWithPeriodic(Action<JobsBuilder> definePeriodicJobs)
        {
            Build(services => definePeriodicJobs(JobsBuilder.Configure(services)));
        }

        [TestMethod]
        public void Scheduled_job_waits_in_its_queue_and_runs_on_time()
        {
            BuildCountingDelays();

            var stopwatch = Stopwatch.StartNew();
            CountingJob.Publish(TimeSpan.FromSeconds(2), null);

            Assert.AreEqual(1, _publisher.DelayedPublishCount, "published as a delayed message");
            Assert.AreEqual(1, Messages.GetCount(ImmediateQueue), "it waits in the queue it runs from");

            Thread.Sleep(1500);
            Assert.AreEqual(0, Counter.Value, "must not run early");

            WaitFor(() => Counter.Value == 1, 2000);

            Assert.AreEqual(1, Counter.Value);
            Assert.IsTrue(stopwatch.ElapsedMilliseconds >= 1950, $"ran after {stopwatch.ElapsedMilliseconds} ms, before it was due");
            WaitFor(() => Messages.GetCount() == 0, 2000);
            Assert.AreEqual(0, Messages.GetCount());
        }

        [TestMethod]
        public void Scheduled_long_running_job_waits_in_the_long_running_queue()
        {
            BuildCountingDelays();

            CountingJob.Publish(TimeSpan.FromMinutes(5), 20_000);

            Assert.AreEqual(1, Messages.GetCount(string.Format(Settings.LongRunningQueueNameTemplate, 0)));
            Assert.AreEqual(0, Messages.GetCount(ImmediateQueue));
        }

        [TestMethod]
        public void Failed_job_is_retried_later_from_its_own_queue()
        {
            BuildCountingDelays();

            FailingJob.Publish();

            // The first retry is due 15-44 s after the failure: a delayed message in the immediate queue.
            WaitFor(() => _publisher.DelayedPublishCount == 1, 3000);
            WaitFor(() => Messages.GetCount(ImmediateQueue) == 1, 1000);

            Assert.AreEqual(1, _publisher.DelayedPublishCount);
            Assert.AreEqual(1, Messages.GetCount(ImmediateQueue));
            Assert.AreEqual(0, Messages.GetCount(Settings.FailedQueueName));
        }

        [TestMethod]
        public void Periodic_job_runs_on_its_schedule()
        {
            BuildWithPeriodic(b => b.WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("every-second", PeriodicSchedule.Every(1))));

            Thread.Sleep(3600);
            var runs = Counter.Value;

            // Runs at each whole second: 3 or 4 in 3.6 s, depending on where in the second the test started.
            Assert.IsTrue(runs >= 3 && runs <= 4, $"expected 3-4 runs in 3.6 s, got {runs}");
            Assert.IsTrue(Messages.GetCount(PeriodicQueue) >= 1, "the next run waits in the periodic queue");
        }

        [TestMethod]
        public void Copies_of_a_run_from_several_apps_run_once()
        {
            BuildWithPeriodic(b => b.WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("copies", PeriodicSchedule.Every(1))));

            // What other apps' seeders do: publish the next run again. Three extra copies of each of the next runs.
            var registry = Services.GetRequiredService<PeriodicJobRegistry>();
            Assert.IsTrue(registry.TryGet("copies", out var entry));
            var publisher = Services.GetRequiredService<IJobPublisher>();

            var first = PeriodicSchedule.Every(1).NextAfter(DateTime.UtcNow);
            for (var i = 0; i < 3; i++)
            {
                for (var copy = 0; copy < 3; copy++)
                {
                    publisher.Publish(entry.CreateRunMessage(first.AddSeconds(i)));
                }
            }

            Thread.Sleep(3600);
            var runs = Counter.Value;

            Assert.IsTrue(runs >= 3 && runs <= 4, $"expected 3-4 runs in 3.6 s, got {runs}");
        }

        [TestMethod]
        public void Run_of_a_periodic_job_this_app_does_not_define_is_dropped()
        {
            // The app knows "kept"; a run of "removed" (e.g. left by an older deployment) comes due.
            BuildWithPeriodic(b => b.WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("kept", PeriodicSchedule.Cron("0 0 0 1 1 ?"))));

            var removed = new PeriodicJobRegistry(new[] { PeriodicJobDefinition.For<CountingJob>("removed", PeriodicSchedule.Every(1)) },
                Services.GetRequiredService<IJobSerializer>(), Services.GetRequiredService<JobRegistry>());
            removed.TryGet("removed", out var entry);

            Services.GetRequiredService<IJobPublisher>().Publish(entry.CreateRunMessage(DateTime.UtcNow.AddMilliseconds(300)));

            Thread.Sleep(1500);

            Assert.AreEqual(0, Counter.Value);
            Assert.AreEqual(1, Messages.GetCount(PeriodicQueue), "only the next run of 'kept' (next new year) is left");
        }

        [TestMethod]
        public void Run_of_another_version_of_a_definition_is_dropped()
        {
            BuildWithPeriodic(b => b.WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("changed", PeriodicSchedule.Cron("0 0 0 1 1 ?"))));

            // The same id with another schedule: another version.
            var old = new PeriodicJobRegistry(new[] { PeriodicJobDefinition.For<CountingJob>("changed", PeriodicSchedule.Every(1)) },
                Services.GetRequiredService<IJobSerializer>(), Services.GetRequiredService<JobRegistry>());
            old.TryGet("changed", out var oldEntry);
            Services.GetRequiredService<PeriodicJobRegistry>().TryGet("changed", out var currentEntry);
            Assert.AreNotEqual(currentEntry.Version, oldEntry.Version);

            Services.GetRequiredService<IJobPublisher>().Publish(oldEntry.CreateRunMessage(DateTime.UtcNow.AddMilliseconds(300)));

            Thread.Sleep(1500);

            Assert.AreEqual(0, Counter.Value);
        }

        [TestMethod]
        public void Late_run_runs_once_and_the_missed_runs_are_skipped()
        {
            // Every hour, so the seeder's run is far away; a run from an hour ago comes in (no worker ran at its time).
            BuildWithPeriodic(b => b.WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("late", PeriodicSchedule.Every(3600))));

            Services.GetRequiredService<PeriodicJobRegistry>().TryGet("late", out var entry);
            var hourAgo = PeriodicSchedule.Every(3600).NextAfter(DateTime.UtcNow.AddHours(-2));
            Services.GetRequiredService<IJobPublisher>().Publish(entry.CreateRunMessage(hourAgo));

            WaitFor(() => Counter.Value == 1, 2000);
            Thread.Sleep(500);

            Assert.AreEqual(1, Counter.Value, "one run, not one per missed hour");
        }

        [TestMethod]
        public void Same_definitions_have_the_same_version_on_every_app()
        {
            Build();

            PeriodicJobRegistry NewRegistry(PeriodicJobDefinition definition) => new PeriodicJobRegistry(new[] { definition },
                Services.GetRequiredService<IJobSerializer>(), Services.GetRequiredService<JobRegistry>());

            string Version(PeriodicJobDefinition definition)
            {
                NewRegistry(definition).TryGet(definition.Id, out var entry);
                return entry.Version;
            }

            var cron = PeriodicSchedule.Cron("0 0/5 * ? * *");

            Assert.AreEqual(Version(PeriodicJobDefinition.For<ArgsJob, int>("a", cron, 1)), Version(PeriodicJobDefinition.For<ArgsJob, int>("a", cron, 1)));
            Assert.AreNotEqual(Version(PeriodicJobDefinition.For<ArgsJob, int>("a", cron, 1)), Version(PeriodicJobDefinition.For<ArgsJob, int>("a", cron, 2)),
                "the arguments are part of the definition");
            Assert.AreNotEqual(Version(PeriodicJobDefinition.For<ArgsJob, int>("a", cron, 1)), Version(PeriodicJobDefinition.For<ArgsJob, int>("a", cron, 1, 20_000)),
                "the timeout is part of the definition");
            Assert.AreNotEqual(Version(PeriodicJobDefinition.For<ArgsJob, int>("a", cron, 1)),
                Version(PeriodicJobDefinition.For<ArgsJob, int>("a", PeriodicSchedule.Cron("0 0/5 * ? * *", SarajevoTimeZoneId), 1)),
                "the time zone is part of the definition");
        }

        [TestMethod]
        public void A_periodic_job_id_can_be_defined_once()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
            {
                BuildWithPeriodic(b => b
                    .WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("twice", PeriodicSchedule.Every(1)))
                    .WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("twice", PeriodicSchedule.Every(2))));
            });
        }

        [TestMethod]
        public void Interval_schedules_are_aligned_to_the_interval()
        {
            var every60 = PeriodicSchedule.Every(60);
            var after = new DateTime(2026, 12, 2, 10, 20, 30, 500, DateTimeKind.Utc);

            Assert.AreEqual(new DateTime(2026, 12, 2, 10, 21, 0, DateTimeKind.Utc), every60.NextAfter(after));
            Assert.AreEqual(new DateTime(2026, 12, 2, 10, 22, 0, DateTimeKind.Utc), every60.NextAfter(new DateTime(2026, 12, 2, 10, 21, 0, DateTimeKind.Utc)),
                "a run time itself is not after itself");
            Assert.AreEqual(new DateTime(2026, 12, 2, 10, 20, 45, DateTimeKind.Utc), PeriodicSchedule.Every(15).NextAfter(after));
        }

        [TestMethod]
        public void Cron_schedules_are_in_utc_unless_a_time_zone_is_given()
        {
            var after = new DateTime(2026, 12, 2, 10, 20, 30, DateTimeKind.Utc);

            Assert.AreEqual(new DateTime(2026, 12, 3, 8, 0, 0, DateTimeKind.Utc), PeriodicSchedule.Cron("0 0 8 * * ?").NextAfter(after));

            // 08:00 in Sarajevo is 07:00 UTC in winter
            Assert.AreEqual(new DateTime(2026, 12, 3, 7, 0, 0, DateTimeKind.Utc), PeriodicSchedule.Cron("0 0 8 * * ?", SarajevoTimeZoneId).NextAfter(after));
        }

        // ReSharper disable ClassNeverInstantiated.Local
        private class CountingJob : Job<CountingJob>
        {
            private readonly Counter _counter;

            public CountingJob(Counter counter)
            {
                _counter = counter;
            }

            public override void Perform()
            {
                Interlocked.Increment(ref _counter.Value);
            }
        }

        private class ArgsJob : Job<ArgsJob, int>
        {
            public override void Perform(int args)
            {
            }
        }

        private class FailingJob : Job<FailingJob>
        {
            public override void Perform()
            {
                throw new InvalidOperationException("fails");
            }
        }
        // ReSharper restore ClassNeverInstantiated.Local
    }
}
