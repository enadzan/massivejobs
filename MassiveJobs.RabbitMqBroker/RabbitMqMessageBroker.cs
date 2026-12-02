using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using RabbitMQ.Client;
using RabbitMQ.Client.Events;

using MassiveJobs.Core;

namespace MassiveJobs.RabbitMqBroker
{
    /// <summary>
    /// Shared connection handling for the RabbitMQ publisher and consumer. Needs RabbitMQ 4.4 or later. The connection is created on first use and
    /// re-created on the next use after it closed; the library's automatic recovery is off, because MassiveJobs'
    /// workers re-create their receivers themselves.
    /// </summary>
    public abstract class RabbitMqMessageBroker : IDisposable, IAsyncDisposable
    {
        protected readonly ILogger Logger;
        protected readonly string ExchangeName;
        protected readonly MassiveJobsOptions MassiveJobsOptions;
        protected readonly RabbitMqOptions RabbitMqOptions;

        private readonly SemaphoreSlim _connectionLock = new SemaphoreSlim(1, 1);
        private readonly ConnectionFactory _connectionFactory;

        // The nodes to try, or null to connect to the connection string's host.
        private readonly IList<string> _hostNames;

        private volatile IConnection _connection;
        private int _disposed;

        protected RabbitMqMessageBroker(RabbitMqOptions rabbitMqOptions, MassiveJobsOptions massiveJobsOptions, ILogger logger)
        {
            Logger = logger;
            ExchangeName = $"{massiveJobsOptions.NamePrefix}massivejobs.direct";

            RabbitMqOptions = rabbitMqOptions;
            MassiveJobsOptions = massiveJobsOptions;

            _connectionFactory = CreateConnectionFactory(rabbitMqOptions);
            _hostNames = rabbitMqOptions.GetUri() != null ? null : rabbitMqOptions.HostNames ?? new[] { RabbitMqOptions.DefaultHostName };
        }

        /// <summary>
        /// The factory of the connection string (a URI sets the host, port, user, password, virtual host and TLS), or of the
        /// connection properties.
        /// </summary>
        internal static ConnectionFactory CreateConnectionFactory(RabbitMqOptions options)
        {
            var factory = new ConnectionFactory
            {
                AutomaticRecoveryEnabled = false,
                TopologyRecoveryEnabled = false,
                RequestedHeartbeat = TimeSpan.FromSeconds(10),
                ClientProvidedName = $"MassiveJobs.NET/{GetEntryFileName()}"
            };

            var uri = options.GetUri();
            if (uri != null)
            {
                factory.Uri = uri;
            }
            else
            {
                factory.Port = options.Port;
                factory.UserName = options.Username ?? RabbitMqOptions.DefaultUser;
                factory.Password = options.Password ?? RabbitMqOptions.DefaultUser;
                factory.VirtualHost = options.VirtualHost ?? RabbitMqOptions.DefaultVirtualHost;
                factory.Ssl.Enabled = options.SslEnabled;
            }

            if (options.SslServerName != null) factory.Ssl.ServerName = options.SslServerName;
            factory.Ssl.CertPath = options.SslClientCertPath;
            factory.Ssl.CertPassphrase = options.SslClientCertPassPhrase;

            return factory;
        }

        /// <summary>
        /// Returns the open connection, connecting (and declaring the topology) if there is none.
        /// </summary>
        protected async Task<IConnection> GetConnectionAsync(CancellationToken cancellationToken)
        {
            var connection = _connection;
            if (connection != null && connection.IsOpen) return connection;

            await _connectionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(GetType().Name);

                connection = _connection;
                if (connection != null && connection.IsOpen) return connection;

                if (connection != null)
                {
                    _connection = null;
                    await DisposeConnectionAsync(connection).ConfigureAwait(false);
                }

                Logger.LogDebug("Connecting to RabbitMQ");

                connection = _hostNames != null
                    ? await _connectionFactory.CreateConnectionAsync(_hostNames, cancellationToken).ConfigureAwait(false)
                    : await _connectionFactory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    connection.ConnectionShutdownAsync += OnConnectionShutdownAsync;
                    connection.ConnectionBlockedAsync += OnConnectionBlockedAsync;
                    connection.ConnectionUnblockedAsync += OnConnectionUnblockedAsync;
                    connection.CallbackExceptionAsync += OnCallbackExceptionAsync;

                    CheckServerVersion(connection);

                    var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    await using (channel.ConfigureAwait(false))
                    {
                        await DeclareTopologyAsync(channel, cancellationToken).ConfigureAwait(false);
                        await channel.CloseAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch
                {
                    await DisposeConnectionAsync(connection).ConfigureAwait(false);
                    throw;
                }

                _connection = connection;
                Logger.LogInformation("Connected to RabbitMQ");

                return connection;
            }
            finally
            {
                _connectionLock.Release();
            }
        }

        /// <summary>
        /// The oldest RabbitMQ that delivers quorum queue messages at their <c>x-opt-delivery-time</c>. Older versions
        /// ignore the header, and scheduled jobs and retries would run at once.
        /// </summary>
        public static readonly Version MinimumServerVersion = new Version(4, 4);

        private static void CheckServerVersion(IConnection connection)
        {
            string text = null;
            if (connection.ServerProperties != null && connection.ServerProperties.TryGetValue("version", out var value))
            {
                text = value is byte[] bytes ? System.Text.Encoding.UTF8.GetString(bytes) : value?.ToString();
            }

            // e.g. "4.4.0", "4.4.0-rc.1", "4.5.0+12.gabcdef"
            var numeric = text?.Split('-', '+')[0];
            if (numeric == null || !Version.TryParse(numeric, out var version))
            {
                throw new NotSupportedException($"Can't tell the RabbitMQ version ('{text}'). MassiveJobs needs RabbitMQ {MinimumServerVersion} or later.");
            }

            if (version < MinimumServerVersion)
            {
                throw new NotSupportedException(
                    $"RabbitMQ {text} is too old. MassiveJobs needs RabbitMQ {MinimumServerVersion} or later (delayed delivery in quorum queues).");
            }
        }

        private Task OnConnectionShutdownAsync(object sender, ShutdownEventArgs e)
        {
            if (e.Initiator == ShutdownInitiator.Application)
            {
                Logger.LogDebug("RabbitMQ connection closed by the application");
            }
            else
            {
                Logger.LogWarning("RabbitMQ connection shut down: {Initiator} {ReplyCode} {ReplyText}", e.Initiator, e.ReplyCode, e.ReplyText);
            }

            return Task.CompletedTask;
        }

        private Task OnConnectionBlockedAsync(object sender, ConnectionBlockedEventArgs e)
        {
            Logger.LogWarning("RabbitMQ connection blocked: {Reason}", e.Reason);
            return Task.CompletedTask;
        }

        private Task OnConnectionUnblockedAsync(object sender, AsyncEventArgs e)
        {
            Logger.LogInformation("RabbitMQ connection unblocked");
            return Task.CompletedTask;
        }

        private Task OnCallbackExceptionAsync(object sender, CallbackExceptionEventArgs e)
        {
            Logger.LogError(e.Exception, "RabbitMQ callback exception");
            return Task.CompletedTask;
        }

        private async Task DisposeConnectionAsync(IConnection connection)
        {
            connection.ConnectionShutdownAsync -= OnConnectionShutdownAsync;
            connection.ConnectionBlockedAsync -= OnConnectionBlockedAsync;
            connection.ConnectionUnblockedAsync -= OnConnectionUnblockedAsync;
            connection.CallbackExceptionAsync -= OnCallbackExceptionAsync;

            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed disposing RabbitMQ connection");
            }
        }

        public void Dispose()
        {
            // Sync disposal for containers disposed synchronously.
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            await OnDisposingAsync().ConfigureAwait(false);

            await _connectionLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var connection = _connection;
                _connection = null;

                if (connection != null)
                {
                    await DisposeConnectionAsync(connection).ConfigureAwait(false);
                }
            }
            finally
            {
                _connectionLock.Release();
            }
        }

        /// <summary>
        /// Called once before the connection is closed.
        /// </summary>
        protected virtual Task OnDisposingAsync() => Task.CompletedTask;

        private static string GetEntryFileName()
        {
            try
            {
                var location = System.Reflection.Assembly.GetEntryAssembly()?.Location ?? "unknown";
                return Path.GetFileName(location);
            }
            catch
            {
                return "unknown";
            }
        }

        /// <summary>
        /// Declares the exchange and the queues. All queues are quorum queues: replicated, and they deliver messages at
        /// their delivery time (scheduled jobs, retries, periodic runs).
        /// </summary>
        protected virtual async Task DeclareTopologyAsync(IChannel channel, CancellationToken cancellationToken)
        {
            var options = MassiveJobsOptions;

            await channel.ExchangeDeclareAsync(ExchangeName, ExchangeType.Direct, durable: true, autoDelete: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            for (var i = 0; i < options.ImmediateWorkersCount; i++)
            {
                await DeclareJobQueueAsync(channel, string.Format(options.ImmediateQueueNameTemplate, i), cancellationToken).ConfigureAwait(false);
            }

            for (var i = 0; i < options.LongRunningWorkersCount; i++)
            {
                await DeclareJobQueueAsync(channel, string.Format(options.LongRunningQueueNameTemplate, i), cancellationToken).ConfigureAwait(false);
            }

            // One app at a time handles the periodic queue: the runs are de-duplicated in its memory.
            var periodicArguments = JobQueueArguments();
            periodicArguments["x-single-active-consumer"] = true;
            await DeclareAndBindQueueAsync(channel, options.PeriodicQueueName, periodicArguments, cancellationToken).ConfigureAwait(false);

            // No delivery limit: browsing the failed jobs (IFailedJobs) returns the messages it looks at to the queue, and
            // over the default limit (20) the broker would drop them.
            var failedArguments = new Dictionary<string, object> { ["x-queue-type"] = "quorum", ["x-delivery-limit"] = -1 };
            await DeclareAndBindQueueAsync(channel, options.FailedQueueName, failedArguments, cancellationToken).ConfigureAwait(false);
        }

        private Task DeclareJobQueueAsync(IChannel channel, string queueName, CancellationToken cancellationToken)
            => DeclareAndBindQueueAsync(channel, queueName, JobQueueArguments(), cancellationToken);

        /// <summary>
        /// A message that was delivered too many times without being settled (a job that crashes the process, again and
        /// again) is moved to the failed queue by the broker, instead of being dropped (quorum queues' delivery limit,
        /// 20 by default).
        /// </summary>
        private Dictionary<string, object> JobQueueArguments()
        {
            var arguments = new Dictionary<string, object>
            {
                ["x-queue-type"] = "quorum",
                ["x-dead-letter-exchange"] = ExchangeName,
                ["x-dead-letter-routing-key"] = MassiveJobsOptions.FailedQueueName,
                // at-least-once dead-lettering needs reject-publish, so a full queue refuses publishes (they fail)
                ["x-dead-letter-strategy"] = "at-least-once",
                ["x-overflow"] = "reject-publish"
            };

            if (MassiveJobsOptions.MaxQueueLength > 0)
            {
                arguments["x-max-length"] = MassiveJobsOptions.MaxQueueLength;
            }

            return arguments;
        }

        protected async Task DeclareAndBindQueueAsync(IChannel channel, string queueName, IDictionary<string, object> arguments,
            CancellationToken cancellationToken)
        {
            await channel.QueueDeclareAsync(queueName, durable: true, exclusive: false, autoDelete: false, arguments: arguments,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await channel.QueueBindAsync(queueName, ExchangeName, queueName, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }
}
