using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Memory;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// Regression tests for per-message failure isolation in workers (plan defects C3 and H1).
    /// </summary>
    [TestClass]
    public class WorkerFailureTests
    {
        private MassiveJobsSettings _settings;
        private InMemoryMessages _messages;
        private Counter _counter;

        [TestInitialize]
        public void TestInit()
        {
            _counter = new Counter();
            _messages = new InMemoryMessages();
            _settings = new MassiveJobsSettings
            {
                ImmediateWorkersCount = 1,
                LongRunningWorkersCount = 1
            };
        }

        [TestCleanup]
        public void TestCleanup()
        {
            JobsBuilder.DisposeJobs();
            _messages.Dispose();
        }

        private FailingRoutePublisher _failingPublisher;
        private IServiceProvider _services;

        private void Build(string failingRoutingKey = null, bool failDelayedOnly = false, bool startWorkers = true,
            Action<JobsBuilder> configure = null)
        {
            var services = new ServiceCollection();
            services.AddSingleton(_counter);
            services.AddLogging();

            var builder = JobsBuilder.Configure(services)
                .WithDefaultImplementations(_settings)
                .WithInMemoryBroker(_messages);

            configure?.Invoke(builder);

            if (failingRoutingKey != null)
            {
                services.AddSingleton<InMemoryMessagePublisher>();
                services.AddSingleton<IMessagePublisher>(sp => _failingPublisher =
                    new FailingRoutePublisher(sp.GetRequiredService<InMemoryMessagePublisher>(), failingRoutingKey, failDelayedOnly));
            }

            _services = services.BuildServiceProvider();
            builder.Build(_services, startWorkers);
        }

        private string ImmediateQueue => string.Format(_settings.ImmediateQueueNameTemplate, 0);
        private string PeriodicQueue => _settings.PeriodicQueueName;

        private void PublishRaw(string routingKey, string typeTag, string body)
        {
            var publisher = new InMemoryMessagePublisher(_settings, _messages);
            publisher.PublishAsync(routingKey, new[]
            {
                new RawMessage { TypeTag = typeTag, Body = Encoding.UTF8.GetBytes(body), IsPersistent = true }
            }).GetAwaiter().GetResult();
        }

        [TestMethod]
        public void UnknownTypeTagInImmediateQueue_MovesToFailedQueue_AndOtherJobsRun()
        {
            Build();

            PublishRaw(ImmediateQueue, "No.Such.Args, No.Such.Assembly", "{}");
            IncrementJob.Publish(true);

            WaitFor(() => _messages.GetCount(_settings.FailedQueueName) == 1 && _counter.Value == 1, 5000);

            Assert.AreEqual(1, _messages.GetCount(_settings.FailedQueueName), "poison message should be in the failed queue");
            Assert.AreEqual(0, _messages.GetCount(ImmediateQueue), "poison message should be acknowledged");
            Assert.AreEqual(1, _counter.Value);
        }

        [TestMethod]
        public void UndeserializableBodyInImmediateQueue_MovesToFailedQueue()
        {
            Build();

            var argsTag = typeof(bool).FullName + ", " + typeof(bool).Assembly.GetName().Name;
            PublishRaw(ImmediateQueue, argsTag, "this is not json");
            IncrementJob.Publish(true);

            WaitFor(() => _messages.GetCount(_settings.FailedQueueName) == 1 && _counter.Value == 1, 5000);

            Assert.AreEqual(1, _messages.GetCount(_settings.FailedQueueName));
            Assert.AreEqual(0, _messages.GetCount(ImmediateQueue));
            Assert.AreEqual(1, _counter.Value);
        }

        [TestMethod]
        public void UnknownTypeTagInPeriodicQueue_MovesToFailedQueue_AndScheduledJobsRun()
        {
            // The periodic queue is consumed only by apps that define periodic jobs. This one runs next new year.
            Build(configure: b => b.WithPeriodicJob<IncrementJob, bool>("defined", PeriodicSchedule.Cron("0 0 0 1 1 ?"), false));

            PublishRaw(PeriodicQueue, "No.Such.Args, No.Such.Assembly", "{}");
            IncrementJob.Publish(true, TimeSpan.FromMilliseconds(500));

            WaitFor(() => _messages.GetCount(_settings.FailedQueueName) == 1 && _counter.Value == 1, 5000);

            Assert.AreEqual(1, _messages.GetCount(_settings.FailedQueueName));
            Assert.AreEqual(1, _messages.GetCount(PeriodicQueue), "only the next run of the defined job is left");
            Assert.AreEqual(1, _counter.Value);
        }

        [TestMethod]
        public void RescheduleFailure_DoesNotReplaySuccessfulJobsInTheSameBatch()
        {
            // Retries are delayed publishes to the job's queue: the first one fails, so rescheduling the failing job throws
            // once and the worker restarts. One loop, so no other loop's ack covers the finished jobs by chance.
            _settings.MaxDegreeOfParallelismPerWorker = 1;
            Build(failingRoutingKey: ImmediateQueue, failDelayedOnly: true, startWorkers: false);
            _services.GetRequiredService<IMessagePublisher>();
            _failingPublisher.FailuresLeft = 1;

            // Five before the failing job: about 50 ms of work, under the batcher's 100 ms MaxDelay.
            const int before = 5, after = 15, successfulJobs = before + after;

            // When the failing job fails, the jobs before it have finished and wait for their batched ack, and the jobs
            // after it are still unread. The worker must acknowledge the finished ones before it
            // restarts, or they run again; the unread ones are redelivered and run once.
            JobBatch.Do(() =>
            {
                for (var i = 0; i < before; i++) SlowIncrementJob.Publish(true);
                AlwaysFailingJob.Publish(true);
                for (var i = 0; i < after; i++) SlowIncrementJob.Publish(true);
            });

            MassiveJobsMediator.DefaultInstance.StartJobWorkers();

            WaitFor(() => _counter.Value >= successfulJobs, 10000);
            Thread.Sleep(500);

            Assert.AreEqual(-1, _failingPublisher.FailuresLeft, "the first reschedule must fail and the second succeed");
            Assert.AreEqual(successfulJobs, _counter.Value, "successful jobs must run exactly once");
            Assert.AreEqual(1, _messages.GetCount(ImmediateQueue), "only the failing job's retry (delayed) should be left");
        }

        // ReSharper disable ClassNeverInstantiated.Local
        private class IncrementJob : Job<IncrementJob, bool>
        {
            private readonly Counter _counter;

            public IncrementJob(Counter counter)
            {
                _counter = counter;
            }

            public override void Perform(bool increment)
            {
                if (increment) Interlocked.Increment(ref _counter.Value);
            }
        }

        private class SlowIncrementJob : JobAsync<SlowIncrementJob, bool>
        {
            private readonly Counter _counter;

            public SlowIncrementJob(Counter counter)
            {
                _counter = counter;
            }

            public override async Task Perform(bool increment, CancellationToken cancellationToken)
            {
                await Task.Delay(10, CancellationToken.None);
                if (increment) Interlocked.Increment(ref _counter.Value);
            }
        }

        private class AlwaysFailingJob : Job<AlwaysFailingJob, bool>
        {
            public override void Perform(bool _)
            {
                throw new InvalidOperationException("Always fails");
            }
        }
        // ReSharper restore ClassNeverInstantiated.Local
    }
}
