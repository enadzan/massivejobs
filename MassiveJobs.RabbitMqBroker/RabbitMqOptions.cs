using System;

namespace MassiveJobs.RabbitMqBroker
{
    /// <summary>
    /// How to connect to RabbitMQ, set with <c>.UseRabbitMq(o => …)</c>: a <see cref="ConnectionString"/>, or the
    /// connection properties. Like any <c>IOptions&lt;RabbitMqOptions&gt;</c>, they can also be bound from
    /// configuration, e.g. with <c>services.AddOptions&lt;RabbitMqOptions&gt;().BindConfiguration("RabbitMq")</c>. They're
    /// validated when MassiveJobs starts. MassiveJobs needs RabbitMQ 4.4 or later (delayed delivery in quorum queues).
    /// The prefetch count is <see cref="MassiveJobs.Core.MassiveJobsOptions.BatchSize"/>.
    /// </summary>
    public sealed class RabbitMqOptions
    {
        /// <summary>
        /// An AMQP URI: <c>amqp://user:password@host:port/vhost</c>, or <c>amqps://…</c> for TLS. Characters of the user
        /// name, password and virtual host that aren't allowed in a URI are percent-encoded (the default virtual host
        /// <c>/</c> is <c>%2F</c>, or left out). When it's set, <see cref="HostNames"/>, <see cref="Port"/>,
        /// <see cref="VirtualHost"/>, <see cref="Username"/>, <see cref="Password"/> and <see cref="SslEnabled"/> must not be.
        /// </summary>
        public string? ConnectionString { get; set; }

        /// <summary>
        /// The RabbitMQ nodes, tried in order until one accepts the connection. Default <c>localhost</c>.
        /// </summary>
        public string[]? HostNames { get; set; }

        /// <summary>The port; -1 (the default) for 5672, or 5671 with TLS.</summary>
        public int Port { get; set; } = -1;

        /// <summary>Default <c>/</c>.</summary>
        public string? VirtualHost { get; set; }

        /// <summary>
        /// Default <c>guest</c>, like the password: RabbitMQ accepts the <c>guest</c> user only from localhost.
        /// </summary>
        public string? Username { get; set; }

        public string? Password { get; set; }

        public bool SslEnabled { get; set; }

        /// <summary>The server name the certificate must have; by default the host name.</summary>
        public string? SslServerName { get; set; }

        public string? SslClientCertPath { get; set; }

        public string? SslClientCertPassPhrase { get; set; }

        internal const string DefaultHostName = "localhost";
        internal const string DefaultVirtualHost = "/";
        internal const string DefaultUser = "guest";
        internal const string DefaultPassword = "guest";

        /// <summary>The connection string as a URI, or null without one. Validated at startup.</summary>
        internal Uri? GetUri()
        {
            return string.IsNullOrWhiteSpace(ConnectionString) ? null : new Uri(ConnectionString!.Trim(), UriKind.Absolute);
        }
    }
}
