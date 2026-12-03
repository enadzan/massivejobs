using System;
using System.Threading;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// [JobRetry] on a job class: its own number of retries, and optionally its own delays, in place of
    /// MassiveJobsOptions.MaxRetries and the Sidekiq-style delays.
    /// </summary>
    [TestClass]
    public class JobRetryTests : InMemoryTestBase
    {
        private string FailedQueue => Options.FailedQueueName;

        private void AdvanceAndWait(TimeSpan by, Func<bool> condition)
        {
            Time.Advance(by);
            WaitFor(condition, 2000);
        }

        /// <summary>Every message due has been handled: what's left waits for its time.</summary>
        private bool IsSettled() => Messages.GetCount(ImmediateQueue) == Messages.GetDelayedCount(ImmediateQueue);

        [TestMethod]
        public void Retries_as_often_and_as_late_as_the_attribute_says()
        {
            UseFakeTime();
            Build();

            // [JobRetry(3, new[] { 5, 20 })]: retries after 5 s, then 20 s, and 20 s for the third (the last delay repeats).
            ThreeRetriesJob.Publish();

            WaitFor(() => Counter.Value == 1 && Messages.GetDelayedCount(ImmediateQueue) == 1 && IsSettled(), 2000);
            Assert.AreEqual(1, Counter.Value, "the first attempt");

            var delays = new[] { 5, 20, 20 };
            for (var retry = 1; retry <= 3; retry++)
            {
                var attempts = retry;
                AdvanceAndWait(TimeSpan.FromSeconds(delays[retry - 1]) - TimeSpan.FromMilliseconds(100), IsSettled);
                Assert.AreEqual(attempts, Counter.Value, $"retry {retry} not before {delays[retry - 1]} s");

                AdvanceAndWait(TimeSpan.FromMilliseconds(100), () => Counter.Value == attempts + 1 && IsSettled());
                Assert.AreEqual(attempts + 1, Counter.Value, $"retry {retry} after {delays[retry - 1]} s");
            }

            WaitFor(() => Messages.GetCount(FailedQueue) == 1, 2000);
            Assert.AreEqual(1, Messages.GetCount(FailedQueue), "out of retries: the failed queue");
            Assert.AreEqual(0, Messages.GetCount(ImmediateQueue), "no fourth retry");
        }

        [TestMethod]
        public void No_retries_sends_a_failed_job_to_the_failed_queue_at_once()
        {
            UseFakeTime();
            Build();

            NoRetryJob.Publish();

            WaitFor(() => Messages.GetCount(FailedQueue) == 1 && IsSettled(), 2000);
            Assert.AreEqual(1, Counter.Value, "one attempt");
            Assert.AreEqual(1, Messages.GetCount(FailedQueue));
            Assert.AreEqual(0, Messages.GetCount(ImmediateQueue), "no retry");
        }

        [TestMethod]
        public void Without_the_attribute_the_options_apply()
        {
            UseFakeTime();
            Options.MaxRetries = 1;
            Build();

            DefaultRetryJob.Publish();

            WaitFor(() => Counter.Value == 1 && Messages.GetDelayedCount(ImmediateQueue) == 1 && IsSettled(), 2000);

            // The default delay before the first retry is 15 to 44 s.
            AdvanceAndWait(TimeSpan.FromSeconds(14), IsSettled);
            Assert.AreEqual(1, Counter.Value, "not before 15 s");

            AdvanceAndWait(TimeSpan.FromSeconds(31), () => Counter.Value == 2 && Messages.GetCount(FailedQueue) == 1);
            Assert.AreEqual(2, Counter.Value, "one retry (MaxRetries = 1)");
            Assert.AreEqual(1, Messages.GetCount(FailedQueue));
        }

        [TestMethod]
        public void A_plain_job_class_can_have_it()
        {
            UseFakeTime();
            Build(services => services.AddMassiveJobs().WithJob<PlainNoRetryJob>());

            Services.GetRequiredService<IJobPublisher>().Publish<PlainNoRetryJob>();

            WaitFor(() => Messages.GetCount(FailedQueue) == 1 && IsSettled(), 2000);
            Assert.AreEqual(1, Counter.Value, "one attempt");
            Assert.AreEqual(1, Messages.GetCount(FailedQueue));
        }

        [TestMethod]
        public void Derived_job_classes_inherit_it()
        {
            var registration = JobRegistration.Create<DerivedPlainJob>();

            Assert.AreEqual(1, registration.MaxRetries);
            CollectionAssert.AreEqual(new[] { 30 }, (System.Collections.ICollection)registration.RetrySeconds);
        }

        [TestMethod]
        public void An_empty_list_of_delays_means_the_default_delays()
        {
            var registration = JobRegistration.Create<EmptyDelaysJob>();

            Assert.AreEqual(3, registration.MaxRetries);
            Assert.IsNull(registration.RetrySeconds, "as without delays");

            // The default delay before the first retry is 15 to 44 s.
            var from = new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
            var retryAt = RetryTimeGenerator.GetNextRetryTime(0, from, new int[0]);
            Assert.IsTrue(retryAt >= from.AddSeconds(15) && retryAt <= from.AddSeconds(44), retryAt.ToString("O"));
        }

        [TestMethod]
        public void An_empty_list_of_delays_retries_with_the_default_delays()
        {
            UseFakeTime();
            Build(services => services.AddMassiveJobs().WithJob<PlainEmptyDelaysJob>());

            Services.GetRequiredService<IJobPublisher>().Publish<PlainEmptyDelaysJob>();
            WaitFor(() => Counter.Value == 1 && Messages.GetDelayedCount(ImmediateQueue) == 1 && IsSettled(), 2000);

            AdvanceAndWait(TimeSpan.FromSeconds(14), IsSettled);
            Assert.AreEqual(1, Counter.Value, "not before 15 s");

            AdvanceAndWait(TimeSpan.FromSeconds(31), () => Counter.Value == 2 && IsSettled());
            Assert.AreEqual(2, Counter.Value, "the first retry, within 15 to 44 s");
        }

        [TestMethod]
        public void An_invalid_attribute_fails_at_registration()
        {
            var ex = Assert.ThrowsExactly<ArgumentException>(() => JobRegistration.Create<NegativeRetriesJob>());
            StringAssert.Contains(ex.Message, "[JobRetry]");

            ex = Assert.ThrowsExactly<ArgumentException>(() => JobRegistration.Create<NegativeDelayJob>());
            StringAssert.Contains(ex.Message, "delay");
        }

        [TestMethod]
        public void The_limit_of_a_job_that_must_not_overlap_counts_its_own_retries()
        {
            // Each attempt's timeout and 1 s, the delays between the retries, and a minute.
            Assert.AreEqual(TimeSpan.FromSeconds(6 + 60), PeriodicWorker.GetInFlightLimit(5000, 0));
            Assert.AreEqual(TimeSpan.FromSeconds(4 * 6 + (10 + 20 + 20) + 60), PeriodicWorker.GetInFlightLimit(5000, 3, new[] { 10, 20 }));
        }

        // ReSharper disable ClassNeverInstantiated.Global
        internal abstract class CountingFailingJob<TJob> : Job<TJob> where TJob : CountingFailingJob<TJob>
        {
            private readonly Counter _counter;

            protected CountingFailingJob(Counter counter)
            {
                _counter = counter;
            }

            public override void Perform()
            {
                Interlocked.Increment(ref _counter.Value);
                throw new InvalidOperationException("fails");
            }
        }

        [JobRetry(3, new[] { 5, 20 })]
        internal class ThreeRetriesJob : CountingFailingJob<ThreeRetriesJob>
        {
            public ThreeRetriesJob(Counter counter) : base(counter)
            {
            }
        }

        [JobRetry(0)]
        internal class NoRetryJob : CountingFailingJob<NoRetryJob>
        {
            public NoRetryJob(Counter counter) : base(counter)
            {
            }
        }

        internal class DefaultRetryJob : CountingFailingJob<DefaultRetryJob>
        {
            public DefaultRetryJob(Counter counter) : base(counter)
            {
            }
        }

        // Plain classes (not derived from Job): the assembly scan doesn't register them.
        [JobRetry(0)]
        internal class PlainNoRetryJob
        {
            private readonly Counter _counter;

            public PlainNoRetryJob(Counter counter)
            {
                _counter = counter;
            }

            public void Perform()
            {
                Interlocked.Increment(ref _counter.Value);
                throw new InvalidOperationException("fails");
            }
        }

        [JobRetry(1, new[] { 30 })]
        internal class BasePlainJob
        {
            public void Perform()
            {
            }
        }

        internal class DerivedPlainJob : BasePlainJob
        {
        }

        [JobRetry(3, new int[0])]
        internal class EmptyDelaysJob
        {
            public void Perform()
            {
            }
        }

        [JobRetry(3, new int[0])]
        internal class PlainEmptyDelaysJob
        {
            private readonly Counter _counter;

            public PlainEmptyDelaysJob(Counter counter)
            {
                _counter = counter;
            }

            public void Perform()
            {
                Interlocked.Increment(ref _counter.Value);
                throw new InvalidOperationException("fails");
            }
        }

        [JobRetry(-1)]
        internal class NegativeRetriesJob
        {
            public void Perform()
            {
            }
        }

        [JobRetry(2, new[] { 10, -5 })]
        internal class NegativeDelayJob
        {
            public void Perform()
            {
            }
        }
        // ReSharper restore ClassNeverInstantiated.Global
    }
}
