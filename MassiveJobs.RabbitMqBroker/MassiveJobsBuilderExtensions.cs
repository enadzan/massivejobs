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
        /// <param name="configure">Sets the <see cref="RabbitMqSettings"/>. They can also come from configuration
        /// (<c>services.AddOptions&lt;RabbitMqSettings&gt;().BindConfiguration("RabbitMq")</c>). Without either, MassiveJobs
        /// connects to localhost as guest.</param>
        public static MassiveJobsBuilder UseRabbitMq(this MassiveJobsBuilder builder, Action<RabbitMqSettings> configure = null)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));

            var services = builder.Services;

            var options = services.AddOptions<RabbitMqSettings>();
            if (configure != null) options.Configure(configure);

            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RabbitMqSettings>, RabbitMqSettingsValidator>());
            services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<RabbitMqSettings>>().Value);

            services.AddSingleton<IMessagePublisher, RabbitMqMessagePublisher>();
            services.AddSingleton<IMessageConsumer, RabbitMqMessageConsumer>();

            return builder;
        }
    }
}
