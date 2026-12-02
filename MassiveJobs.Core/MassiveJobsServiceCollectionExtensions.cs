using System;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

using MassiveJobs.Core;
using MassiveJobs.Core.Serialization;

// In this namespace, like the framework's own Add… methods, so that it's found without a using.
namespace Microsoft.Extensions.DependencyInjection
{
    public static class MassiveJobsServiceCollectionExtensions
    {
        /// <summary>
        /// Adds MassiveJobs: the publisher (<see cref="IJobPublisher"/>), the workers, and a hosted service that starts them
        /// with the host and stops them with it. Register the jobs and the broker on the returned builder. Can be called
        /// more than once (e.g. by several modules of an app): the configure actions add up.
        /// <para>
        /// Without a host, start MassiveJobs yourself once the service provider is built:
        /// <c>await MassiveJobsMediator.Initialize(provider).StartAsync()</c>, and stop it with <c>StopAsync</c>.
        /// </para>
        /// </summary>
        /// <param name="configure">Sets the <see cref="MassiveJobsOptions"/>. They can also come from configuration
        /// (<c>services.AddOptions&lt;MassiveJobsOptions&gt;().BindConfiguration("MassiveJobs")</c>).</param>
        public static MassiveJobsBuilder AddMassiveJobs(this IServiceCollection services, Action<MassiveJobsOptions>? configure = null)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));

            var optionsBuilder = services.AddOptions<MassiveJobsOptions>();
            if (configure != null) optionsBuilder.Configure(configure);

            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MassiveJobsOptions>, MassiveJobsOptionsValidator>());

            // The library's own classes take the options themselves.
            services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<MassiveJobsOptions>>().Value);

            // Every clock read and wait goes through it: tests replace it with a FakeTimeProvider.
            services.TryAddSingleton(TimeProvider.System);

            services.TryAddSingleton<IWorkerCoordinator, WorkerCoordinator>();
            services.TryAddSingleton<IJobRunner, DefaultJobRunner>();
            services.TryAddSingleton<IJobSerializer>(sp => new DefaultSerializer(sp.GetRequiredService<MassiveJobsOptions>().JsonTypeInfoResolver));
            services.TryAddScoped<IJobPublisher, DefaultJobPublisher>();
            services.TryAddSingleton<IFailedJobs, FailedJobs>();
            services.TryAddSingleton<PeriodicJobRegistry>();
            services.TryAddSingleton(sp => new JobRegistry(sp.GetServices<JobRegistration>(), sp.GetServices<PeriodicJobDefinition>()));

            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, MassiveJobsHostedService>());

            return new MassiveJobsBuilder(services);
        }
    }
}
