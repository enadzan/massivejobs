using System;
using System.Linq;
using System.Threading;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Memory;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// Periodic jobs with DisableConcurrentExecution: a run publishes the job only once the job of the run before it has
    /// finished (succeeded, or failed and ran out of retries). The runs in between publish only the next run.
    /// </summary>
    [TestClass]
    public class PeriodicConcurrencyTests : InMemoryTestBase
    {
        private readonly Gate _gate = new Gate();
        private readonly Attempts _attempts = new Attempts();
        private FailingRoutePublisher _publisher;

        [TestCleanup]
        public void ReleaseJobs()
        {
            // A job still blocked would hold up the shutdown.
            _gate.Open();
        }

        private void BuildWith(PeriodicJobDefinition definition, string failingQueue = null)
        {
            UseFakeTime();

            // The seeder publishes the first run and then waits a day.
            Options.PeriodicSeedInterval = TimeSpan.FromDays(1);

            Build(services =>
            {
                services.AddSingleton(_gate);
                services.AddSingleton(_attempts);
                services.AddMassiveJobs().WithPeriodicJob(definition);

                if (failingQueue != null)
                {
                    services.AddSingleton<InMemoryMessagePublisher>();
                    services.AddSingleton<IMessagePublisher>(sp => _publisher = new FailingRoutePublisher(
                        sp.GetRequiredService<InMemoryMessagePublisher>(), failingQueue, timeProvider: sp.GetRequiredService<TimeProvider>())
                    {
                        FailuresLeft = 0
                    });
                }
            });

            WaitFor(() => Messages.GetDelayedCount(PeriodicQueue) == 1, 2000);
            Assert.AreEqual(1, Messages.GetDelayedCount(PeriodicQueue), "the first run");
        }

        [TestMethod]
        public void Runs_are_skipped_while_the_job_runs()
        {
            BuildWith(PeriodicJobDefinition.For<GatedJob>("gated", PeriodicSchedule.Every(1), 5000, disableConcurrentExecution: true));

            // The seeder's copy of the 10:00:01 run comes 5 s after its time: a run the chain published comes first.
            Time.Advance(TimeSpan.FromSeconds(1));
            Assert.AreEqual(0, Counter.Value, "the seeded run waits 5 s more");

            Time.Advance(TimeSpan.FromSeconds(5));
            WaitFor(() => Counter.Value == 1, 2000);
            Assert.AreEqual(1, Counter.Value, "the first run starts the job, which waits at the gate");

            // The job is still running: the next runs publish only the run after them.
            for (var i = 0; i < 3; i++)
            {
                WaitFor(() => Messages.GetDelayedCount(PeriodicQueue) == 1 && Messages.GetCount(PeriodicQueue) == 1, 2000);
                Time.Advance(TimeSpan.FromSeconds(1));
                WaitFor(() => Messages.GetCount(PeriodicQueue) == 1 && Messages.GetDelayedCount(PeriodicQueue) == 1, 2000);
            }

            Assert.AreEqual(1, Counter.Value, "runs skipped while the job runs");
            Assert.AreEqual(1, Messages.GetCount(ImmediateQueue), "only the running job");

            // It finishes and reports back; the next run runs it again.
            _gate.Open();
            WaitFor(() => Messages.GetCount(ImmediateQueue) == 0 && IsSettled(), 2000);
            Time.Advance(TimeSpan.FromSeconds(1));

            WaitFor(() => Counter.Value == 2, 2000);
            Assert.AreEqual(2, Counter.Value, "the run after the job finished");
        }

        [TestMethod]
        public void Runs_are_skipped_while_the_job_waits_for_a_retry()
        {
            _attempts.FailFirst = 1;
            BuildWith(PeriodicJobDefinition.For<FlakyJob>("flaky", PeriodicSchedule.Every(1), 5000, disableConcurrentExecution: true));

            // The first attempt fails; its retry waits in the immediate queue (15 to 44 s).
            Time.Advance(TimeSpan.FromSeconds(6));
            WaitFor(() => _attempts.Count == 1 && Messages.GetDelayedCount(ImmediateQueue) == 1 && IsSettled(), 2000);
            Assert.AreEqual(1, Messages.GetDelayedCount(ImmediateQueue), "the retry");

            Time.Advance(TimeSpan.FromSeconds(1));
            WaitFor(() => IsSettled(), 2000);
            Assert.AreEqual(1, _attempts.Count, "the run while the retry waits is skipped");

            // The retry succeeds and reports back: the run after it runs the job again.
            Time.Advance(TimeSpan.FromSeconds(45));
            WaitFor(() => _attempts.Count == 2 && Messages.GetCount(ImmediateQueue) == 0 && IsSettled(), 2000);
            Assert.AreEqual(2, _attempts.Count, "the retry ran, and the run that came meanwhile was skipped");

            Time.Advance(TimeSpan.FromSeconds(1));
            WaitFor(() => _attempts.Count == 3, 2000);
            Assert.AreEqual(3, _attempts.Count, "the run after the retry finished");
        }

        [TestMethod]
        public void A_job_that_ran_out_of_retries_has_finished()
        {
            Options.MaxRetries = 0;
            _attempts.FailFirst = 1;
            BuildWith(PeriodicJobDefinition.For<FlakyJob>("failing", PeriodicSchedule.Every(1), 5000, disableConcurrentExecution: true));

            Time.Advance(TimeSpan.FromSeconds(6));
            WaitFor(() => _attempts.Count == 1 && Messages.GetCount(Options.FailedQueueName) == 1 && IsSettled(), 2000);
            Assert.AreEqual(1, Messages.GetCount(Options.FailedQueueName), "no retries: the failed queue");

            Time.Advance(TimeSpan.FromSeconds(1));
            WaitFor(() => _attempts.Count == 2, 2000);
            Assert.AreEqual(2, _attempts.Count, "the next run runs it again");
        }

        [TestMethod]
        public void A_lost_report_blocks_the_runs_until_all_attempts_could_have_run()
        {
            // No retries: the job counts as finished after its timeout, 1 s and a minute.
            Options.MaxRetries = 0;
            BuildWith(PeriodicJobDefinition.For<GatedJob>("lost", PeriodicSchedule.Every(1), 5000, disableConcurrentExecution: true),
                failingQueue: PeriodicQueue);
            _gate.Open();
            _publisher.FailingTypeTag = PeriodicDone.TypeTag;
            _publisher.FailuresLeft = 1;

            Time.Advance(TimeSpan.FromSeconds(6));
            WaitFor(() => Counter.Value == 1 && _publisher.FailuresLeft == 0 && Messages.GetCount(ImmediateQueue) == 0 && IsSettled(), 2000);
            Assert.AreEqual(0, _publisher.FailuresLeft, "the report was lost");

            Time.Advance(TimeSpan.FromSeconds(1));
            WaitFor(() => IsSettled(), 2000);
            Assert.AreEqual(1, Counter.Value, "skipped: the job might still run");

            Time.Advance(TimeSpan.FromSeconds(70));
            WaitFor(() => Counter.Value == 2, 2000);
            Assert.AreEqual(2, Counter.Value, "after 5 s + 1 s + 1 min the job counts as finished");
        }

        [TestMethod]
        public void A_lost_report_of_a_job_without_retries_blocks_only_its_timeout_and_a_minute()
        {
            // [JobRetry(0)] on the job, the options' 25 retries for the others: the job's own retries count.
            BuildWith(PeriodicJobDefinition.For<NoRetryGatedJob>("lost-no-retry", PeriodicSchedule.Every(1), 5000, disableConcurrentExecution: true),
                failingQueue: PeriodicQueue);
            _gate.Open();
            _publisher.FailingTypeTag = PeriodicDone.TypeTag;
            _publisher.FailuresLeft = 1;

            Time.Advance(TimeSpan.FromSeconds(6));
            WaitFor(() => Counter.Value == 1 && _publisher.FailuresLeft == 0 && Messages.GetCount(ImmediateQueue) == 0 && IsSettled(), 2000);
            Assert.AreEqual(0, _publisher.FailuresLeft, "the report was lost");

            Time.Advance(TimeSpan.FromSeconds(70));
            WaitFor(() => Counter.Value == 2, 2000);
            Assert.AreEqual(2, Counter.Value, "after 5 s + 1 s + 1 min, not after 25 retries' worth");
        }

        [TestMethod]
        public void An_app_without_memory_of_the_job_trusts_the_run()
        {
            // What an app that just took over the periodic queue sees: a run published by another app while the job ran.
            BuildWith(PeriodicJobDefinition.For<GatedJob>("taken-over", PeriodicSchedule.Every(3600), 5000, disableConcurrentExecution: true));
            _gate.Open();

            Assert.IsTrue(Services.GetRequiredService<PeriodicJobRegistry>().TryGet("taken-over", out var entry));
            var publisher = Services.GetRequiredService<IJobPublisher>();
            var now = Time.GetUtcNow().UtcDateTime;

            publisher.Publish(entry.CreateRunMessage(now.AddSeconds(1), inFlightUntilUtc: now.AddMinutes(30)));
            Time.Advance(TimeSpan.FromSeconds(1));
            WaitFor(() => IsSettled(), 2000);
            Assert.AreEqual(0, Counter.Value, "skipped: the job another app published may still run");

            // The job reports back to this app: the next run runs it.
            Services.GetRequiredService<IMessagePublisher>().PublishAsync(PeriodicQueue, new[] { PeriodicDone.Create("taken-over") })
                .GetAwaiter().GetResult();
            WaitFor(() => IsSettled(), 2000);

            publisher.Publish(entry.CreateRunMessage(now.AddSeconds(2), inFlightUntilUtc: now.AddMinutes(30)));
            Time.Advance(TimeSpan.FromSeconds(1));
            WaitFor(() => Counter.Value == 1, 2000);
            Assert.AreEqual(1, Counter.Value, "this app knows the job finished: what the run says doesn't count");
        }

        [TestMethod]
        public void Needs_a_timeout()
        {
            var ex = Assert.ThrowsExactly<ArgumentException>(() =>
                PeriodicJobDefinition.For<GatedJob>("no-timeout", PeriodicSchedule.Every(1), disableConcurrentExecution: true));
            StringAssert.Contains(ex.Message, "TimeoutMs");

            var attributeEx = Assert.ThrowsExactly<ArgumentException>(() => JobRegistration.Create<NoTimeoutJob>());
            StringAssert.Contains(attributeEx.Message, "TimeoutMs");
        }

        [TestMethod]
        public void Is_part_of_the_version_only_when_set()
        {
            Build();

            string Version(PeriodicJobDefinition definition)
            {
                var registry = new PeriodicJobRegistry(new[] { definition }, Services.GetRequiredService<IJobSerializer>(),
                    Services.GetRequiredService<JobRegistry>());
                return registry.Entries.Single().Version;
            }

            var schedule = PeriodicSchedule.Every(60);
            var plain = Version(PeriodicJobDefinition.For<GatedJob>("v", schedule, 5000));

            Assert.AreEqual(plain, Version(PeriodicJobDefinition.For<GatedJob>("v", schedule, 5000, disableConcurrentExecution: false)));
            Assert.AreNotEqual(plain, Version(PeriodicJobDefinition.For<GatedJob>("v", schedule, 5000, disableConcurrentExecution: true)));
        }

        /// <summary>Every message due has been handled: what's left waits for its time.</summary>
        private bool IsSettled()
        {
            return Messages.GetCount(PeriodicQueue) == Messages.GetDelayedCount(PeriodicQueue)
                   && Messages.GetCount(ImmediateQueue) == Messages.GetDelayedCount(ImmediateQueue);
        }

        internal class Gate
        {
            private readonly ManualResetEventSlim _open = new ManualResetEventSlim();

            public void Open() => _open.Set();
            public void Wait() => _open.Wait(TimeSpan.FromSeconds(30));
        }

        internal class Attempts
        {
            public int FailFirst;
            public int Count;
        }

        // ReSharper disable ClassNeverInstantiated.Global
        internal class GatedJob : Job<GatedJob>
        {
            private readonly Counter _counter;
            private readonly Gate _gate;

            public GatedJob(Counter counter, Gate gate)
            {
                _counter = counter;
                _gate = gate;
            }

            public override void Perform()
            {
                Interlocked.Increment(ref _counter.Value);
                _gate.Wait();
            }
        }

        [JobRetry(0)]
        internal class NoRetryGatedJob : Job<NoRetryGatedJob>
        {
            private readonly Counter _counter;
            private readonly Gate _gate;

            public NoRetryGatedJob(Counter counter, Gate gate)
            {
                _counter = counter;
                _gate = gate;
            }

            public override void Perform()
            {
                Interlocked.Increment(ref _counter.Value);
                _gate.Wait();
            }
        }

        internal class FlakyJob : Job<FlakyJob>
        {
            private readonly Attempts _attempts;

            public FlakyJob(Attempts attempts)
            {
                _attempts = attempts;
            }

            public override void Perform()
            {
                if (Interlocked.Increment(ref _attempts.Count) <= _attempts.FailFirst) throw new InvalidOperationException("fails");
            }
        }

        // Not derived from Job: the assembly scan of the other tests would find its attribute and fail.
        [PeriodicJob("no-timeout", 60, DisableConcurrentExecution = true)]
        internal class NoTimeoutJob
        {
            public void Perform()
            {
            }
        }
        // ReSharper restore ClassNeverInstantiated.Global
    }
}
