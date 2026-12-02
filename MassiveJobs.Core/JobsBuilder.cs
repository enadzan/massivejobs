using System;
using System.Reflection;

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

            ServiceCollection.TryAddScoped<IJobPublisher, DefaultJobPublisher>();
            ServiceCollection.TryAddSingleton<PeriodicJobRegistry>();
            ServiceCollection.TryAddSingleton(sp => new JobRegistry(sp.GetServices<JobRegistration>(), sp.GetServices<PeriodicJobDefinition>()));

            return this;
        }

        /// <summary>
        /// Registers a job: only registered jobs can be published and run. The tag is the name its messages carry:
        /// <paramref name="tag"/>, else the job's <see cref="JobTagAttribute"/>, else its full class name. Apps that
        /// publish the job and apps that run it must register it under the same tag.
        /// </summary>
        public JobsBuilder WithJob<TJob>(string tag = null) => AddRegistration(JobRegistration.Create(typeof(TJob), tag));

        /// <summary>
        /// Registers a job with its arguments type. Needed only for a class that isn't a <c>Job</c>/<c>JobAsync</c> and
        /// has <c>Perform</c> methods for several argument types; see <see cref="WithJob{TJob}"/>.
        /// </summary>
        public JobsBuilder WithJob<TJob, TArgs>(string tag = null) => AddRegistration(JobRegistration.Create(typeof(TJob), tag, typeof(TArgs)));

        /// <summary>
        /// Registers every job in <paramref name="assembly"/> (concrete classes derived from <c>Job</c> or <c>JobAsync</c>),
        /// each under its <see cref="JobTagAttribute"/> or its full class name.
        /// </summary>
        public JobsBuilder WithJobsFromAssembly(Assembly assembly)
        {
            foreach (var registration in JobRegistration.FromAssembly(assembly)) AddRegistration(registration);
            return this;
        }

        private JobsBuilder AddRegistration(JobRegistration registration)
        {
            ServiceCollection.AddSingleton(registration);
            return this;
        }

        /// <summary>
        /// Defines a periodic job (see <see cref="PeriodicJobDefinition"/>), and registers its job. Every app that defines
        /// periodic jobs must define the same ones: an app drops the runs of periodic jobs it doesn't define.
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
