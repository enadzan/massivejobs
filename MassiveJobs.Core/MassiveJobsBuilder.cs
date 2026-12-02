using System;
using System.Reflection;

using Microsoft.Extensions.DependencyInjection;

using MassiveJobs.Core.Memory;

namespace MassiveJobs.Core
{
    /// <summary>
    /// What <c>services.AddMassiveJobs(…)</c> returns: registers the app's jobs and its broker.
    /// <code>
    /// services.AddMassiveJobs(o => o.NamePrefix = "shop.")
    ///     .WithJobsFromAssemblyOf&lt;SendEmailJob&gt;()
    ///     .UseRabbitMq(o => o.ConnectionString = "amqps://user:password@rabbit.example.com/shop");
    /// </code>
    /// </summary>
    public sealed class MassiveJobsBuilder
    {
        internal MassiveJobsBuilder(IServiceCollection services)
        {
            Services = services;
        }

        public IServiceCollection Services { get; }

        /// <summary>
        /// Registers a job: only registered jobs can be published and run. The tag is the name its messages carry:
        /// <paramref name="tag"/>, else the job's <see cref="JobTagAttribute"/>, else its full class name. Apps that
        /// publish the job and apps that run it must register it under the same tag. The job's
        /// <see cref="PeriodicJobAttribute"/>s make it a periodic job of this app.
        /// </summary>
        public MassiveJobsBuilder WithJob<TJob>(string? tag = null) => AddRegistration(JobRegistration.Create(typeof(TJob), tag));

        /// <summary>
        /// Registers a job with its arguments type. Needed only for a class that isn't a <c>Job</c>/<c>JobAsync</c> and
        /// has <c>Perform</c> methods for several argument types; see <see cref="WithJob{TJob}"/>.
        /// </summary>
        public MassiveJobsBuilder WithJob<TJob, TArgs>(string? tag = null) => AddRegistration(JobRegistration.Create(typeof(TJob), tag, typeof(TArgs)));

        /// <summary>
        /// Registers every job in <paramref name="assembly"/> (concrete classes derived from <c>Job</c> or <c>JobAsync</c>),
        /// each under its <see cref="JobTagAttribute"/> or its full class name, with its <see cref="PeriodicJobAttribute"/>s.
        /// </summary>
        public MassiveJobsBuilder WithJobsFromAssembly(Assembly assembly)
        {
            foreach (var registration in JobRegistration.FromAssembly(assembly)) AddRegistration(registration);
            return this;
        }

        /// <summary>
        /// <see cref="WithJobsFromAssembly"/> with the assembly of <typeparamref name="T"/>.
        /// </summary>
        public MassiveJobsBuilder WithJobsFromAssemblyOf<T>() => WithJobsFromAssembly(typeof(T).Assembly);

        /// <summary>
        /// Uses the in-memory broker: jobs run in this process only. For tests and single-process apps.
        /// </summary>
        /// <param name="messages">The message store, e.g. to share one between several service providers in a test; by
        /// default a new one, on the app's <see cref="TimeProvider"/>.</param>
        public MassiveJobsBuilder UseInMemoryBroker(InMemoryMessages? messages = null)
        {
            if (messages != null) Services.AddSingleton(messages);
            else Services.AddSingleton(sp => new InMemoryMessages(sp.GetService<TimeProvider>()));

            Services.AddSingleton<IMessagePublisher, InMemoryMessagePublisher>();
            Services.AddSingleton<IMessageConsumer, InMemoryMessageConsumer>();
            Services.AddSingleton<IQueueBrowser, InMemoryQueueBrowser>();

            return this;
        }

        private MassiveJobsBuilder AddRegistration(JobRegistration registration)
        {
            Services.AddSingleton(registration);
            return this;
        }

        /// <summary>
        /// Defines a periodic job without an attribute. For tests: apps use <see cref="PeriodicJobAttribute"/>.
        /// </summary>
        internal MassiveJobsBuilder WithPeriodicJob(PeriodicJobDefinition definition)
        {
            if (definition == null) throw new ArgumentNullException(nameof(definition));

            Services.AddSingleton(definition);
            return this;
        }
    }
}
