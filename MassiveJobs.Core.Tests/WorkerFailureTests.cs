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
                .WithJobsFromAssembly(typeof(WorkerFailureTests).Assembly)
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
        public void UnknownTag_IsDelayed_ThenMovedToFailedQueue_AfterTheTimeout()
        {
            _settings.UnknownJobTimeout = TimeSpan.FromSeconds(1);
            Build();

            PublishRaw(ImmediateQueue, "no-such-job", "{}");
            IncrementJob.Publish(true);

            WaitFor(() => _counter.Value == 1, 5000);
            Thread.Sleep(300);
            Assert.AreEqual(0, _messages.GetCount(_settings.FailedQueueName), "not failed at once: it waits for an app that knows the tag");
            Assert.AreEqual(1, _messages.GetCount(ImmediateQueue), "delayed in its queue");

            WaitFor(() => _messages.GetCount(_settings.FailedQueueName) == 1, 5000);
            Assert.AreEqual(1, _messages.GetCount(_settings.FailedQueueName), "in the failed queue after the timeout");
            Assert.AreEqual(0, _messages.GetCount(ImmediateQueue));
        }

        [TestMethod]
        public void UnknownTag_RunsOnceAnAppThatKnowsItGetsIt()
        {
            // A rolling deploy: the old version of the app runs while a message of a job only the new version has arrives.
            Build();
            PublishRaw(ImmediateQueue, "new-version-job", "{\"A\":true}");

            Thread.Sleep(500);
            Assert.AreEqual(0, _counter.Value);
            Assert.AreEqual(0, _messages.GetCount(_settings.FailedQueueName));
            Assert.AreEqual(1, _messages.GetCount(ImmediateQueue), "delayed for an app that knows the job");

            // The old version stops, the new one starts. The message comes back after its delay (5 s) and runs.
            JobsBuilder.DisposeJobs();
            Build(configure: b => b.WithJob<NewVersionJob>("new-version-job"));

            WaitFor(() => _counter.Value == 1, 10000);
            Assert.AreEqual(1, _counter.Value);
            Assert.AreEqual(0, _messages.GetCount(ImmediateQueue));
            Assert.AreEqual(0, _messages.GetCount(_settings.FailedQueueName));
        }

        [TestMethod]
        public void UndeserializableBodyInImmediateQueue_MovesToFailedQueue()
        {
            Build();

            PublishRaw(ImmediateQueue, typeof(IncrementJob).FullName, "this is not json");
            IncrementJob.Publish(true);

            WaitFor(() => _messages.GetCount(_settings.FailedQueueName) == 1 && _counter.Value == 1, 5000);

            Assert.AreEqual(1, _messages.GetCount(_settings.FailedQueueName));
            Assert.AreEqual(0, _messages.GetCount(ImmediateQueue));
            Assert.AreEqual(1, _counter.Value);
        }

        [TestMethod]
        public void MessageWithoutTagInImmediateQueue_MovesToFailedQueue()
        {
            Build();

            PublishRaw(ImmediateQueue, null, "{}");
            IncrementJob.Publish(true);

            WaitFor(() => _messages.GetCount(_settings.FailedQueueName) == 1 && _counter.Value == 1, 5000);

            Assert.AreEqual(1, _messages.GetCount(_settings.FailedQueueName));
            Assert.AreEqual(0, _messages.GetCount(ImmediateQueue));
        }

        [TestMethod]
        public void UnknownTagInPeriodicQueue_IsDropped_AndScheduledJobsRun()
        {
            // The periodic queue is consumed only by apps that define periodic jobs. This one runs next new year.
            // A run with an unknown tag is a run of a periodic job this app doesn't define: dropped, not failed.
            Build(configure: b => b.WithPeriodicJob(PeriodicJobDefinition.For<IncrementJob, bool>("defined", PeriodicSchedule.Cron("0 0 0 1 1 ?"), false)));

            PublishRaw(PeriodicQueue, "no-such-job", "{}");
            IncrementJob.Publish(true, TimeSpan.FromMilliseconds(500));

            WaitFor(() => _messages.GetCount(PeriodicQueue) == 1 && _counter.Value == 1, 5000);

            Assert.AreEqual(0, _messages.GetCount(_settings.FailedQueueName));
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

        // Not derived from Job, so the assembly scan doesn't register it: it stands for a job of a newer version.
        private class NewVersionJob
        {
            private readonly Counter _counter;

            public NewVersionJob(Counter counter)
            {
                _counter = counter;
            }

            public void Perform(bool increment)
            {
                if (increment) Interlocked.Increment(ref _counter.Value);
            }
        }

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
