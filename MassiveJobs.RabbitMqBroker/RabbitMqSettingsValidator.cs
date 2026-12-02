using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.Extensions.Options;

namespace MassiveJobs.RabbitMqBroker
{
    /// <summary>
    /// Checks the connection settings when MassiveJobs starts, and reports every problem at once. Never puts the connection
    /// string in a message: it can hold a password.
    /// </summary>
    internal sealed class RabbitMqSettingsValidator : IValidateOptions<RabbitMqSettings>
    {
        public ValidateOptionsResult Validate(string name, RabbitMqSettings settings)
        {
            var errors = new List<string>();
            var tls = settings.SslEnabled;

            if (!string.IsNullOrWhiteSpace(settings.ConnectionString))
            {
                if (!Uri.TryCreate(settings.ConnectionString.Trim(), UriKind.Absolute, out var uri)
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
                if (settings.HostNames != null) alsoSet.Add(nameof(RabbitMqSettings.HostNames));
                if (settings.Port != -1) alsoSet.Add(nameof(RabbitMqSettings.Port));
                if (settings.VirtualHost != null) alsoSet.Add(nameof(RabbitMqSettings.VirtualHost));
                if (settings.Username != null) alsoSet.Add(nameof(RabbitMqSettings.Username));
                if (settings.Password != null) alsoSet.Add(nameof(RabbitMqSettings.Password));
                if (settings.SslEnabled) alsoSet.Add(nameof(RabbitMqSettings.SslEnabled) + " (use amqps://)");

                if (alsoSet.Count > 0)
                {
                    errors.Add($"ConnectionString is set, and so are {string.Join(", ", alsoSet)}: use one or the other");
                }
            }
            else if (settings.HostNames != null && (settings.HostNames.Length == 0 || settings.HostNames.Any(string.IsNullOrWhiteSpace)))
            {
                errors.Add("HostNames is empty or has an empty host name");
            }

            if (settings.Port != -1 && (settings.Port < 1 || settings.Port > 65535))
            {
                errors.Add($"Port is {settings.Port}: it must be 1-65535, or -1 for the default");
            }

            if (!tls && (settings.SslClientCertPath != null || settings.SslServerName != null))
            {
                errors.Add("SslServerName or SslClientCertPath is set, but TLS is off (set SslEnabled, or use amqps://)");
            }

            return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
        }
    }
}
