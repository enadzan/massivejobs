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
    /// Shared connection handling for the RabbitMQ publisher and consumer. The connection is created on first use and
    /// re-created on the next use after it closed; the library's automatic recovery is off, because MassiveJobs'
    /// workers re-create their receivers themselves.
    /// </summary>
    public abstract class RabbitMqMessageBroker : IDisposable, IAsyncDisposable
    {
        protected readonly ILogger Logger;
        protected readonly string ExchangeName;
        protected readonly MassiveJobsSettings MassiveJobsSettings;
        protected readonly RabbitMqSettings RabbitMqSettings;

        private readonly SemaphoreSlim _connectionLock = new SemaphoreSlim(1, 1);
        private readonly ConnectionFactory _connectionFactory;

        private volatile IConnection _connection;
        private int _disposed;

        protected RabbitMqMessageBroker(RabbitMqSettings rabbitMqSettings, MassiveJobsSettings massiveJobsSettings, ILogger logger)
        {
            Logger = logger;
            ExchangeName = $"{massiveJobsSettings.NamePrefix}massivejobs.direct";

            RabbitMqSettings = rabbitMqSettings;
            MassiveJobsSettings = massiveJobsSettings;

            _connectionFactory = new ConnectionFactory
            {
                Port = rabbitMqSettings.Port,
                UserName = rabbitMqSettings.Username,
                Password = rabbitMqSettings.Password,
                VirtualHost = rabbitMqSettings.VirtualHost,
                AutomaticRecoveryEnabled = false,
                TopologyRecoveryEnabled = false,
                RequestedHeartbeat = TimeSpan.FromSeconds(10),
                ClientProvidedName = $"MassiveJobs.NET/{GetEntryFileName()}",
                Ssl =
                {
                    Enabled = rabbitMqSettings.SslEnabled,
                    ServerName = rabbitMqSettings.SslServerName,
                    CertPath = rabbitMqSettings.SslClientCertPath,
                    CertPassphrase = rabbitMqSettings.SslClientCertPassPhrase
                }
            };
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

                connection = await _connectionFactory.CreateConnectionAsync(RabbitMqSettings.HostNames, cancellationToken).ConfigureAwait(false);
                try
                {
                    connection.ConnectionShutdownAsync += OnConnectionShutdownAsync;
                    connection.ConnectionBlockedAsync += OnConnectionBlockedAsync;
                    connection.ConnectionUnblockedAsync += OnConnectionUnblockedAsync;
                    connection.CallbackExceptionAsync += OnCallbackExceptionAsync;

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
        /// Declares the exchange, the job queues and the delay tiers. Queue arguments of existing queues are unchanged
        /// from 0.4x: RabbitMQ refuses a declaration whose arguments differ from the existing queue's.
        /// </summary>
        protected virtual async Task DeclareTopologyAsync(IChannel channel, CancellationToken cancellationToken)
        {
            var settings = MassiveJobsSettings;

            await channel.ExchangeDeclareAsync(ExchangeName, ExchangeType.Direct, durable: true, autoDelete: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            for (var i = 0; i < settings.ScheduledWorkersCount; i++)
            {
                await DeclareAndBindQueueAsync(channel, string.Format(settings.ScheduledQueueNameTemplate, i), settings.MaxQueueLength,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            for (var i = 0; i < settings.ImmediateWorkersCount; i++)
            {
                await DeclareAndBindQueueAsync(channel, string.Format(settings.ImmediateQueueNameTemplate, i), settings.MaxQueueLength,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            for (var i = 0; i < settings.LongRunningWorkersCount; i++)
            {
                await DeclareAndBindQueueAsync(channel, string.Format(settings.LongRunningQueueNameTemplate, i), settings.MaxQueueLength,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            for (var i = 0; i < settings.PeriodicWorkersCount; i++)
            {
                await DeclareAndBindQueueAsync(channel, string.Format(settings.PeriodicQueueNameTemplate, i), settings.MaxQueueLength,
                    singleActiveConsumer: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            await DeclareAndBindQueueAsync(channel, settings.ErrorQueueName, QueueLength.NoLimit, isLazy: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            await DeclareAndBindQueueAsync(channel, settings.FailedQueueName, QueueLength.NoLimit, isLazy: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            await DeclareAndBindQueueAsync(channel, settings.StatsQueueName, 1000, dropHeadOnOverflow: true, singleActiveConsumer: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            foreach (var tier in DelayTiers.All)
            {
                var name = tier.GetName(settings.NamePrefix);

                // Fanout: any routing key reaches the tier queue. The routing key is the destination queue: when the
                // message's TTL expires it is dead-lettered to the main exchange with that routing key.
                await channel.ExchangeDeclareAsync(name, ExchangeType.Fanout, durable: true, autoDelete: false,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                var arguments = new Dictionary<string, object>
                {
                    ["x-message-ttl"] = (int)tier.Delay.TotalMilliseconds,
                    ["x-dead-letter-exchange"] = ExchangeName
                };

                await channel.QueueDeclareAsync(name, durable: true, exclusive: false, autoDelete: false, arguments: arguments,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                await channel.QueueBindAsync(name, name, string.Empty, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        protected async Task DeclareAndBindQueueAsync(IChannel channel, string queueName, int maxLength, bool dropHeadOnOverflow = false,
            bool singleActiveConsumer = false, bool isLazy = false, CancellationToken cancellationToken = default)
        {
            var queueArguments = new Dictionary<string, object>();

            if (maxLength > 0)
            {
                queueArguments.Add("x-max-length", maxLength);
                queueArguments.Add("x-overflow", dropHeadOnOverflow ? "drop-head" : "reject-publish");
            }

            if (singleActiveConsumer)
            {
                queueArguments.Add("x-single-active-consumer", true);
            }

            if (isLazy)
            {
                // No effect on RabbitMQ 3.12+, but kept: removing it would make the declaration differ from existing queues.
                queueArguments.Add("x-queue-mode", "lazy");
            }

            await channel.QueueDeclareAsync(queueName, durable: true, exclusive: false, autoDelete: false, arguments: queueArguments,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await channel.QueueBindAsync(queueName, ExchangeName, queueName, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fixed delay queues used for scheduled jobs and retries. A message published to a tier comes back to its
    /// destination queue after the tier's delay; the scheduled worker then holds it, or sends it to the next tier.
    /// </summary>
    public sealed class DelayTiers
    {
        public static readonly IReadOnlyList<DelayTiers> All = new[]
        {
            new DelayTiers("1m", TimeSpan.FromMinutes(1)),
            new DelayTiers("10m", TimeSpan.FromMinutes(10)),
            new DelayTiers("1h", TimeSpan.FromHours(1)),
            new DelayTiers("6h", TimeSpan.FromHours(6)),
            new DelayTiers("1d", TimeSpan.FromDays(1)),
        };

        private DelayTiers(string label, TimeSpan delay)
        {
            Label = label;
            Delay = delay;
        }

        public string Label { get; }
        public TimeSpan Delay { get; }

        /// <summary>Name of both the tier's exchange and its queue.</summary>
        public string GetName(string namePrefix) => $"{namePrefix}massivejobs.delay.{Label}";

        /// <summary>
        /// The longest tier that doesn't overshoot <paramref name="delay"/> (the shortest tier if all do).
        /// </summary>
        public static DelayTiers Choose(TimeSpan delay)
        {
            var chosen = All[0];
            foreach (var tier in All)
            {
                if (tier.Delay <= delay) chosen = tier;
            }

            return chosen;
        }
    }
}
