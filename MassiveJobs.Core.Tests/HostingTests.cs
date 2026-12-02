using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Memory;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// <c>AddMassiveJobs</c> in a real host: settings from code and configuration, validation at start, the hosted service.
    /// </summary>
    [TestClass]
    public class HostingTests
    {
        private Counter _counter;
        private InMemoryMessages _messages;

        [TestInitialize]
        public void TestInit()
        {
            _counter = new Counter();
            _messages = new InMemoryMessages();
        }

        [TestCleanup]
        public void TestCleanup()
        {
            MassiveJobsMediator.Deinitialize();
            _messages.Dispose();
        }

        private HostApplicationBuilder CreateBuilder(Dictionary<string, string> configuration = null)
        {
            var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            if (configuration != null) builder.Configuration.AddInMemoryCollection(configuration);

            builder.Services.AddSingleton(_counter);
            return builder;
        }

        [TestMethod]
        public async Task The_host_starts_the_workers_and_stops_them()
        {
            var builder = CreateBuilder();
            builder.Services.AddMassiveJobs(o => o.ImmediateWorkersCount = 1)
                .WithJob<HostedJob>("hosted")
                .UseInMemoryBroker(_messages);

            using (var host = builder.Build())
            {
                await host.StartAsync();
                Assert.IsTrue(MassiveJobsMediator.IsInitialized, "the static API points at the host");

                using (var scope = host.Services.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<IJobPublisher>().PublishAsync<HostedJob>();
                }

                WaitFor(() => _counter.Value == 1 && _messages.GetCount() == 0, 3000);
                Assert.AreEqual(1, _counter.Value);

                await host.StopAsync();
                Assert.IsFalse(MassiveJobsMediator.IsInitialized, "stopping the host clears the static API");
            }
        }

        [TestMethod]
        public void Settings_come_from_configuration_and_code()
        {
            var builder = CreateBuilder(new Dictionary<string, string>
            {
                ["MassiveJobs:NamePrefix"] = "cfg.",
                ["MassiveJobs:ImmediateWorkersCount"] = "3",
                ["MassiveJobs:BatchSize"] = "500",
                ["MassiveJobs:UnknownJobTimeout"] = "00:10:00"
            });

            builder.Services.AddOptions<MassiveJobsSettings>().BindConfiguration("MassiveJobs");
            builder.Services.AddMassiveJobs(o => o.MaxDegreeOfParallelismPerWorker = 5).UseInMemoryBroker(_messages);

            using (var host = builder.Build())
            {
                var settings = host.Services.GetRequiredService<MassiveJobsSettings>();

                Assert.AreEqual("cfg.", settings.NamePrefix);
                Assert.AreEqual("cfg.massivejobs.failed", settings.FailedQueueName, "the queue names follow the prefix");
                Assert.AreEqual(3, settings.ImmediateWorkersCount);
                Assert.AreEqual((ushort)500, settings.BatchSize);
                Assert.AreEqual(TimeSpan.FromMinutes(10), settings.UnknownJobTimeout);
                Assert.AreEqual(5, settings.MaxDegreeOfParallelismPerWorker);
                Assert.AreSame(host.Services.GetRequiredService<IOptions<MassiveJobsSettings>>().Value, settings);
            }
        }

        [TestMethod]
        public async Task Invalid_settings_stop_the_host_from_starting()
        {
            var builder = CreateBuilder();
            builder.Services.AddMassiveJobs(o =>
                {
                    o.ImmediateWorkersCount = -1;
                    o.MaxDegreeOfParallelismPerWorker = 0;
                    o.PeriodicSeedInterval = TimeSpan.Zero;
                })
                .UseInMemoryBroker(_messages);

            using (var host = builder.Build())
            {
                var ex = await Assert.ThrowsExactlyAsync<OptionsValidationException>(() => host.StartAsync());

                Assert.AreEqual(3, ex.Failures.Count(), string.Join("; ", ex.Failures));
                StringAssert.Contains(ex.Message, "ImmediateWorkersCount");
                StringAssert.Contains(ex.Message, "MaxDegreeOfParallelismPerWorker");
                StringAssert.Contains(ex.Message, "PeriodicSeedInterval");
            }
        }

        [TestMethod]
        public async Task Without_a_broker_the_host_does_not_start()
        {
            var builder = CreateBuilder();
            builder.Services.AddMassiveJobs().WithJob<HostedJob>("hosted");

            using (var host = builder.Build())
            {
                var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => host.StartAsync());
                StringAssert.Contains(ex.Message, "UseInMemoryBroker");
            }
        }

        [TestMethod]
        public async Task An_app_that_only_publishes_runs_no_workers()
        {
            var builder = CreateBuilder();
            builder.Services.AddMassiveJobs(o => o.StartWorkers = false)
                .WithJob<HostedJob>("hosted")
                .UseInMemoryBroker(_messages);

            using (var host = builder.Build())
            {
                await host.StartAsync();

                // The static API works without workers.
                HostedJob.Publish();

                Assert.AreEqual(1, _messages.GetCount(), "published");
                Assert.AreEqual(0, _counter.Value, "and not run: there are no workers");

                await host.StopAsync();
            }
        }

        [TestMethod]
        public void AddMassiveJobs_can_be_called_by_several_modules()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(_counter);

            services.AddMassiveJobs(o => o.NamePrefix = "app.").WithJob<HostedJob>("hosted").UseInMemoryBroker(_messages);
            services.AddMassiveJobs(o => o.ImmediateWorkersCount = 4).WithJob<OtherModuleJob>("other");

            Assert.AreEqual(1, services.Count(d => d.ServiceType == typeof(IHostedService)), "one hosted service");

            using (var provider = services.BuildServiceProvider())
            {
                var settings = provider.GetRequiredService<MassiveJobsSettings>();
                Assert.AreEqual("app.", settings.NamePrefix);
                Assert.AreEqual(4, settings.ImmediateWorkersCount);

                var registry = provider.GetRequiredService<JobRegistry>();
                Assert.IsTrue(registry.TryGetByTag("hosted", out _));
                Assert.IsTrue(registry.TryGetByTag("other", out _));
            }
        }

        // Not derived from Job: the other tests' assembly scans don't register them.
        private class HostedJob
        {
            private readonly Counter _counter;

            public HostedJob(Counter counter)
            {
                _counter = counter;
            }

            public static void Publish() => MassiveJobsMediator.DefaultInstance.Publish(new[] { JobInfo.For<HostedJob, VoidArgs>(null) });

            public void Perform() => Interlocked.Increment(ref _counter.Value);
        }

        private class OtherModuleJob
        {
            public void Perform()
            {
            }
        }
    }
}
