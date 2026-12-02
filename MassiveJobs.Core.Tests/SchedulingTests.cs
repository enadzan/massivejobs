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
    /// The scheduling redesign (plan C1/C2, decision D2): far-future jobs go to the broker's delay queues instead of
    /// being held, and held periodic definitions are refreshed without creating duplicates.
    /// </summary>
    [TestClass]
    public class SchedulingTests : InMemoryTestBase
    {
        private FailingRoutePublisher _publisher;

        private void BuildCountingDelays()
        {
            Build(services =>
            {
                services.AddSingleton<InMemoryMessagePublisher>();
                services.AddSingleton<IMessagePublisher>(sp =>
                    _publisher = new FailingRoutePublisher(sp.GetRequiredService<InMemoryMessagePublisher>(), null));
            });
        }

        [TestMethod]
        public void Job_due_beyond_the_horizon_goes_through_the_delay_queue_and_runs_on_time()
        {
            Settings.SchedulingHorizon = TimeSpan.FromMilliseconds(500);
            BuildCountingDelays();

            var stopwatch = Stopwatch.StartNew();
            CountingJob.Publish(TimeSpan.FromSeconds(2), null);

            WaitFor(() => _publisher.DelayedPublishCount > 0, 2000);
            Assert.AreEqual(1, _publisher.DelayedPublishCount, "the job should have been sent to the delay queue once");
            Assert.AreEqual(1, Messages.GetCount(ScheduledQueue), "the delayed job still counts as a message of the scheduled queue");
            Assert.AreEqual(0, Counter.Value);

            WaitFor(() => Counter.Value == 1, 4000);

            Assert.AreEqual(1, Counter.Value);
            Assert.IsTrue(stopwatch.ElapsedMilliseconds >= 1900, $"ran after {stopwatch.ElapsedMilliseconds} ms, before it was due");
            WaitFor(() => Messages.GetCount() == 0, 2000);
            Assert.AreEqual(0, Messages.GetCount());
        }

        [TestMethod]
        public void Job_due_within_the_horizon_is_held_not_delayed()
        {
            BuildCountingDelays(); // default horizon: 1 minute

            CountingJob.Publish(TimeSpan.FromSeconds(1), null);

            WaitFor(() => Counter.Value == 1, 3000);

            Assert.AreEqual(1, Counter.Value);
            Assert.AreEqual(0, _publisher.DelayedPublishCount);
        }

        [TestMethod]
        public void Retry_due_beyond_the_horizon_goes_through_the_delay_queue()
        {
            // The first retry is due 15-44 s after the failure.
            Settings.SchedulingHorizon = TimeSpan.FromSeconds(5);
            BuildCountingDelays();

            FailingJob.Publish();

            WaitFor(() => _publisher.DelayedPublishCount > 0, 5000);

            Assert.AreEqual(1, _publisher.DelayedPublishCount);
            Assert.AreEqual(1, Messages.GetCount(Settings.ErrorQueueName), "the retry is in the error queue's delay");
        }

        [TestMethod]
        public void Periodic_definitions_are_refreshed_without_duplicating_runs()
        {
            Settings.PeriodicRefreshInterval = TimeSpan.FromMilliseconds(300);
            Build();

            CountingJob.PublishPeriodic("refreshed", 1);

            // About 10 refreshes happen in this time. Each one must replace the held definition, not add a second.
            Thread.Sleep(3500);
            var runs = Counter.Value;

            Assert.IsTrue(runs >= 2 && runs <= 4, $"expected about 3 runs in 3.5 s, got {runs}");
            // A refresh or a run briefly has the new copy and the old delivery; wait that out.
            WaitFor(() => Messages.GetCount(PeriodicQueue) == 1, 1000);
            Assert.AreEqual(1, Messages.GetCount(PeriodicQueue), "exactly one live definition");
        }

        [TestMethod]
        public void Publishing_a_periodic_job_again_does_not_add_a_second_definition()
        {
            Build();

            CountingJob.PublishPeriodic("restart", 1);
            CountingJob.PublishPeriodic("restart", 1); // e.g. the app restarted and published it again

            Thread.Sleep(2500);

            Assert.IsTrue(Counter.Value <= 3, $"expected at most 3 runs in 2.5 s, got {Counter.Value}");
            // A refresh or a run briefly has the new copy and the old delivery; wait that out.
            WaitFor(() => Messages.GetCount(PeriodicQueue) == 1, 1000);
            Assert.AreEqual(1, Messages.GetCount(PeriodicQueue), "exactly one live definition");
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
