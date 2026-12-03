using System;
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
                services.AddSingleton<IMessagePublisher>(sp => _publisher = new FailingRoutePublisher(
                    sp.GetRequiredService<InMemoryMessagePublisher>(), null, timeProvider: sp.GetRequiredService<TimeProvider>()));
                configure?.Invoke(services);
            });
        }

        private void BuildWithPeriodic(Action<MassiveJobsBuilder> definePeriodicJobs)
        {
            Build(services => definePeriodicJobs(services.AddMassiveJobs()));
        }

        [TestMethod]
        public void Scheduled_job_waits_in_its_queue_and_runs_on_time()
        {
            UseFakeTime();
            BuildCountingDelays();

            CountingJob.Publish(TimeSpan.FromSeconds(2), null);

            Assert.AreEqual(1, _publisher.DelayedPublishCount, "published as a delayed message");
            Assert.AreEqual(1, Messages.GetDelayedCount(ImmediateQueue), "it waits in the queue it runs from");

            Time.Advance(TimeSpan.FromMilliseconds(1999));
            Assert.AreEqual(1, Messages.GetDelayedCount(ImmediateQueue), "must not be delivered early");
            Assert.AreEqual(0, Counter.Value);

            Time.Advance(TimeSpan.FromMilliseconds(1));
            WaitFor(() => Counter.Value == 1 && Messages.GetCount() == 0, 2000);

            Assert.AreEqual(1, Counter.Value);
            Assert.AreEqual(0, Messages.GetCount());
        }

        [TestMethod]
        public void Scheduled_long_running_job_waits_in_the_long_running_queue()
        {
            BuildCountingDelays();

            CountingJob.Publish(TimeSpan.FromMinutes(5), 20_000);

            Assert.AreEqual(1, Messages.GetCount(string.Format(Options.LongRunningQueueNameTemplate, 0)));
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
            Assert.AreEqual(0, Messages.GetCount(Options.FailedQueueName));
        }

        [TestMethod]
        public void Periodic_job_runs_on_its_schedule()
        {
            UseFakeTime();
            BuildWithPeriodic(b => b.WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("every-second", PeriodicSchedule.Every(1))));

            // The seeder publishes the first run, at the next whole second (0.75 s after the start).
            WaitFor(() => Messages.GetDelayedCount(PeriodicQueue) == 1, 2000);
            Assert.AreEqual(1, Messages.GetDelayedCount(PeriodicQueue));

            Time.Advance(TimeSpan.FromMilliseconds(700));
            Assert.AreEqual(0, Counter.Value, "not before its time");

            // Each second: one run, and the next one waits in the periodic queue.
            Time.Advance(TimeSpan.FromMilliseconds(50));
            for (var second = 1; second <= 5; second++)
            {
                WaitFor(() => Counter.Value == second && Messages.GetDelayedCount(PeriodicQueue) == 1 && Messages.GetCount(ImmediateQueue) == 0, 2000);
                Assert.AreEqual(second, Counter.Value, $"run {second}");
                Assert.AreEqual(1, Messages.GetDelayedCount(PeriodicQueue), $"the run after run {second}");

                Time.Advance(TimeSpan.FromSeconds(1));
            }
        }

        [TestMethod]
        public void Copies_of_a_run_from_several_apps_run_once()
        {
            UseFakeTime();
            BuildWithPeriodic(b => b.WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("copies", PeriodicSchedule.Every(1))));
            WaitFor(() => Messages.GetDelayedCount(PeriodicQueue) == 1, 2000);

            // What other apps' seeders do: publish the next run again. Three extra copies of each of the next runs.
            var registry = Services.GetRequiredService<PeriodicJobRegistry>();
            Assert.IsTrue(registry.TryGet("copies", out var entry));
            var publisher = Services.GetRequiredService<IJobPublisher>();

            var first = PeriodicSchedule.Every(1).NextAfter(Time.GetUtcNow().UtcDateTime);
            for (var i = 0; i < 3; i++)
            {
                for (var copy = 0; copy < 3; copy++)
                {
                    publisher.Publish(entry.CreateRunMessage(first.AddSeconds(i)));
                }
            }

            // Four copies of each run come due at once; one runs, and only that one publishes the next run.
            Time.Advance(TimeSpan.FromMilliseconds(750));
            for (var run = 1; run <= 3; run++)
            {
                WaitFor(() => Counter.Value == run && IsSettled(), 2000);
                Assert.AreEqual(run, Counter.Value, $"run {run}");

                Time.Advance(TimeSpan.FromSeconds(1));
            }

            WaitFor(() => Counter.Value == 4 && IsSettled(), 2000);
            Assert.AreEqual(4, Counter.Value, "the chain goes on after the copies");
            Assert.AreEqual(1, Messages.GetCount(PeriodicQueue), "one next run");
        }

        [TestMethod]
        public void Run_whose_next_run_fails_to_publish_runs_the_job_once()
        {
            UseFakeTime();
            BuildPeriodicWithFailingQueue(PeriodicQueue);

            // The next run is published before the job: if that fails, the job isn't published either, and the
            // redelivered run publishes both. Published together, the job went out, and the redelivered run published it again.
            _publisher.FailuresLeft = 1;
            Time.Advance(TimeSpan.FromMinutes(60));

            AdvanceUntil(() => _publisher.FailuresLeft < 0 && Messages.GetCount(PeriodicQueue) == 1 && IsSettled());
            Assert.AreEqual(-1, _publisher.FailuresLeft, "the first publish of the next run fails, the second succeeds");
            Assert.AreEqual(1, Counter.Value, "the job runs once");
            Assert.AreEqual(1, Messages.GetDelayedCount(PeriodicQueue), "the next run waits");

            Time.Advance(TimeSpan.FromMinutes(60));
            AdvanceUntil(() => Counter.Value == 2 && IsSettled());
            Assert.AreEqual(2, Counter.Value, "the chain goes on");
        }

        [TestMethod]
        public void Run_whose_job_fails_to_publish_runs_the_job_once()
        {
            UseFakeTime();
            BuildPeriodicWithFailingQueue(ImmediateQueue);

            // The next run went out before the job failed: the redelivered run publishes it again, a copy dropped when due.
            _publisher.FailuresLeft = 1;
            Time.Advance(TimeSpan.FromMinutes(60));

            AdvanceUntil(() => _publisher.FailuresLeft < 0 && Counter.Value == 1 && IsSettled());
            Assert.AreEqual(-1, _publisher.FailuresLeft, "the first publish of the job fails, the second succeeds");
            Assert.AreEqual(1, Counter.Value, "the job runs once");

            Time.Advance(TimeSpan.FromMinutes(60));
            AdvanceUntil(() => Counter.Value >= 2 && Messages.GetCount(PeriodicQueue) == 1 && IsSettled());
            Assert.AreEqual(2, Counter.Value, "the next run runs once, its copy is dropped");
            Assert.AreEqual(1, Messages.GetDelayedCount(PeriodicQueue), "one next run");
        }

        /// <summary>
        /// An hourly periodic job (first run at 11:00, 59:59.75 after the start), with publishes to
        /// <paramref name="failingQueue"/> failing while <see cref="FailingRoutePublisher.FailuresLeft"/> is positive (0 at first).
        /// Returns once the seeder has published the first run.
        /// </summary>
        private void BuildPeriodicWithFailingQueue(string failingQueue)
        {
            // The seeder publishes the first run and then waits a day: its copies would use up the failures.
            Options.PeriodicSeedInterval = TimeSpan.FromDays(1);

            Build(services =>
            {
                services.AddMassiveJobs().WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("hourly", PeriodicSchedule.Every(3600)));
                services.AddSingleton<InMemoryMessagePublisher>();
                services.AddSingleton<IMessagePublisher>(sp => _publisher = new FailingRoutePublisher(
                    sp.GetRequiredService<InMemoryMessagePublisher>(), failingQueue, timeProvider: sp.GetRequiredService<TimeProvider>())
                {
                    FailuresLeft = 0
                });
            });

            WaitFor(() => Messages.GetDelayedCount(PeriodicQueue) == 1, 2000);
            Assert.AreEqual(1, Messages.GetDelayedCount(PeriodicQueue), "the first run");
        }

        /// <summary>
        /// Advances the fake clock half a second at a time until the condition holds (or about 5 s of real time pass):
        /// for waits behind a worker's restart backoff, whose timer starts at a moment the test can't see.
        /// </summary>
        private void AdvanceUntil(Func<bool> condition)
        {
            WaitFor(() =>
            {
                if (condition()) return true;
                Time.Advance(TimeSpan.FromMilliseconds(500));
                return false;
            }, 5000);
        }

        /// <summary>Every message due has been handled: what's left waits for its time.</summary>
        private bool IsSettled()
        {
            return Messages.GetCount(PeriodicQueue) == Messages.GetDelayedCount(PeriodicQueue)
                   && Messages.GetCount(ImmediateQueue) == Messages.GetDelayedCount(ImmediateQueue);
        }

        [TestMethod]
        public void Run_of_a_periodic_job_this_app_does_not_define_is_dropped()
        {
            // The app knows "kept"; a run of "removed" (e.g. left by an older deployment) comes due.
            UseFakeTime();
            BuildWithPeriodic(b => b.WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("kept", PeriodicSchedule.Cron("0 0 0 1 1 ?"))));
            WaitFor(() => Messages.GetDelayedCount(PeriodicQueue) == 1, 2000);

            var removed = new PeriodicJobRegistry(new[] { PeriodicJobDefinition.For<CountingJob>("removed", PeriodicSchedule.Every(1)) },
                Services.GetRequiredService<IJobSerializer>(), Services.GetRequiredService<JobRegistry>());
            removed.TryGet("removed", out var entry);

            Services.GetRequiredService<IJobPublisher>().Publish(entry.CreateRunMessage(Time.GetUtcNow().UtcDateTime.AddMilliseconds(300)));
            Time.Advance(TimeSpan.FromMilliseconds(300));

            // The worker publishes a run's job before it acknowledges the run: once the run is gone, so is any chance of it running.
            WaitFor(() => Messages.GetCount(PeriodicQueue) == 1, 2000);
            Assert.AreEqual(1, Messages.GetCount(PeriodicQueue), "only the next run of 'kept' (next new year) is left");
            Assert.AreEqual(0, Messages.GetCount(ImmediateQueue));
            Assert.AreEqual(0, Counter.Value);
        }

        [TestMethod]
        public void Run_of_another_version_of_a_definition_is_dropped()
        {
            UseFakeTime();
            BuildWithPeriodic(b => b.WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("changed", PeriodicSchedule.Cron("0 0 0 1 1 ?"))));
            WaitFor(() => Messages.GetDelayedCount(PeriodicQueue) == 1, 2000);

            // The same id with another schedule: another version.
            var old = new PeriodicJobRegistry(new[] { PeriodicJobDefinition.For<CountingJob>("changed", PeriodicSchedule.Every(1)) },
                Services.GetRequiredService<IJobSerializer>(), Services.GetRequiredService<JobRegistry>());
            old.TryGet("changed", out var oldEntry);
            Services.GetRequiredService<PeriodicJobRegistry>().TryGet("changed", out var currentEntry);
            Assert.AreNotEqual(currentEntry.Version, oldEntry.Version);

            Services.GetRequiredService<IJobPublisher>().Publish(oldEntry.CreateRunMessage(Time.GetUtcNow().UtcDateTime.AddMilliseconds(300)));
            Time.Advance(TimeSpan.FromMilliseconds(300));

            WaitFor(() => Messages.GetCount(PeriodicQueue) == 1, 2000);
            Assert.AreEqual(1, Messages.GetCount(PeriodicQueue), "only the next run of the current version is left");
            Assert.AreEqual(0, Messages.GetCount(ImmediateQueue));
            Assert.AreEqual(0, Counter.Value);
        }

        [TestMethod]
        public void Late_run_runs_once_and_the_missed_runs_are_skipped()
        {
            // Every hour, so the seeder's run is far away; a run from an hour ago comes in (no worker ran at its time).
            UseFakeTime();
            BuildWithPeriodic(b => b.WithPeriodicJob(PeriodicJobDefinition.For<CountingJob>("late", PeriodicSchedule.Every(3600))));
            WaitFor(() => Messages.GetDelayedCount(PeriodicQueue) == 1, 2000);

            Services.GetRequiredService<PeriodicJobRegistry>().TryGet("late", out var entry);
            var hourAgo = PeriodicSchedule.Every(3600).NextAfter(Time.GetUtcNow().UtcDateTime.AddHours(-2));
            Services.GetRequiredService<IJobPublisher>().Publish(entry.CreateRunMessage(hourAgo));

            WaitFor(() => Counter.Value == 1 && IsSettled(), 2000);

            Assert.AreEqual(1, Counter.Value, "one run, not one per missed hour");
            Assert.AreEqual(0, Messages.GetCount(ImmediateQueue));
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
        internal class CountingJob : Job<CountingJob>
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

        internal class ArgsJob : Job<ArgsJob, int>
        {
            public override void Perform(int args)
            {
            }
        }

        internal class FailingJob : Job<FailingJob>
        {
            public override void Perform()
            {
                throw new InvalidOperationException("fails");
            }
        }
        // ReSharper restore ClassNeverInstantiated.Local
    }
}
