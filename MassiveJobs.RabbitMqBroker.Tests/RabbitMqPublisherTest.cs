using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core;
using MassiveJobs.Core.Serialization;

namespace MassiveJobs.RabbitMqBroker.Tests
{
    [TestClass]
    public class RabbitMqPublisherTest
    {
        private static int _performCount;
        private readonly IServiceProviderFactory<IServiceCollection> _serviceProviderFactory = new DefaultServiceProviderFactory();

        [TestInitialize]
        public void TestInit()
        {
            _performCount = 0;

            var serviceCollection = new ServiceCollection();

            serviceCollection.AddLogging();

            serviceCollection
                .AddMassiveJobs(o =>
                {
                    o.PublishBatchSize = 300;
                    o.MaxDegreeOfParallelismPerWorker = 2;
                    o.ImmediateWorkersCount = 2;
                    o.BatchSize = 1000;
                })
                .WithJob<DummyJob>("dj")
                .WithJob<DummyJobWithArgs>("djwa")
                .WithJob<DummyJobWithArgs2>("djwa2")
                .UseRabbitMq(s => s.ConnectionString = "amqp://guest:guest@localhost/massivejobs.tests");

            MassiveJobsMediator.Initialize(_serviceProviderFactory.CreateServiceProvider(serviceCollection)).StartJobWorkers();
        }

        [TestCleanup]
        public void TestCleanup()
        {
            MassiveJobsMediator.Deinitialize();
        }

        [TestMethod]
        public void Publish_should_not_throw_exception()
        {
            // warm up (establish connection)
            DummyJobWithArgs2.Publish(new DummyJobArgs2());

            using (var tokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                while (_performCount < 2)
                {
                    Task.Delay(100, tokenSource.Token).Wait(tokenSource.Token);
                }
            }

            var watch = Stopwatch.StartNew();

            JobBatch.Do(() =>
            {
                for (var i = 0; i < 100_000; i++)
                {
                    DummyJobWithArgs.Publish(new DummyJobArgs { SomeId = i });
                }
            });

            watch.Stop();

            Console.WriteLine($"Elapsed: {watch.Elapsed}");
            
            using (var tokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                while (_performCount < 100_002)
                {
                    Task.Delay(100, tokenSource.Token).Wait(tokenSource.Token);
                }
            }

            Assert.AreEqual(100_002, _performCount);
        }

        [TestMethod]
        public void Publish_long_running_should_not_throw_exception()
        {
            DummyJobWithArgs.Publish(new DummyJobArgs { SomeId = 1 }, 10_000); // 10 sec timeout
            
            using (var tokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                while (_performCount < 1)
                {
                    Task.Delay(100, tokenSource.Token).Wait(tokenSource.Token);
                }
            }

            Assert.AreEqual(1, _performCount);
        }

        internal class DummyJob: Job<DummyJob>
        {
            public override void Perform()
            {
                Interlocked.Increment(ref _performCount);
            }
        }

        internal class DummyJobWithArgs : Job<DummyJobWithArgs, DummyJobArgs>
        {
            public override void Perform(DummyJobArgs _)
            {
                Interlocked.Increment(ref _performCount);
            }
        }

        internal class DummyJobWithArgs2 : Job<DummyJobWithArgs2, DummyJobArgs2>
        {
            public override void Perform(DummyJobArgs2 _)
            {
                Interlocked.Increment(ref _performCount);
                Interlocked.Increment(ref _performCount);
            }
        }

        internal class DummyJobArgs
        {
            public int SomeId { get; set; }

            public string SomeName { get; set; }
        }

        internal class DummyJobArgs2
        {
            public int SomeId2 { get; set; }

            public string SomeName2 { get; set; }
        }
    }
}
