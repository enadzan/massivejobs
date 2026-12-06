using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// The static async API: <c>Job&lt;…&gt;.PublishAsync</c>, through the ambient <see cref="MassiveJobsMediator"/>.
    /// </summary>
    [TestClass]
    public class StaticPublishTests : InMemoryTestBase
    {
        [TestMethod]
        public async Task Static_PublishAsync_runs_the_job()
        {
            Build();

            await AddJob.PublishAsync(2);
            await NoArgsJob.PublishAsync();

            WaitFor(() => Counter.Value == 3, 3000);
            Assert.AreEqual(3, Counter.Value);
        }

        [TestMethod]
        public async Task Static_PublishAsync_schedules_in_a_TimeSpan_or_at_a_time()
        {
            UseFakeTime();
            Build();

            await AddJob.PublishAsync(1, TimeSpan.FromMinutes(5));
            await NoArgsJob.PublishAsync(TimeSpan.FromMinutes(5));
            await AddJob.PublishAsync(10, FakeStart.UtcDateTime.AddMinutes(10));

            WaitFor(() => Messages.GetDelayedCount(ImmediateQueue) == 3, 3000);
            Assert.AreEqual(3, Messages.GetDelayedCount(ImmediateQueue));

            Time.Advance(TimeSpan.FromMinutes(5));
            WaitFor(() => Counter.Value == 2, 3000);
            Assert.AreEqual(2, Counter.Value, "the two jobs due in 5 minutes ran");

            Time.Advance(TimeSpan.FromMinutes(5));
            WaitFor(() => Counter.Value == 12, 3000);
            Assert.AreEqual(12, Counter.Value, "the job due at 10 minutes ran");
        }

        [TestMethod]
        public async Task Static_PublishAsync_in_a_batch_joins_the_batch()
        {
            Build(startWorkers: false);

            await JobBatch.DoAsync(async () =>
            {
                var publish = AddJob.PublishAsync(1);
                Assert.AreEqual(TaskStatus.RanToCompletion, publish.Status, "nothing to wait for: the batch publishes it");
                await publish;

                await NoArgsJob.PublishAsync();

                Assert.AreEqual(0, Messages.GetCount());
            });

            Assert.AreEqual(2, Messages.GetCount());
        }

        [TestMethod]
        public async Task Static_PublishAsync_takes_an_explicit_publisher()
        {
            Build(startWorkers: false);
            MassiveJobsMediator.Deinitialize();

            using (var scope = Services.CreateScope())
            {
                var publisher = scope.ServiceProvider.GetRequiredService<IJobPublisher>();

                await AddJob.PublishAsync(1, publisher);
            }

            Assert.AreEqual(1, Messages.GetCount(), "published without the static instance");
        }

        [TestMethod]
        public async Task A_cancellation_token_can_be_passed_positionally_and_reaches_the_publisher()
        {
            var recorder = new RecordingPublisher();
            Build(services => services.AddSingleton<IJobPublisher>(recorder), startWorkers: false);

            using (var cts = new CancellationTokenSource())
            {
                var ct = cts.Token;
                var at = DateTime.UtcNow.AddHours(1);

                // The static API, through the static instance
                await AddJob.PublishAsync(1, ct);
                await AddJob.PublishAsync(1, TimeSpan.FromMinutes(1), ct);
                await AddJob.PublishAsync(1, at, ct);
                await NoArgsJob.PublishAsync(ct);
                await NoArgsJob.PublishAsync(TimeSpan.FromMinutes(1), ct);
                await NoArgsJob.PublishAsync(at, ct);

                // The static API with an explicit publisher
                await AddJob.PublishAsync(1, recorder, ct);
                await AddJob.PublishAsync(1, TimeSpan.FromMinutes(1), recorder, ct);
                await AddJob.PublishAsync(1, at, recorder, ct);

                // IJobPublisher's extension methods
                await recorder.PublishAsync<AddJob, int>(1, ct);
                await recorder.PublishAsync<AddJob, int>(1, TimeSpan.FromMinutes(1), ct);
                await recorder.PublishAsync<AddJob, int>(1, at, ct);
                await recorder.PublishAsync<AddJob, int>(new[] { 1, 2 }, ct);
                await recorder.PublishAsync<AddJob, int>(new[] { 1, 2 }, TimeSpan.FromMinutes(1), ct);
                await recorder.PublishAsync<NoArgsJob>(ct);
                await recorder.PublishAsync<NoArgsJob>(TimeSpan.FromMinutes(1), ct);
                await recorder.PublishAsync<NoArgsJob>(at, ct);

                Assert.AreEqual(17, recorder.Tokens.Count);
                Assert.IsTrue(recorder.Tokens.All(t => t == ct), "every call passed the token on");
            }
        }

        [TestMethod]
        public async Task A_batch_with_its_own_publisher_needs_no_static_instance()
        {
            Build(startWorkers: false);

            using (var scope = Services.CreateScope())
            {
                var publisher = scope.ServiceProvider.GetRequiredService<IJobPublisher>();
                MassiveJobsMediator.Deinitialize();

                await JobBatch.DoAsync(async () =>
                {
                    await AddJob.PublishAsync(1);
                    await AddJob.PublishAsync(2, TimeSpan.FromMinutes(1));
                    AddJob.Publish(3);
                    NoArgsJob.Publish(TimeSpan.FromMinutes(1));
                }, publisher);
            }

            Assert.AreEqual(4, Messages.GetCount(), "published through the batch's publisher");
        }

        [TestMethod]
        public void A_null_publisher_is_an_argument_error()
        {
            Build(startWorkers: false);

            Assert.ThrowsExactly<ArgumentNullException>(() => AddJob.PublishAsync(1, (IJobPublisher)null));
            Assert.ThrowsExactly<ArgumentNullException>(() => AddJob.PublishAsync(1, TimeSpan.FromMinutes(1), (IJobPublisher)null));
            Assert.ThrowsExactly<ArgumentNullException>(() => AddJob.Publish(1, (IJobPublisher)null));
        }

        private sealed class RecordingPublisher : IJobPublisher
        {
            public readonly List<CancellationToken> Tokens = new List<CancellationToken>();

            public TimeProvider TimeProvider => TimeProvider.System;

            public Task PublishAsync(IEnumerable<JobInfo> jobs, CancellationToken cancellationToken = default)
            {
                lock (Tokens) Tokens.Add(cancellationToken);
                return Task.CompletedTask;
            }

            public void Publish(IEnumerable<JobInfo> jobs)
            {
                lock (Tokens) Tokens.Add(CancellationToken.None);
            }

            public void Dispose()
            {
            }
        }

        internal class AddJob : JobAsync<AddJob, int>
        {
            private readonly Counter _counter;

            public AddJob(Counter counter)
            {
                _counter = counter;
            }

            public override Task PerformAsync(int amount, CancellationToken cancellationToken)
            {
                Interlocked.Add(ref _counter.Value, amount);
                return Task.CompletedTask;
            }
        }

        internal class NoArgsJob : JobAsync<NoArgsJob>
        {
            private readonly Counter _counter;

            public NoArgsJob(Counter counter)
            {
                _counter = counter;
            }

            public override Task PerformAsync(CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _counter.Value);
                return Task.CompletedTask;
            }
        }
    }
}
