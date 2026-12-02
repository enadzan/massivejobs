using System;
using System.Text;
using System.Threading;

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
                ScheduledWorkersCount = 1,
                PeriodicWorkersCount = 1,
                LongRunningWorkersCount = 1
            };
        }

        [TestCleanup]
        public void TestCleanup()
        {
            JobsBuilder.DisposeJobs();
            _messages.Dispose();
        }

        private void Build(bool batchAck = false, string failingRoutingKey = null, bool startWorkers = true)
        {
            var services = new ServiceCollection();
            services.AddSingleton(_counter);
            services.AddLogging();

            var builder = JobsBuilder.Configure(services)
                .WithDefaultImplementations(_settings)
                .WithInMemoryBroker(_messages);

            if (batchAck)
            {
                services.AddSingleton<InMemoryMessageConsumer>();
                services.AddSingleton<IMessageConsumer>(sp => new BatchAckInMemoryConsumer(sp.GetRequiredService<InMemoryMessageConsumer>()));
            }

            if (failingRoutingKey != null)
            {
                services.AddSingleton<InMemoryMessagePublisher>();
                services.AddSingleton<IMessagePublisher>(sp =>
                    new FailingRoutePublisher(sp.GetRequiredService<InMemoryMessagePublisher>(), failingRoutingKey));
            }

            builder.Build(services.BuildServiceProvider(), startWorkers);
        }

        private string ImmediateQueue => string.Format(_settings.ImmediateQueueNameTemplate, 0);
        private string ScheduledQueue => string.Format(_settings.ScheduledQueueNameTemplate, 0);

        private void PublishRaw(string routingKey, string typeTag, string body)
        {
            var publisher = new InMemoryMessagePublisher(_settings, _messages);
            publisher.Publish(routingKey, new[]
            {
                new RawMessage { TypeTag = typeTag, Body = Encoding.UTF8.GetBytes(body), IsPersistent = true }
            }, TimeSpan.FromSeconds(1));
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
        public void UnknownTypeTagInScheduledQueue_MovesToFailedQueue_AndScheduledJobsRun()
        {
            Build();

            PublishRaw(ScheduledQueue, "No.Such.Args, No.Such.Assembly", "{}");
            IncrementJob.Publish(true, TimeSpan.FromMilliseconds(500));

            WaitFor(() => _messages.GetCount(_settings.FailedQueueName) == 1 && _counter.Value == 1, 5000);

            Assert.AreEqual(1, _messages.GetCount(_settings.FailedQueueName));
            Assert.AreEqual(0, _messages.GetCount(ScheduledQueue));
            Assert.AreEqual(1, _counter.Value);
        }

        [TestMethod]
        public void RescheduleFailure_DoesNotReplaySuccessfulJobsInTheSameBatch()
        {
            // Batch-level acks (RabbitMQ semantics) and an error queue that can't be published to,
            // so rescheduling the failing job throws.
            Build(batchAck: true, failingRoutingKey: _settings.ErrorQueueName, startWorkers: false);

            const int successfulJobs = 20;

            JobBatch.Do(() =>
            {
                for (var i = 0; i < successfulJobs / 2; i++) IncrementJob.Publish(true);
                AlwaysFailingJob.Publish(true);
                for (var i = 0; i < successfulJobs / 2; i++) IncrementJob.Publish(true);
            });

            MassiveJobsMediator.DefaultInstance.StartJobWorkers();

            WaitFor(() => _counter.Value >= successfulJobs, 5000);

            // Give the worker time to fail, restart (1-2 s backoff) and see the redelivered batch.
            Thread.Sleep(3500);

            Assert.AreEqual(successfulJobs, _counter.Value, "successful jobs must run exactly once");
            Assert.AreEqual(1, _messages.GetCount(ImmediateQueue), "only the failing job should be left for redelivery");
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
