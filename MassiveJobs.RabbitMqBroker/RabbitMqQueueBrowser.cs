using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using RabbitMQ.Client;

using MassiveJobs.Core;

namespace MassiveJobs.RabbitMqBroker
{
    /// <summary>
    /// Reads queues directly (<c>basic.get</c>), for <see cref="IFailedJobs"/>. Has its own connection, opened on first use,
    /// so tools don't share the workers' connection.
    /// </summary>
    public sealed class RabbitMqQueueBrowser : RabbitMqMessageBroker, IQueueBrowser
    {
        public RabbitMqQueueBrowser(RabbitMqOptions rabbitMqOptions, MassiveJobsOptions massiveJobsOptions, ILogger<RabbitMqQueueBrowser> logger)
            : this(new RabbitMqOptionsSource(rabbitMqOptions), massiveJobsOptions, logger)
        {
        }

        /// <summary>Follows reloaded options (<c>UseRabbitMq</c>'s registration).</summary>
        internal RabbitMqQueueBrowser(RabbitMqOptionsSource optionsSource, MassiveJobsOptions massiveJobsOptions, ILogger<RabbitMqQueueBrowser> logger)
            : base(optionsSource, massiveJobsOptions, logger)
        {
        }

        public async Task<long> GetReadyCountAsync(string queueName, CancellationToken cancellationToken = default)
        {
            var connection = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);

            var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (channel.ConfigureAwait(false))
            {
                var ok = await channel.QueueDeclarePassiveAsync(queueName, cancellationToken).ConfigureAwait(false);
                await channel.CloseAsync(cancellationToken).ConfigureAwait(false);
                return ok.MessageCount;
            }
        }

        public async Task BrowseAsync(string queueName, int maxCount, Func<IReadOnlyList<RawMessage>, Func<RawMessage, Task>, Task> handle,
            CancellationToken cancellationToken = default)
        {
            if (handle == null) throw new ArgumentNullException(nameof(handle));

            var connection = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);

            var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (channel.ConfigureAwait(false))
            {
                try
                {
                    var held = new List<RawMessage>();
                    while (held.Count < maxCount)
                    {
                        var result = await channel.BasicGetAsync(queueName, autoAck: false, cancellationToken).ConfigureAwait(false);
                        if (result == null) break;

                        held.Add(RabbitMqMessageConsumer.ToRawMessage(result.BasicProperties, result.Body, result.DeliveryTag));
                    }

                    var removed = new HashSet<ulong>();

                    await handle(held, async message =>
                    {
                        if (!removed.Add(message.DeliveryTag)) return;
                        await channel.BasicAckAsync(message.DeliveryTag, false, CancellationToken.None).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                }
                finally
                {
                    // Returns the kept messages to the queue. Not cancellable: they must not stay held.
                    try
                    {
                        if (channel.IsOpen) await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.BrowseChannelCloseFailed(Logger, ex, queueName);
                    }
                }
            }
        }

        public async Task<long> PurgeAsync(string queueName, CancellationToken cancellationToken = default)
        {
            var connection = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);

            var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (channel.ConfigureAwait(false))
            {
                var count = await channel.QueuePurgeAsync(queueName, cancellationToken).ConfigureAwait(false);
                await channel.CloseAsync(cancellationToken).ConfigureAwait(false);
                return count;
            }
        }
    }
}
