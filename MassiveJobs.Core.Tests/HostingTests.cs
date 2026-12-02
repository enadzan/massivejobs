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
    /// <c>AddMassiveJobs</c> in a real host: options from code and configuration, validation at start, the hosted service.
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
        public async Task The_host_lets_running_jobs_finish_when_it_stops_and_cancels_them_with_its_token()
        {
            var builder = CreateBuilder();
            builder.Services.AddMassiveJobs(o =>
                {
                    o.ImmediateWorkersCount = 1;
                    o.MaxDegreeOfParallelismPerWorker = 2;
                })
                .WithJob<BlockingJob>("blocking")
                .UseInMemoryBroker(_messages);

            BlockingJob.Reset();

            using (var host = builder.Build())
            {
                await host.StartAsync();

                using (var scope = host.Services.CreateScope())
                {
                    var publisher = scope.ServiceProvider.GetRequiredService<IJobPublisher>();
                    await publisher.PublishAsync<BlockingJob>();
                    await publisher.PublishAsync<BlockingJob>();
                }

                WaitFor(() => BlockingJob.Started == 2, 3000);
                Assert.AreEqual(2, BlockingJob.Started, "both jobs run (two per worker)");

                using (var hostShutdown = new CancellationTokenSource())
                {
                    var stop = host.StopAsync(hostShutdown.Token);

                    // The first job finishes, and is acknowledged; the second is still running when the host gives up.
                    BlockingJob.ReleaseOne.TrySetResult(true);
                    WaitFor(() => BlockingJob.Finished == 1, 3000);
                    Assert.IsFalse(stop.IsCompleted, "the stop waits for the running job");

                    hostShutdown.Cancel();
                    await stop;
                }

                Assert.AreEqual(1, BlockingJob.Finished);
                Assert.AreEqual(1, BlockingJob.Cancelled, "the other job was cancelled by the host's token");
                Assert.AreEqual(1, _messages.GetCount(), "the cancelled job is back in its queue, not delayed for a retry");
            }
        }

        [TestMethod]
        public void Options_come_from_configuration_and_code()
        {
            var builder = CreateBuilder(new Dictionary<string, string>
            {
                ["MassiveJobs:NamePrefix"] = "cfg.",
                ["MassiveJobs:ImmediateWorkersCount"] = "3",
                ["MassiveJobs:BatchSize"] = "500",
                ["MassiveJobs:UnknownJobTimeout"] = "00:10:00"
            });

            builder.Services.AddOptions<MassiveJobsOptions>().BindConfiguration("MassiveJobs");
            builder.Services.AddMassiveJobs(o => o.MaxDegreeOfParallelismPerWorker = 5).UseInMemoryBroker(_messages);

            using (var host = builder.Build())
            {
                var options = host.Services.GetRequiredService<MassiveJobsOptions>();

                Assert.AreEqual("cfg.", options.NamePrefix);
                Assert.AreEqual("cfg.massivejobs.failed", options.FailedQueueName, "the queue names follow the prefix");
                Assert.AreEqual(3, options.ImmediateWorkersCount);
                Assert.AreEqual((ushort)500, options.BatchSize);
                Assert.AreEqual(TimeSpan.FromMinutes(10), options.UnknownJobTimeout);
                Assert.AreEqual(5, options.MaxDegreeOfParallelismPerWorker);
                Assert.AreSame(host.Services.GetRequiredService<IOptions<MassiveJobsOptions>>().Value, options);
            }
        }

        [TestMethod]
        public async Task Invalid_options_stop_the_host_from_starting()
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
        public async Task Hosted_services_use_the_static_API_when_they_start_and_stop_whatever_their_order()
        {
            var builder = CreateBuilder();

            // Registered before MassiveJobs: starts before it, and stops after it.
            builder.Services.AddHostedService<PublishingService>();
            builder.Services.AddMassiveJobs(o => o.StartWorkers = false)
                .WithJob<HostedJob>("hosted")
                .UseInMemoryBroker(_messages);

            using (var host = builder.Build())
            {
                await host.StartAsync();
                Assert.AreEqual(1, _messages.GetCount(), "published in StartAsync");

                await host.StopAsync();
                Assert.AreEqual(2, _messages.GetCount(), "published in StopAsync");
                Assert.IsFalse(MassiveJobsMediator.IsInitialized, "cleared once every service has stopped");
            }
        }

        [TestMethod]
        public async Task A_host_without_lifecycle_events_sets_up_and_clears_the_static_API_in_start_and_stop()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(_counter);
            services.AddMassiveJobs(o => o.StartWorkers = false)
                .WithJob<HostedJob>("hosted")
                .UseInMemoryBroker(_messages);

            using (var provider = services.BuildServiceProvider())
            {
                // What a host older than 8.0 does: only StartAsync and StopAsync.
                var hostedService = provider.GetServices<IHostedService>().Single();

                await hostedService.StartAsync(CancellationToken.None);
                Assert.IsTrue(MassiveJobsMediator.IsInitialized);

                await hostedService.StopAsync(CancellationToken.None);
                Assert.IsFalse(MassiveJobsMediator.IsInitialized);
            }
        }

        [TestMethod]
        public async Task A_failed_host_start_leaves_no_static_API_behind_once_the_host_is_disposed()
        {
            var builder = CreateBuilder();
            builder.Services.AddMassiveJobs(o => o.StartWorkers = false)
                .WithJob<HostedJob>("hosted")
                .UseInMemoryBroker(_messages);

            // Starts after MassiveJobs has set up the static API, and fails: the host never stops.
            builder.Services.AddHostedService<FailingService>();

            using (var host = builder.Build())
            {
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => host.StartAsync());
            }

            Assert.IsFalse(MassiveJobsMediator.IsInitialized, "disposing the host cleared it");
        }

        [TestMethod]
        public void Parallelism_above_the_prefetch_limit_is_invalid()
        {
            // The prefetch count is a ushort: a larger parallelism wrapped around (70,000 became 4,464).
            var result = new MassiveJobsOptionsValidator().Validate(null, new MassiveJobsOptions { MaxDegreeOfParallelismPerWorker = 70_000 });

            Assert.IsTrue(result.Failed);
            StringAssert.Contains(result.FailureMessage, "MaxDegreeOfParallelismPerWorker");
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
                var options = provider.GetRequiredService<MassiveJobsOptions>();
                Assert.AreEqual("app.", options.NamePrefix);
                Assert.AreEqual(4, options.ImmediateWorkersCount);

                var registry = provider.GetRequiredService<JobRegistry>();
                Assert.IsTrue(registry.TryGetByTag("hosted", out _));
                Assert.IsTrue(registry.TryGetByTag("other", out _));
            }
        }

        internal class PublishingService : IHostedService
        {
            public Task StartAsync(CancellationToken cancellationToken)
            {
                HostedJob.Publish();
                return Task.CompletedTask;
            }

            public Task StopAsync(CancellationToken cancellationToken)
            {
                HostedJob.Publish();
                return Task.CompletedTask;
            }
        }

        internal class FailingService : IHostedService
        {
            public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("can't start");

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }

        // Not derived from Job: the other tests' assembly scans don't register them.
        internal class HostedJob
        {
            private readonly Counter _counter;

            public HostedJob(Counter counter)
            {
                _counter = counter;
            }

            public static void Publish() => MassiveJobsMediator.DefaultInstance.Publish(new[] { JobInfo.For<HostedJob, VoidArgs>(null) });

            public void Perform() => Interlocked.Increment(ref _counter.Value);
        }

        internal class BlockingJob
        {
            public static int Started;
            public static int Finished;
            public static int Cancelled;
            public static TaskCompletionSource<bool> ReleaseOne;

            public static void Reset()
            {
                Started = Finished = Cancelled = _released = 0;
                ReleaseOne = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public async Task Perform(CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Started);

                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
                {
                    // One job takes the release; the other one waits until it's cancelled.
                    var released = ReleaseOne.Task;
                    if (await Task.WhenAny(released, cancelled.Task) == released && Interlocked.Exchange(ref _released, 1) == 0)
                    {
                        Interlocked.Increment(ref Finished);
                        return;
                    }

                    await cancelled.Task;
                    Interlocked.Increment(ref Cancelled);
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }

            private static int _released;
        }

        internal class OtherModuleJob
        {
            public void Perform()
            {
            }
        }
    }
}
