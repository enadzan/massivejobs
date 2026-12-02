using System;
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

        internal class AddJob : JobAsync<AddJob, int>
        {
            private readonly Counter _counter;

            public AddJob(Counter counter)
            {
                _counter = counter;
            }

            public override Task Perform(int amount, CancellationToken cancellationToken)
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

            public override Task Perform(CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _counter.Value);
                return Task.CompletedTask;
            }
        }
    }
}
