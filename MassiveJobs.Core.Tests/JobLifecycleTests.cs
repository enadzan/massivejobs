using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Memory;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// Regression tests for the Phase 3 rewrite: enforced timeouts (H2), JobBatch (H3), the static mediator (H4),
    /// job creation and disposal (M1/M2), and per-worker recovery from a lost receiver (C1).
    /// </summary>
    [TestClass]
    public class JobLifecycleTests : InMemoryTestBase
    {
        [TestMethod]
        public void Job_ignoring_its_explicit_timeout_is_abandoned_and_retried()
        {
            UseFakeTime();
            Build();

            StubbornJob.Started = 0;
            StubbornJob.Release = new TaskCompletionSource<bool>();
            try
            {
                StubbornJob.Publish(500);
                WaitFor(() => StubbornJob.Started == 1, 2000);

                // Timeout 500 ms + 1 s grace. Without enforcement the job would block its slot until it's released.
                Time.Advance(TimeSpan.FromMilliseconds(1499));
                Assert.AreEqual(0, Messages.GetDelayedCount(ImmediateQueue), "not abandoned within the grace period");

                // The retry waits (delayed) in the job's queue, and the abandoned attempt is acknowledged.
                Time.Advance(TimeSpan.FromMilliseconds(1));
                WaitFor(() => Messages.GetDelayedCount(ImmediateQueue) == 1 && Messages.GetCount(ImmediateQueue) == 1, 2000);

                Assert.AreEqual(1, Messages.GetDelayedCount(ImmediateQueue), "the abandoned job should be scheduled for a retry");
                Assert.AreEqual(1, Messages.GetCount(ImmediateQueue), "the abandoned attempt is acknowledged");
            }
            finally
            {
                StubbornJob.Release.TrySetResult(true);
            }
        }

        [TestMethod]
        public void The_grace_period_of_an_explicit_timeout_starts_with_the_job()
        {
            UseFakeTime();
            Build();

            // The job moves the clock as it starts, before its first await: as if time passed between the job's start
            // and the runner's next step (a test advancing the clock, a busy machine). The grace period must still end
            // 1.5 s after the start, not 1.5 s after that step.
            ClockMovingJob.Time = Time;
            ClockMovingJob.Started = 0;
            ClockMovingJob.Release = new TaskCompletionSource<bool>();
            try
            {
                ClockMovingJob.Publish(500);
                WaitFor(() => ClockMovingJob.Started == 1, 2000);

                Time.Advance(TimeSpan.FromMilliseconds(1));
                WaitFor(() => Messages.GetDelayedCount(ImmediateQueue) == 1, 2000);

                Assert.AreEqual(1, Messages.GetDelayedCount(ImmediateQueue), "abandoned at timeout + grace, counted from the start");
            }
            finally
            {
                ClockMovingJob.Release.TrySetResult(true);
            }
        }

        [TestMethod]
        public void Disposable_job_is_disposed_after_it_runs()
        {
            Build();

            DisposableJob.Publish();

            WaitFor(() => Counter.Value == 2, 3000);

            Assert.AreEqual(2, Counter.Value, "ran (+1) and was disposed (+1)");
        }

        [TestMethod]
        public void Job_gets_constructor_dependencies_and_a_scoped_publisher()
        {
            Build();

            DependentJob.Publish();

            WaitFor(() => Counter.Value == 1, 3000);

            Assert.AreEqual(1, Counter.Value);
        }

        [TestMethod]
        public void Sync_job_ignoring_its_explicit_timeout_is_abandoned_and_retried()
        {
            UseFakeTime();
            Build();

            StubbornSyncJob.Started = 0;
            StubbornSyncJob.Release = new ManualResetEventSlim();
            try
            {
                StubbornSyncJob.Publish(500);
                WaitFor(() => StubbornSyncJob.Started == 1, 2000);

                Time.Advance(TimeSpan.FromMilliseconds(1499));
                Assert.AreEqual(0, Messages.GetDelayedCount(ImmediateQueue), "not abandoned within the grace period");

                Time.Advance(TimeSpan.FromMilliseconds(1));
                WaitFor(() => Messages.GetDelayedCount(ImmediateQueue) == 1 && Messages.GetCount(ImmediateQueue) == 1, 2000);

                Assert.AreEqual(1, Messages.GetDelayedCount(ImmediateQueue), "the abandoned job should be scheduled for a retry");
                Assert.AreEqual(1, Messages.GetCount(ImmediateQueue), "the abandoned attempt is acknowledged");
            }
            finally
            {
                StubbornSyncJob.Release.Set();
            }
        }

        [TestMethod]
        public void An_abandoned_job_keeps_its_scope_until_it_ends()
        {
            UseFakeTime();
            Build(services => services.AddScoped<TrackedService>());

            ScopedStubbornJob.Started = 0;
            ScopedStubbornJob.Release = new TaskCompletionSource<bool>();
            try
            {
                ScopedStubbornJob.Publish(500);
                WaitFor(() => ScopedStubbornJob.Started == 1, 2000);

                Time.Advance(TimeSpan.FromMilliseconds(1500));
                WaitFor(() => Messages.GetDelayedCount(ImmediateQueue) == 1, 2000);
                Assert.AreEqual(1, Messages.GetDelayedCount(ImmediateQueue), "abandoned and rescheduled");

                Assert.IsFalse(ScopedStubbornJob.Service.Disposed, "the abandoned job's services stay usable while it runs");
            }
            finally
            {
                ScopedStubbornJob.Release.TrySetResult(true);
            }

            WaitFor(() => ScopedStubbornJob.Service.Disposed, 2000);
            Assert.IsTrue(ScopedStubbornJob.Service.Disposed, "the scope is disposed once the abandoned job ends");
        }

        [TestMethod]
        public async Task A_timeout_that_is_not_positive_is_refused()
        {
            Build(startWorkers: false);

            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => IncrementJob.Publish(true, Timeout.Infinite));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => IncrementJob.Publish(true, 0));
            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => IncrementJob.PublishAsync(true, -5));

            Assert.AreEqual(0, Messages.GetCount(), "nothing published");
        }

        [TestMethod]
        public void A_very_long_explicit_timeout_runs_the_job()
        {
            Build();

            // timeout + grace used to overflow an int
            IncrementJob.Publish(true, int.MaxValue);

            WaitFor(() => Counter.Value == 1, 3000);
            Assert.AreEqual(1, Counter.Value);
        }

        [TestMethod]
        public async Task A_local_run_time_is_converted_to_utc()
        {
            UseFakeTime();
            Build();

            var due = FakeStart.UtcDateTime.AddMinutes(10);
            var job = JobInfo.For<IncrementJob, bool>(true, due.ToLocalTime());

            await MassiveJobsMediator.DefaultInstance.PublishAsync(new[] { job });

            // Read as UTC without converting, a local time ran hours early or late (on a server not on UTC).
            Assert.AreEqual(DateTimeKind.Utc, job.RunAtUtc.Value.Kind);
            Assert.AreEqual(due, job.RunAtUtc.Value);

            WaitFor(() => Messages.GetDelayedCount(ImmediateQueue) == 1, 2000);
            Time.Advance(TimeSpan.FromMinutes(10));
            WaitFor(() => Counter.Value == 1, 3000);
            Assert.AreEqual(1, Counter.Value);
        }

        [TestMethod]
        public async Task A_job_published_after_its_batch_ended_is_published_directly()
        {
            Build(startWorkers: false);

            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task late = null;

            await JobBatch.DoAsync(() =>
            {
                // Inherits the batch through its execution context, and publishes after the batch has ended.
                late = Task.Run(async () =>
                {
                    await gate.Task;
                    IncrementJob.Publish(true);
                });
                return Task.CompletedTask;
            });

            gate.SetResult(true);
            await late;

            Assert.AreEqual(1, Messages.GetCount(), "published directly, not into the finished batch");
        }

        [TestMethod]
        public void Nested_batches_join_the_outer_batch()
        {
            Build();

            JobBatch.Do(() =>
            {
                IncrementJob.Publish(true);
                JobBatch.Do(() => IncrementJob.Publish(true));
                IncrementJob.Publish(true);
            });

            WaitFor(() => Counter.Value == 3, 3000);

            Assert.AreEqual(3, Counter.Value);
        }

        [TestMethod]
        public async Task Batch_flows_across_await()
        {
            Build(startWorkers: false);

            await JobBatch.DoAsync(async () =>
            {
                IncrementJob.Publish(true);
                await Task.Yield();
                await Task.Delay(10);
                IncrementJob.Publish(true);

                // Nothing is published until the batch completes.
                Assert.AreEqual(0, Messages.GetCount());
            });

            Assert.AreEqual(2, Messages.GetCount());
        }

        [TestMethod]
        public void Initialize_replaces_the_previous_instance()
        {
            Build(startWorkers: false);
            var first = MassiveJobsMediator.DefaultInstance;

            var second = MassiveJobsMediator.Initialize(Services);

            Assert.AreNotSame(first, second);
            Assert.AreSame(second, MassiveJobsMediator.DefaultInstance);

            // Deinitializing an instance that is no longer current leaves the current one alone.
            MassiveJobsMediator.Deinitialize(first);
            Assert.AreSame(second, MassiveJobsMediator.DefaultInstance);
        }

        [TestMethod]
        public void Worker_recreates_a_lost_receiver_and_keeps_processing()
        {
            LosingConsumer consumer = null;
            Build(services =>
            {
                services.AddSingleton<InMemoryMessageConsumer>();
                services.AddSingleton<IMessageConsumer>(sp => consumer = new LosingConsumer(sp.GetRequiredService<InMemoryMessageConsumer>(), ImmediateQueue));
            });

            IncrementJob.Publish(true);
            WaitFor(() => Counter.Value == 1, 3000);
            Assert.AreEqual(1, Counter.Value);

            consumer.LoseReceiver();

            IncrementJob.Publish(true);

            // Restart backoff starts at 1 s.
            WaitFor(() => Counter.Value == 2, 5000);

            Assert.AreEqual(2, Counter.Value);
            Assert.IsTrue(consumer.ReceiversCreated >= 2, "the worker should have created a new receiver");
        }

        // ReSharper disable ClassNeverInstantiated.Local
        internal class IncrementJob : Job<IncrementJob, bool>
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

        internal class StubbornJob : JobAsync<StubbornJob>
        {
            public static int Started;
            public static TaskCompletionSource<bool> Release = new TaskCompletionSource<bool>();

            public override async Task PerformAsync(CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Started);

                // Ignores the token on purpose.
                await Release.Task;
            }
        }

        internal class ClockMovingJob : JobAsync<ClockMovingJob>
        {
            public static FakeTimeProvider Time;
            public static int Started;
            public static TaskCompletionSource<bool> Release = new TaskCompletionSource<bool>();

            public override async Task PerformAsync(CancellationToken cancellationToken)
            {
                // Runs inside the runner's call to Perform, before the job's first await.
                Time?.Advance(TimeSpan.FromMilliseconds(1499));
                Interlocked.Increment(ref Started);

                // Ignores the token on purpose.
                await Release.Task;
            }
        }

        internal class StubbornSyncJob : Job<StubbornSyncJob>
        {
            public static int Started;
            public static ManualResetEventSlim Release = new ManualResetEventSlim();

            public override void Perform()
            {
                Interlocked.Increment(ref Started);

                // Blocks its thread, and has no token to observe.
                Release.Wait();
            }
        }

        internal class TrackedService : IDisposable
        {
            public volatile bool Disposed;

            public void Dispose() => Disposed = true;
        }

        internal class ScopedStubbornJob : JobAsync<ScopedStubbornJob>
        {
            public static int Started;
            public static TaskCompletionSource<bool> Release = new TaskCompletionSource<bool>();
            public static TrackedService Service;

            public ScopedStubbornJob(TrackedService service)
            {
                Service = service;
            }

            public override async Task PerformAsync(CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Started);

                // Ignores the token on purpose.
                await Release.Task;
            }
        }

        internal class DisposableJob : Job<DisposableJob>, IDisposable
        {
            private readonly Counter _counter;

            public DisposableJob(Counter counter)
            {
                _counter = counter;
            }

            public override void Perform()
            {
                Interlocked.Increment(ref _counter.Value);
            }

            public void Dispose()
            {
                Interlocked.Increment(ref _counter.Value);
            }
        }

        internal class DependentJob : Job<DependentJob>
        {
            private readonly Counter _counter;
            private readonly IJobPublisher _publisher;

            public DependentJob(IJobPublisher publisher, Counter counter)
            {
                _publisher = publisher;
                _counter = counter;
            }

            public override void Perform()
            {
                if (_publisher != null) Interlocked.Increment(ref _counter.Value);
            }
        }
        // ReSharper restore ClassNeverInstantiated.Local

        /// <summary>
        /// A consumer whose receivers for one queue can be made to fail, like a closed broker channel.
        /// </summary>
        internal class LosingConsumer : IMessageConsumer
        {
            private readonly IMessageConsumer _inner;
            private readonly string _queueName;
            private LosableReceiver _current;

            public int ReceiversCreated;

            public LosingConsumer(IMessageConsumer inner, string queueName)
            {
                _inner = inner;
                _queueName = queueName;
            }

            public void LoseReceiver() => _current?.Lose();

            public Task ConnectAsync(CancellationToken cancellationToken = default) => _inner.ConnectAsync(cancellationToken);

            public async Task<IMessageReceiver> CreateReceiverAsync(string queueName, ReceiverOptions options, CancellationToken cancellationToken = default)
            {
                var receiver = await _inner.CreateReceiverAsync(queueName, options, cancellationToken);
                if (queueName != _queueName) return receiver;

                Interlocked.Increment(ref ReceiversCreated);
                return _current = new LosableReceiver(receiver);
            }

            public void Dispose() => _inner.Dispose();
        }

        internal class LosableReceiver : IMessageReceiver
        {
            private readonly IMessageReceiver _inner;
            private readonly Channel<RawMessage> _messages = Channel.CreateUnbounded<RawMessage>();
            private readonly Task _forwarder;

            public LosableReceiver(IMessageReceiver inner)
            {
                _inner = inner;
                _forwarder = Task.Run(async () =>
                {
                    try
                    {
                        while (await inner.Messages.WaitToReadAsync())
                        {
                            while (inner.Messages.TryRead(out var message)) _messages.Writer.TryWrite(message);
                        }

                        _messages.Writer.TryComplete();
                    }
                    catch (Exception ex)
                    {
                        _messages.Writer.TryComplete(ex);
                    }
                });
            }

            public void Lose() => _messages.Writer.TryComplete(new ReceiverLostException("simulated channel close"));

            public ChannelReader<RawMessage> Messages => _messages.Reader;

            public Task AckAsync(ulong deliveryTag, bool multiple = false, CancellationToken cancellationToken = default)
                => _inner.AckAsync(deliveryTag, multiple, cancellationToken);

            public Task RejectAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken = default)
                => _inner.RejectAsync(deliveryTag, requeue, cancellationToken);

            public async ValueTask DisposeAsync()
            {
                await _inner.DisposeAsync();
                await _forwarder;
            }
        }
    }
}
