using System;
using System.Linq;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MassiveJobs.Core;
using MassiveJobs.RabbitMqBroker;

// In this namespace, like AddMassiveJobs, so that it's found without a using.
namespace Microsoft.Extensions.DependencyInjection
{
    public static class RabbitMqMassiveJobsBuilderExtensions
    {
        /// <summary>
        /// Uses RabbitMQ (4.4 or later) as the broker.
        /// <code>
        /// services.AddMassiveJobs().WithJobsFromAssemblyOf&lt;SendEmailJob&gt;()
        ///     .UseRabbitMq(o => o.ConnectionString = configuration.GetConnectionString("RabbitMq"));
        /// </code>
        /// </summary>
        /// <param name="configure">Sets the <see cref="RabbitMqOptions"/>. They can also come from configuration
        /// (<c>services.AddOptions&lt;RabbitMqOptions&gt;().BindConfiguration("RabbitMq")</c>). Without either, MassiveJobs
        /// connects to localhost as guest.</param>
        public static MassiveJobsBuilder UseRabbitMq(this MassiveJobsBuilder builder, Action<RabbitMqOptions>? configure = null)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));

            var services = builder.Services;

            var optionsBuilder = services.AddOptions<RabbitMqOptions>();
            if (configure != null) optionsBuilder.Configure(configure);

            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RabbitMqOptions>, RabbitMqOptionsValidator>());
            // The marker tells this registration's instance from one the app registered itself.
            services.TryAddSingleton(_ => new DefaultRabbitMqOptions(services));
            services.TryAddSingleton(sp => sp.GetRequiredService<DefaultRabbitMqOptions>().Create(sp));

            // The three share the options, which follow reloaded configuration (new hosts, rotated credentials).
            services.TryAddSingleton(sp => CreateOptionsSource(sp));
            services.AddSingleton<IMessagePublisher>(sp => new RabbitMqMessagePublisher(sp.GetRequiredService<RabbitMqOptionsSource>(),
                sp.GetRequiredService<MassiveJobsOptions>(), sp.GetRequiredService<ILogger<RabbitMqMessagePublisher>>()));
            services.AddSingleton<IMessageConsumer>(sp => new RabbitMqMessageConsumer(sp.GetRequiredService<RabbitMqOptionsSource>(),
                sp.GetRequiredService<MassiveJobsOptions>(), sp.GetRequiredService<ILoggerFactory>(),
                sp.GetRequiredService<ILogger<RabbitMqMessageConsumer>>()));
            services.AddSingleton<IQueueBrowser>(sp => new RabbitMqQueueBrowser(sp.GetRequiredService<RabbitMqOptionsSource>(),
                sp.GetRequiredService<MassiveJobsOptions>(), sp.GetRequiredService<ILogger<RabbitMqQueueBrowser>>()));

            return builder;
        }

        /// <summary>
        /// The RabbitMqOptions singleton UseRabbitMq registers: the initial options of a reloadable source, which watches
        /// the change tokens before it builds them once (IOptions isn't read: it would build them a second time). If the
        /// app registered an IOptions&lt;RabbitMqOptions&gt; itself (<c>Options.Create(…)</c>; AddOptions registers only
        /// the open IOptions&lt;&gt;), its value, used as it is. Created only when that singleton is resolved, so an
        /// app-registered RabbitMqOptions instance leaves the configured options unbuilt.
        /// </summary>
        private sealed class DefaultRabbitMqOptions : IDisposable
        {
            // Read when the options are first resolved, so registrations made after UseRabbitMq count too.
            private readonly IServiceCollection _services;

            public DefaultRabbitMqOptions(IServiceCollection services)
            {
                _services = services;
            }

            public RabbitMqOptionsSource? Source { get; private set; }

            public RabbitMqOptions? Instance { get; private set; }

            public RabbitMqOptions Create(IServiceProvider serviceProvider)
            {
                if (_services.Any(d => d.ServiceType == typeof(IOptions<RabbitMqOptions>)))
                {
                    Instance = serviceProvider.GetRequiredService<IOptions<RabbitMqOptions>>().Value;
                    return Instance;
                }

                Source = new RabbitMqOptionsSource(serviceProvider.GetRequiredService<IOptionsFactory<RabbitMqOptions>>(),
                    serviceProvider.GetServices<IOptionsChangeTokenSource<RabbitMqOptions>>(),
                    serviceProvider.GetRequiredService<ILogger<RabbitMqOptionsSource>>());
                Instance = Source.Current;
                return Instance;
            }

            /// <summary>Disposes the source when the brokers never took it (DI disposes it as theirs otherwise).</summary>
            public void Dispose() => Source?.Dispose();
        }

        /// <summary>
        /// Follows reloaded configuration, unless the app registered a RabbitMqOptions or IOptions&lt;RabbitMqOptions&gt;
        /// instance of its own: those are used as they are, as before.
        /// </summary>
        private static RabbitMqOptionsSource CreateOptionsSource(IServiceProvider serviceProvider)
        {
            var options = serviceProvider.GetRequiredService<RabbitMqOptions>();   // validated (startup)
            var registered = serviceProvider.GetRequiredService<DefaultRabbitMqOptions>();

            // UseRabbitMq's reloadable options; else the app's own instance (or IOptions), used as it is.
            return registered.Source != null && ReferenceEquals(options, registered.Instance)
                ? registered.Source
                : new RabbitMqOptionsSource(options);
        }
    }
}
