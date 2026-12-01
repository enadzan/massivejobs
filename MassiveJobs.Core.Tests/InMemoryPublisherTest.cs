using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using MassiveJobs.Core.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core.Tests
{
    [TestClass]
    public class InMemoryPublisherTest
    {
        private readonly IServiceProviderFactory<IServiceCollection> _serviceProviderFactory = new DefaultServiceProviderFactory();

        private readonly MassiveJobsSettings _settings = new MassiveJobsSettings
        {
            ImmediateWorkersCount = 2,
            ScheduledWorkersCount = 2,
            PeriodicWorkersCount = 2
        };

        private InMemoryMessages _messages;
        private Counter _counter;

        [TestInitialize]
        public void TestInit()
        {
            _counter = new Counter();
            _messages = new InMemoryMessages();

            var serviceCollection = new ServiceCollection();

            serviceCollection.AddSingleton(_counter);
            serviceCollection.AddLogging();

            JobsBuilder.Configure(serviceCollection)
                .WithDefaultImplementations(_settings)
                .WithInMemoryBroker(_messages)
                .Build(_serviceProviderFactory.CreateServiceProvider(serviceCollection));
        }

        [TestCleanup]
        public void TestCleanup()
        {
            JobsBuilder.DisposeJobs();
            _messages.Dispose();
        }

        private void CancelWorkers()
        {
            MassiveJobsMediator.DefaultInstance.StopJobWorkers();
        }

        /// <summary>
        /// Polls until the condition holds or the timeout elapses. Use for "eventually" assertions:
        /// worst-case pipeline latency (250 ms scheduler check + 100 ms receiver poll + thread wake-ups)
        /// is larger than the fixed sleeps these tests used to rely on.
        /// </summary>
        private static void WaitFor(Func<bool> condition, int timeoutMs)
        {
            var stopwatch = Stopwatch.StartNew();
            while (!condition() && stopwatch.ElapsedMilliseconds < timeoutMs)
            {
                Thread.Sleep(20);
            }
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

            Thread.Sleep(1000);
            Assert.AreEqual(0, _counter.Value);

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

            WaitFor(() => _counter.Value == 100000, 10000);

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

            WaitFor(() => _counter.Value == 100000, 10000);

            Assert.AreEqual(100000, _counter.Value);
        }

        [TestMethod]
        public void TestPublishWithTimeoutDefault()
        {
            LongRunningJobAsync.Publish(6000);

            Thread.Sleep(7000);

            Assert.AreEqual(0, _counter.Value);
            Assert.AreEqual(1, _messages.GetCount());
        }

        [TestMethod]
        public void TestPublishWithTimeoutCustom()
        {
            LongRunningJobAsync.Publish(2000, 1000);

            Thread.Sleep(3000);

            Assert.AreEqual(0, _counter.Value);
            Assert.AreEqual(1, _messages.GetCount());
        }
        
        [TestMethod]
        public void TestPublishWithCancelledJobs()
        {
            LongRunningJobAsync.Publish(2000);

            CancelWorkers();

            Assert.AreEqual(0, _counter.Value);
            Assert.AreEqual(1, _messages.GetCount());
        }

        [TestMethod]
        public void TestPeriodicJob()
        {
            var stopwatch = Stopwatch.StartNew();
            MockJob.PublishPeriodic("test_job", 1);

            Thread.Sleep(250);
            Assert.AreEqual(0, _counter.Value);

            WaitFor(() => _counter.Value == 1, 2000);
            Assert.AreEqual(1, _counter.Value);

            WaitFor(() => _counter.Value == 2, 2000);
            Assert.AreEqual(2, _counter.Value);

            WaitFor(() => _counter.Value == 3, 2000);
            Assert.AreEqual(3, _counter.Value);

            // runs are due at 1 s, 2 s and 3 s: three runs must not come faster than that
            Assert.IsTrue(stopwatch.ElapsedMilliseconds >= 2900, $"Ran too fast: {stopwatch.ElapsedMilliseconds} ms");
        }

        [TestMethod]
        public void TestPeriodicJobWithEndTime()
        {
            MockJob.PublishPeriodic("test_job", 1, null, DateTime.UtcNow.AddMilliseconds(4250));

            Thread.Sleep(250);
            Assert.AreEqual(0, _counter.Value);

            // runs due at 1, 2, 3 and 4 s; the end time (4.25 s) stops a fifth run
            WaitFor(() => _counter.Value == 4, 6000);
            Assert.AreEqual(4, _counter.Value);

            Thread.Sleep(1500);
            Assert.AreEqual(4, _counter.Value);
        }

        [TestMethod]
        public void TestCronJobWithEndTime()
        {
            // round to seconds
            var startTime = new DateTime(DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond / 1000 * 1000 * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

            startTime = startTime.AddSeconds(startTime.Second % 2 == 1 ? 1 : 2);
            var endTime = startTime.AddMilliseconds(4250);

            MockJob.PublishPeriodic("test_job", "0/2 * * ? * *", null, startTime, endTime);

            // runs due at start, start + 2 s and start + 4 s; the end time (start + 4.25 s) stops a fourth run
            WaitFor(() => _counter.Value == 3, 9000);
            Assert.AreEqual(3, _counter.Value);

            Thread.Sleep(2500);
            Assert.AreEqual(3, _counter.Value);
        }

        [TestMethod]
        public void TestPeriodicJobCancelling()
        {
            MockJob.PublishPeriodic("test_job", 1);

            Thread.Sleep(250);
            Assert.AreEqual(0, _counter.Value);

            WaitFor(() => _counter.Value == 1, 2000);
            Assert.AreEqual(1, _counter.Value);

            MockJobInc.CancelPeriodic("test_job");

            Thread.Sleep(1500);
            Assert.AreEqual(1, _counter.Value);
        }

        [TestMethod]
        public void TestLongRunningImmediateJob()
        {
            // This tests routing only: stop the workers so the job stays in its queue to be counted.
            CancelWorkers();

            MockJobInc.Publish(true, 10_000);

            var totalLongRunning = 0;
            for (var i = 0; i < _settings.LongRunningWorkersCount; i++)
            {
                totalLongRunning +=
                    _messages.GetCount(string.Format(_settings.LongRunningQueueNameTemplate, i));
            }

            Assert.AreEqual(1, totalLongRunning);
        }

        private class Counter
        {
            public int Value;
        }

        // ReSharper disable ClassNeverInstantiated.Local
        private class MockJob: Job<MockJob>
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

        private class MockJobInc: Job<MockJobInc, bool>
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

        private class MockJobFailed: Job<MockJobFailed, bool>
        {
            public static bool ShouldFail { get; set; } = true;

            public override void Perform(bool _)
            {
                if (!ShouldFail) return;

                ShouldFail = false;
                throw new Exception("Testing error in async job");
            }
        }

        private class MockAsyncJobFailed: JobAsync<MockAsyncJobFailed>
        {
            public override async Task Perform(CancellationToken cancellationToken)
            {
                await Task.Delay(10, cancellationToken);

                throw new Exception("Testing error in async job");
            }
        }

        private class MockAsyncJobCanceled: JobAsync<MockAsyncJobCanceled>
        {
            public override async Task Perform(CancellationToken cancellationToken)
            {
                await Task.Delay(100, cancellationToken);
                throw new OperationCanceledException();
            }
        }

        private class LongRunningJobAsync: JobAsync<LongRunningJobAsync, int>
        {
            private readonly Counter _counter;

            public LongRunningJobAsync(Counter counter)
            {
                _counter = counter;
            }

            public override async Task Perform(int delayMs, CancellationToken cancellationToken)
            {
                await Task.Delay(delayMs, cancellationToken);
                Interlocked.Increment(ref _counter.Value);
            }
        }
        // ReSharper restore ClassNeverInstantiated.Local
    }
}
