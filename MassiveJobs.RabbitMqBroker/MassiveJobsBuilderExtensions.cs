using System;

using Microsoft.Extensions.DependencyInjection.Extensions;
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
            services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<RabbitMqOptions>>().Value);

            services.AddSingleton<IMessagePublisher, RabbitMqMessagePublisher>();
            services.AddSingleton<IMessageConsumer, RabbitMqMessageConsumer>();
            services.AddSingleton<IQueueBrowser, RabbitMqQueueBrowser>();

            return builder;
        }
    }
}
