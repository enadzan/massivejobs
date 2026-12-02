using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.Extensions.Options;

namespace MassiveJobs.RabbitMqBroker
{
    /// <summary>
    /// Checks the connection options when MassiveJobs starts, and reports every problem at once. Never puts the connection
    /// string in a message: it can hold a password.
    /// </summary>
    internal sealed class RabbitMqOptionsValidator : IValidateOptions<RabbitMqOptions>
    {
        public ValidateOptionsResult Validate(string? name, RabbitMqOptions options)
        {
            var errors = new List<string>();
            var tls = options.SslEnabled;

            if (options.ConnectionString is string connectionString && !string.IsNullOrWhiteSpace(connectionString))
            {
                if (!Uri.TryCreate(connectionString.Trim(), UriKind.Absolute, out var uri)
                    || (uri.Scheme != "amqp" && uri.Scheme != "amqps")
                    || string.IsNullOrEmpty(uri.Host))
                {
                    errors.Add("ConnectionString isn't an AMQP URI (amqp://user:password@host:port/vhost, or amqps:// for TLS)");
                }
                else
                {
                    tls = uri.Scheme == "amqps";
                }

                var alsoSet = new List<string>();
                if (options.HostNames != null) alsoSet.Add(nameof(RabbitMqOptions.HostNames));
                if (options.Port != -1) alsoSet.Add(nameof(RabbitMqOptions.Port));
                if (options.VirtualHost != null) alsoSet.Add(nameof(RabbitMqOptions.VirtualHost));
                if (options.Username != null) alsoSet.Add(nameof(RabbitMqOptions.Username));
                if (options.Password != null) alsoSet.Add(nameof(RabbitMqOptions.Password));
                if (options.SslEnabled) alsoSet.Add(nameof(RabbitMqOptions.SslEnabled) + " (use amqps://)");

                if (alsoSet.Count > 0)
                {
                    errors.Add($"ConnectionString is set, and so are {string.Join(", ", alsoSet)}: use one or the other");
                }
            }
            else if (options.HostNames != null && (options.HostNames.Length == 0 || options.HostNames.Any(string.IsNullOrWhiteSpace)))
            {
                errors.Add("HostNames is empty or has an empty host name");
            }

            if (options.Port != -1 && (options.Port < 1 || options.Port > 65535))
            {
                errors.Add($"Port is {options.Port}: it must be 1-65535, or -1 for the default");
            }

            if (!tls && (options.SslClientCertPath != null || options.SslServerName != null))
            {
                errors.Add("SslServerName or SslClientCertPath is set, but TLS is off (set SslEnabled, or use amqps://)");
            }

            return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
        }
    }
}
