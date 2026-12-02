using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Memory;
using static MassiveJobs.Core.Tests.TestUtilities;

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

        /// <summary>The app's clock after <see cref="UseFakeTime"/>; null on the system clock.</summary>
        protected FakeTimeProvider Time;

        /// <summary>
        /// The fake clock's start: a quarter second into a second, so that the runs of an every-second job are clearly
        /// apart from the start.
        /// </summary>
        protected static readonly DateTimeOffset FakeStart = new DateTimeOffset(2026, 12, 2, 10, 0, 0, 250, TimeSpan.Zero);

        [TestInitialize]
        public void InitBase()
        {
            Counter = new Counter();
            Messages = new InMemoryMessages();
            Settings = new MassiveJobsSettings
            {
                ImmediateWorkersCount = 1,
                LongRunningWorkersCount = 1
            };
        }

        [TestCleanup]
        public void CleanupBase()
        {
            MassiveJobsMediator.Deinitialize();
            (Services as IDisposable)?.Dispose();
            Messages.Dispose();
        }

        /// <summary>
        /// Runs the app on a fake clock (call before <see cref="Build"/>): delayed messages, periodic runs, retries and
        /// timeouts wait until the test advances <see cref="Time"/>.
        /// </summary>
        protected void UseFakeTime()
        {
            Time = new FakeTimeProvider(FakeStart);
            Messages.Dispose();
            Messages = new InMemoryMessages(Time);
        }

        protected void Build(Action<IServiceCollection> configureServices = null, bool startWorkers = true)
        {
            var services = new ServiceCollection();
            services.AddSingleton(Counter);
            services.AddLogging();

            services.AddMassiveJobs(o => o.CopyFrom(Settings))
                .WithJobsFromAssembly(typeof(InMemoryTestBase).Assembly)
                .UseInMemoryBroker(Messages);

            if (Time != null) services.AddSingleton<TimeProvider>(Time);

            configureServices?.Invoke(services);

            Services = services.BuildServiceProvider();
            StartJobs(Services, startWorkers);
        }

        protected string ImmediateQueue => string.Format(Settings.ImmediateQueueNameTemplate, 0);
        protected string PeriodicQueue => Settings.PeriodicQueueName;
    }
}
