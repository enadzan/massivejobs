using System;
using System.Linq;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MassiveJobs.Core;
using MassiveJobs.RedisBroker;

// In this namespace, like AddMassiveJobs, so that it's found without a using.
namespace Microsoft.Extensions.DependencyInjection
{
    public static class RedisMassiveJobsBuilderExtensions
    {
        /// <summary>
        /// Uses Redis (8.8 or later) as the broker.
        /// <code>
        /// services.AddMassiveJobs().WithJobsFromAssemblyOf&lt;SendEmailJob&gt;()
        ///     .UseRedis(o => o.ConnectionString = configuration.GetConnectionString("Redis"));
        /// </code>
        /// </summary>
        /// <param name="configure">Sets the <see cref="RedisOptions"/>. They can also come from configuration
        /// (<c>services.AddOptions&lt;RedisOptions&gt;().BindConfiguration("Redis")</c>). Without either, MassiveJobs
        /// connects to localhost:6379.</param>
        public static MassiveJobsBuilder UseRedis(this MassiveJobsBuilder builder, Action<RedisOptions>? configure = null)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));

            var services = builder.Services;

            var optionsBuilder = services.AddOptions<RedisOptions>();
            if (configure != null) optionsBuilder.Configure(configure);

            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RedisOptions>, RedisOptionsValidator>());
            // The marker tells this registration's instance from one the app registered itself.
            services.TryAddSingleton(_ => new DefaultRedisOptions(services));
            services.TryAddSingleton(sp => sp.GetRequiredService<DefaultRedisOptions>().Create(sp));

            // One connection for the three, which follows reloaded configuration (new hosts, rotated credentials).
            services.TryAddSingleton(sp => CreateOptionsSource(sp));
            services.TryAddSingleton(sp => new RedisConnection(sp.GetRequiredService<RedisOptionsSource>(),
                sp.GetRequiredService<ILogger<RedisConnection>>()));

            services.AddSingleton<IMessagePublisher>(sp => new RedisMessagePublisher(sp.GetRequiredService<RedisConnection>(),
                sp.GetRequiredService<MassiveJobsOptions>()));
            services.AddSingleton<IMessageConsumer>(sp => new RedisMessageConsumer(sp.GetRequiredService<RedisConnection>(),
                sp.GetRequiredService<IMessagePublisher>(), sp.GetRequiredService<MassiveJobsOptions>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILoggerFactory>()));
            services.AddSingleton<IQueueBrowser>(sp => new RedisQueueBrowser(sp.GetRequiredService<RedisConnection>()));

            return builder;
        }

        /// <summary>
        /// The RedisOptions singleton UseRedis registers: the initial options of a reloadable source, which watches the
        /// change tokens before it builds them once (IOptions isn't read: it would build them a second time). If the app
        /// registered an IOptions&lt;RedisOptions&gt; itself (<c>Options.Create(…)</c>; AddOptions registers only the open
        /// IOptions&lt;&gt;), its value, used as it is. Created only when that singleton is resolved, so an app-registered
        /// RedisOptions instance leaves the configured options unbuilt. Like UseRabbitMq's.
        /// </summary>
        private sealed class DefaultRedisOptions : IDisposable
        {
            // Read when the options are first resolved, so registrations made after UseRedis count too.
            private readonly IServiceCollection _services;

            public DefaultRedisOptions(IServiceCollection services)
            {
                _services = services;
            }

            public RedisOptionsSource? Source { get; private set; }

            public RedisOptions? Instance { get; private set; }

            public RedisOptions Create(IServiceProvider serviceProvider)
            {
                if (_services.Any(d => d.ServiceType == typeof(IOptions<RedisOptions>)))
                {
                    Instance = serviceProvider.GetRequiredService<IOptions<RedisOptions>>().Value;
                    return Instance;
                }

                Source = new RedisOptionsSource(serviceProvider.GetRequiredService<IOptionsFactory<RedisOptions>>(),
                    serviceProvider.GetServices<IOptionsChangeTokenSource<RedisOptions>>(),
                    serviceProvider.GetRequiredService<ILogger<RedisOptionsSource>>());
                Instance = Source.Current;
                return Instance;
            }

            /// <summary>Disposes the source when the connection never took it (DI disposes it as its own otherwise).</summary>
            public void Dispose() => Source?.Dispose();
        }

        /// <summary>
        /// Follows reloaded configuration, unless the app registered a RedisOptions or IOptions&lt;RedisOptions&gt; instance
        /// of its own: those are used as they are.
        /// </summary>
        private static RedisOptionsSource CreateOptionsSource(IServiceProvider serviceProvider)
        {
            // Validated at startup; an app-registered instance isn't (like UseRabbitMq's): a bad one fails with StackExchange.Redis's message
            var options = serviceProvider.GetRequiredService<RedisOptions>();
            var registered = serviceProvider.GetRequiredService<DefaultRedisOptions>();

            return registered.Source != null && ReferenceEquals(options, registered.Instance)
                ? registered.Source
                : new RedisOptionsSource(options);
        }
    }
}
