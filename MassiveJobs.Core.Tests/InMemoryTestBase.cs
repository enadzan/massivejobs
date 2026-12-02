using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Memory;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// Builds a MassiveJobs instance on the in-memory broker per test, with one worker of each kind by default.
    /// Tests in this assembly run sequentially (the static API uses a process-wide instance).
    /// </summary>
    public abstract class InMemoryTestBase
    {
        protected MassiveJobsSettings Settings;
        protected InMemoryMessages Messages;
        internal Counter Counter;
        protected IServiceProvider Services;

        [TestInitialize]
        public void InitBase()
        {
            Counter = new Counter();
            Messages = new InMemoryMessages();
            Settings = new MassiveJobsSettings
            {
                ImmediateWorkersCount = 1,
                ScheduledWorkersCount = 1,
                PeriodicWorkersCount = 1,
                LongRunningWorkersCount = 1
            };
        }

        [TestCleanup]
        public void CleanupBase()
        {
            JobsBuilder.DisposeJobs();
            (Services as IDisposable)?.Dispose();
            Messages.Dispose();
        }

        protected void Build(Action<IServiceCollection> configureServices = null, bool startWorkers = true)
        {
            var services = new ServiceCollection();
            services.AddSingleton(Counter);
            services.AddLogging();

            var builder = JobsBuilder.Configure(services)
                .WithDefaultImplementations(Settings)
                .WithInMemoryBroker(Messages);

            configureServices?.Invoke(services);

            Services = services.BuildServiceProvider();
            builder.Build(Services, startWorkers);
        }

        protected string ImmediateQueue => string.Format(Settings.ImmediateQueueNameTemplate, 0);
        protected string ScheduledQueue => string.Format(Settings.ScheduledQueueNameTemplate, 0);
        protected string PeriodicQueue => string.Format(Settings.PeriodicQueueNameTemplate, 0);
    }
}
