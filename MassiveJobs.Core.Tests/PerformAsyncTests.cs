using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// JobAsync's method is PerformAsync since 1.2; a job written for 1.0/1.1 overrides the obsolete Perform, which the
    /// default PerformAsync calls.
    /// </summary>
    [TestClass]
    public class PerformAsyncTests : InMemoryTestBase
    {
        [TestMethod]
        public async Task A_job_that_overrides_the_obsolete_Perform_runs()
        {
            Build();

            await OldAddJob.PublishAsync(2);
            await OldNoArgsJob.PublishAsync();

            WaitFor(() => Counter.Value == 3, 3000);
            Assert.AreEqual(3, Counter.Value);
        }

        [TestMethod]
        public async Task A_plain_class_with_PerformAsync_runs()
        {
            Build(services => services.AddMassiveJobs().WithJob<PlainAsyncJob>());

            using (var scope = Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<IJobPublisher>().PublishAsync<PlainAsyncJob, int>(5);
            }

            WaitFor(() => Counter.Value == 5, 3000);
            Assert.AreEqual(5, Counter.Value);
        }

        internal class PlainAsyncJob
        {
            private readonly Counter _counter;

            public PlainAsyncJob(Counter counter)
            {
                _counter = counter;
            }

            public async Task PerformAsync(int amount, CancellationToken cancellationToken)
            {
                await Task.Yield();
                Interlocked.Add(ref _counter.Value, amount);
            }
        }

#pragma warning disable CS0672 // a job written for 1.0: overrides the obsolete Perform
        internal class OldAddJob : JobAsync<OldAddJob, int>
        {
            private readonly Counter _counter;

            public OldAddJob(Counter counter)
            {
                _counter = counter;
            }

            public override Task Perform(int amount, CancellationToken cancellationToken)
            {
                Interlocked.Add(ref _counter.Value, amount);
                return Task.CompletedTask;
            }
        }

        internal class OldNoArgsJob : JobAsync<OldNoArgsJob>
        {
            private readonly Counter _counter;

            public OldNoArgsJob(Counter counter)
            {
                _counter = counter;
            }

            public override Task Perform(CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _counter.Value);
                return Task.CompletedTask;
            }
        }
#pragma warning restore CS0672
    }
}
