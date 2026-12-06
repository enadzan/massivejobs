using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Threading;
using System.Threading.Tasks;

using MassiveJobs.Core.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    [TestClass]
    public class InMemoryPublisherTest
    {
        private readonly IServiceProviderFactory<IServiceCollection> _serviceProviderFactory = new DefaultServiceProviderFactory();

        private readonly MassiveJobsOptions _options = new MassiveJobsOptions
        {
            ImmediateWorkersCount = 2,
            // TestPublishParallel publishes 100,000 jobs faster than two workers holding 200 each can take them
            MaxQueueLength = QueueLength.NoLimit
        };

        private InMemoryMessages _messages;
        private Counter _counter;
        private FakeTimeProvider _time;

        [TestInitialize]
        public void TestInit()
        {
            _counter = new Counter();
            LongRunningJobAsync.Started = 0;
            _time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
            _messages = new InMemoryMessages(_time);

            var serviceCollection = new ServiceCollection();

            serviceCollection.AddSingleton(_counter);
            serviceCollection.AddSingleton<TimeProvider>(_time);
            serviceCollection.AddLogging();

            serviceCollection.AddMassiveJobs(o => o.CopyFrom(_options))
                .WithJobsFromAssembly(typeof(InMemoryPublisherTest).Assembly)
                .UseInMemoryBroker(_messages);
                
            StartJobs(_serviceProviderFactory.CreateServiceProvider(serviceCollection));
        }

        [TestCleanup]
        public void TestCleanup()
        {
            MassiveJobsMediator.Deinitialize();
            _messages.Dispose();
        }

        private int DelayedCount()
        {
            var count = 0;
            for (var i = 0; i < _options.ImmediateWorkersCount; i++)
            {
                count += _messages.GetDelayedCount(string.Format(_options.ImmediateQueueNameTemplate, i));
            }

            return count;
        }

        private void CancelWorkers()
        {
            // Without waiting for running jobs (a graceful stop would wait on the fake clock).
            MassiveJobsMediator.DefaultInstance.StopAsync(new CancellationToken(canceled: true)).GetAwaiter().GetResult();
        }

        [TestMethod]
        public void TestPublishInc()
        {
            MockJobInc.Publish(true);

            WaitFor(() => _counter.Value == 1, 2000);

            Assert.AreEqual(1, _counter.Value);
        }

        [TestMethod]
        public void TestPublishWithDelay()
        {
            MockJobInc.Publish(true, TimeSpan.FromSeconds(2));
            MockJobInc.Publish(true, TimeSpan.FromSeconds(2));

            _time.Advance(TimeSpan.FromMilliseconds(1999));
            Assert.AreEqual(2, DelayedCount(), "not delivered before they're due");
            Assert.AreEqual(0, _counter.Value);

            _time.Advance(TimeSpan.FromMilliseconds(1));
            WaitFor(() => _counter.Value == 2, 3000);
            Assert.AreEqual(2, _counter.Value);
        }

        [TestMethod]
        public void TestPublishDec()
        {
            MockJobInc.Publish(false);

            WaitFor(() => _counter.Value == -1, 2000);

            Assert.AreEqual(-1, _counter.Value);
        }

        [TestMethod]
        public void TestFailedJobs()
        {
            MockJobInc.Publish(true);
            MockJobFailed.Publish(true);

            WaitFor(() => _counter.Value == 1 && _messages.GetCount() == 1, 2000);

            Assert.AreEqual(1, _counter.Value);
            Assert.AreEqual(1, _messages.GetCount());
        }

        [TestMethod]
        public void TestFailedAsyncJobs()
        {
            MockJobInc.Publish(true);
            MockAsyncJobFailed.Publish();

            WaitFor(() => _counter.Value == 1 && _messages.GetCount() == 1, 2000);

            Assert.AreEqual(1, _counter.Value);
            Assert.AreEqual(1, _messages.GetCount());
        }

        [TestMethod]
        public void TestCanceledAsyncJobs()
        {
            MockJobInc.Publish(true);
            MockAsyncJobCanceled.Publish();

            WaitFor(() => _counter.Value == 1 && _messages.GetCount() == 1, 2000);

            Assert.AreEqual(1, _counter.Value);
            Assert.AreEqual(1,  _messages.GetCount());
        }

        [TestMethod]
        public void TestPublishParallel()
        {
            Parallel.For(0, 100000, _ => MockJob.Publish());

            // A deadline for "every job ran", not a throughput limit: on a loaded CI runner (Windows runs the TFMs in
            // parallel) 100,000 jobs took over 10 s. WaitFor returns as soon as they're done.
            WaitFor(() => _counter.Value == 100000, 60000);

            Assert.AreEqual(100000, _counter.Value);
        }

        [TestMethod]
        public void TestPublishInBatch()
        {
            JobBatch.Do(() =>
            {
                for (var i = 0; i < 100000; i++)
                {
                    MockJob.Publish();
                }
            });

            // A deadline for "every job ran", not a throughput limit: on a loaded CI runner (Windows runs the TFMs in
            // parallel) 100,000 jobs took over 10 s. WaitFor returns as soon as they're done.
            WaitFor(() => _counter.Value == 100000, 60000);

            Assert.AreEqual(100000, _counter.Value);
        }

        [TestMethod]
        public void TestPublishWithTimeoutDefault()
        {
            LongRunningJobAsync.Publish(6000);
            WaitFor(() => LongRunningJobAsync.Started == 1, 2000);

            // The default timeout (5 s) cancels the job's token; the job stops and is retried later.
            _time.Advance(TimeSpan.FromSeconds(5));
            WaitFor(() => DelayedCount() == 1 && _messages.GetCount() == 1, 2000);

            Assert.AreEqual(0, _counter.Value);
            Assert.AreEqual(1, DelayedCount(), "the retry waits");
            Assert.AreEqual(1, _messages.GetCount());
        }

        [TestMethod]
        public void TestPublishWithTimeoutCustom()
        {
            LongRunningJobAsync.Publish(2000, 1000);
            WaitFor(() => LongRunningJobAsync.Started == 1, 2000);

            // The fake clock cancels the token inside Advance.
            _time.Advance(TimeSpan.FromMilliseconds(999));
            Assert.IsFalse(LongRunningJobAsync.Token.IsCancellationRequested, "not timed out yet");

            _time.Advance(TimeSpan.FromMilliseconds(1));
            Assert.IsTrue(LongRunningJobAsync.Token.IsCancellationRequested, "timed out after 1000 ms");
            WaitFor(() => DelayedCount() == 1 && _messages.GetCount() == 1, 2000);

            Assert.AreEqual(0, _counter.Value);
            Assert.AreEqual(1, DelayedCount(), "the retry waits");
            Assert.AreEqual(1, _messages.GetCount());
        }
        
        [TestMethod]
        public void TestPublishWithCancelledJobs()
        {
            LongRunningJobAsync.Publish(2000);
            WaitFor(() => LongRunningJobAsync.Started == 1, 2000);

            CancelWorkers();

            Assert.IsTrue(LongRunningJobAsync.Token.IsCancellationRequested);
            Assert.AreEqual(0, _counter.Value);
            Assert.AreEqual(1, _messages.GetCount(), "redelivered");
            Assert.AreEqual(0, DelayedCount(), "not a failure: no retry");
        }

        [TestMethod]
        public void TestLongRunningImmediateJob()
        {
            // This tests routing only: stop the workers so the job stays in its queue to be counted.
            CancelWorkers();

            MockJobInc.Publish(true, 10_000);

            var totalLongRunning = 0;
            for (var i = 0; i < _options.LongRunningWorkersCount; i++)
            {
                totalLongRunning +=
                    _messages.GetCount(string.Format(_options.LongRunningQueueNameTemplate, i));
            }

            Assert.AreEqual(1, totalLongRunning);
        }

        // ReSharper disable ClassNeverInstantiated.Local
        internal class MockJob: Job<MockJob>
        {
            private readonly Counter _counter;

            public MockJob(Counter counter)
            {
                _counter = counter;
            }

            public override void Perform()
            {
                //Console.WriteLine(DateTime.UtcNow);
                Interlocked.Increment(ref _counter.Value);
            }
        }

        internal class MockJobInc: Job<MockJobInc, bool>
        {
            private readonly Counter _counter;

            public MockJobInc(Counter counter)
            {
                _counter = counter;
            }

            public override void Perform(bool increment)
            {
                if (increment) Interlocked.Increment(ref _counter.Value);
                else Interlocked.Decrement(ref _counter.Value);
            }
        }

        internal class MockJobFailed: Job<MockJobFailed, bool>
        {
            public static bool ShouldFail { get; set; } = true;

            public override void Perform(bool _)
            {
                if (!ShouldFail) return;

                ShouldFail = false;
                throw new Exception("Testing error in async job");
            }
        }

        internal class MockAsyncJobFailed: JobAsync<MockAsyncJobFailed>
        {
            public override async Task PerformAsync(CancellationToken cancellationToken)
            {
                await Task.Delay(10, cancellationToken);

                throw new Exception("Testing error in async job");
            }
        }

        internal class MockAsyncJobCanceled: JobAsync<MockAsyncJobCanceled>
        {
            public override async Task PerformAsync(CancellationToken cancellationToken)
            {
                await Task.Delay(100, cancellationToken);
                throw new OperationCanceledException();
            }
        }

        internal class LongRunningJobAsync: JobAsync<LongRunningJobAsync, int>
        {
            public static int Started;
            public static CancellationToken Token;

            private readonly Counter _counter;
            private readonly TimeProvider _time;

            public LongRunningJobAsync(Counter counter, TimeProvider time)
            {
                _counter = counter;
                _time = time;
            }

            public override async Task PerformAsync(int delayMs, CancellationToken cancellationToken)
            {
                Token = cancellationToken;
                Interlocked.Increment(ref Started);
                await _time.DelayAsync(TimeSpan.FromMilliseconds(delayMs), cancellationToken);
                Interlocked.Increment(ref _counter.Value);
            }
        }
        // ReSharper restore ClassNeverInstantiated.Local
    }
}
