using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Ambient instance behind the static API (<c>Job&lt;…&gt;.Publish</c>, <see cref="JobBatch.Do(Action)"/>).
    /// The workers and the injected <see cref="IJobPublisher"/> don't use it. Prefer injecting <see cref="IJobPublisher"/>:
    /// the static API can only talk to one host per process.
    /// </summary>
    public class MassiveJobsMediator : IJobPublisher, IWorkerCoordinator
    {
        protected static readonly object InitializationLock = new object();

        protected static MassiveJobsMediator DefaultMediator;

        public static MassiveJobsMediator DefaultInstance => DefaultMediator
                                                             ?? throw new InvalidOperationException("MassiveJobsMediator is not initialized");

        public static bool IsInitialized
        {
            get
            {
                lock (InitializationLock)
                {
                    return DefaultMediator != null;
                }
            }
        }

        /// <summary>
        /// Makes <paramref name="serviceProvider"/> the target of the static API. A later call replaces the instance
        /// (H4: it used to keep the first provider, which could already be disposed). Returns the new instance.
        /// </summary>
        public static MassiveJobsMediator Initialize(IServiceProvider serviceProvider)
        {
            if (serviceProvider == null) throw new ArgumentNullException(nameof(serviceProvider));

            // Fail at startup, not at the first publish: invalid options (OptionsValidationException), a bad registration
            // (duplicate tag, a type that can't be a job), no broker, or invalid broker options.
            serviceProvider.GetRequiredService<MassiveJobsOptions>();
            serviceProvider.GetRequiredService<JobRegistry>();
            serviceProvider.GetRequiredService<PeriodicJobRegistry>();

            if (serviceProvider.GetService<IMessagePublisher>() == null || serviceProvider.GetService<IMessageConsumer>() == null)
            {
                throw new InvalidOperationException(
                    "MassiveJobs has no broker: add one with services.AddMassiveJobs().UseRabbitMq(…) or .UseInMemoryBroker()");
            }

            lock (InitializationLock)
            {
                DefaultMediator = new MassiveJobsMediator(serviceProvider);
                return DefaultMediator;
            }
        }

        /// <summary>
        /// Stops the workers of the current instance and clears it.
        /// </summary>
        public static void Deinitialize()
        {
            MassiveJobsMediator mediator;

            lock (InitializationLock)
            {
                mediator = DefaultMediator;
                DefaultMediator = null;
            }

            mediator?.SafeDispose();
        }

        /// <summary>
        /// Clears the ambient instance only if it is <paramref name="mediator"/>, so a host shutting down doesn't
        /// clear an instance another host set. Stops <paramref name="mediator"/>'s workers either way.
        /// </summary>
        public static void Deinitialize(MassiveJobsMediator mediator)
        {
            if (mediator == null) return;

            lock (InitializationLock)
            {
                if (ReferenceEquals(DefaultMediator, mediator)) DefaultMediator = null;
            }

            mediator.SafeDispose();
        }

        protected IServiceProvider ServiceProvider;
        protected IWorkerCoordinator Workers;

        protected MassiveJobsMediator()
        {
        }

        public MassiveJobsMediator(IServiceProvider serviceProvider)
        {
            ServiceProvider = serviceProvider;
            Workers = ServiceProvider.GetRequiredService<IWorkerCoordinator>();
        }

        /// <summary>
        /// Stops the workers without waiting for running jobs: they're cancelled at once, and their messages redelivered
        /// (<see cref="StopAsync"/> lets them finish first). The coordinator itself belongs to the container and is
        /// disposed with it.
        /// </summary>
        public virtual void Dispose()
        {
            try
            {
                // Sync-over-async, like StopJobWorkers: Dispose must return with the workers stopped.
                Workers?.StopAsync(new CancellationToken(canceled: true)).GetAwaiter().GetResult();
            }
            catch (ObjectDisposedException)
            {
                // The container was disposed first; its workers are already stopped.
            }
        }

        public void Publish(IEnumerable<JobInfo> jobs)
        {
            using (var scope = ServiceProvider.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<IJobPublisher>().Publish(jobs);
            }
        }

        public async Task PublishAsync(IEnumerable<JobInfo> jobs, CancellationToken cancellationToken = default)
        {
            using (var scope = ServiceProvider.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<IJobPublisher>().PublishAsync(jobs, cancellationToken).ConfigureAwait(false);
            }
        }

        public TimeProvider TimeProvider => ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;

        public Task StartAsync(CancellationToken cancellationToken = default) => Workers.StartAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken = default) => Workers.StopAsync(cancellationToken);

        public void StartJobWorkers() => Workers.StartJobWorkers();

        public void StopJobWorkers() => Workers.StopJobWorkers();
    }
}
