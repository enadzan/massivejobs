using System;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using MassiveJobs.Core.Serialization;

namespace MassiveJobs.Core
{
    public class JobsBuilder
    {
        public IServiceCollection ServiceCollection { get; }

        private JobsBuilder(IServiceCollection serviceCollection)
        {
            ServiceCollection = serviceCollection;
        }

        public static JobsBuilder Configure(IServiceCollection serviceCollection)
        {
            return new JobsBuilder(serviceCollection);
        }

        public static void DisposeJobs()
        {
            MassiveJobsMediator.Deinitialize();
        }

        public JobsBuilder WithDefaultImplementations(MassiveJobsSettings settings)
        {
            ServiceCollection.AddSingleton(settings);

            ServiceCollection.TryAddSingleton<IWorkerCoordinator, WorkerCoordinator>();
            ServiceCollection.TryAddSingleton<IJobRunner, DefaultJobRunner>();
            ServiceCollection.TryAddSingleton<IJobSerializer, DefaultSerializer>();
            ServiceCollection.TryAddSingleton<IJobTypeProvider, DefaultTypeProvider>();

            ServiceCollection.TryAddScoped<IJobPublisher, DefaultJobPublisher>();
            ServiceCollection.TryAddSingleton<PeriodicJobRegistry>();

            return this;
        }

        /// <summary>
        /// Defines a periodic job (see <see cref="PeriodicJobDefinition"/>). Every app that runs workers must define the
        /// same periodic jobs: an app drops the runs of periodic jobs it doesn't define.
        /// </summary>
        public JobsBuilder WithPeriodicJob<TJob>(string id, PeriodicSchedule schedule, int? timeoutMs = null)
            => WithPeriodicJob(PeriodicJobDefinition.For<TJob>(id, schedule, timeoutMs));

        /// <inheritdoc cref="WithPeriodicJob{TJob}"/>
        public JobsBuilder WithPeriodicJob<TJob, TArgs>(string id, PeriodicSchedule schedule, TArgs args, int? timeoutMs = null)
            => WithPeriodicJob(PeriodicJobDefinition.For<TJob, TArgs>(id, schedule, args, timeoutMs));

        /// <inheritdoc cref="WithPeriodicJob{TJob}"/>
        public JobsBuilder WithPeriodicJob(PeriodicJobDefinition definition)
        {
            if (definition == null) throw new ArgumentNullException(nameof(definition));

            ServiceCollection.AddSingleton(definition);
            return this;
        }

        public void Build(IServiceProvider serviceProvider, bool startWorkers = true)
        {
            MassiveJobsMediator.Initialize(serviceProvider);

            if (startWorkers)
            {
                MassiveJobsMediator.DefaultInstance.StartJobWorkers();
            }
        }
    }
}
