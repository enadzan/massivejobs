using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using RabbitMQ.Client;

using MassiveJobs.Core;

namespace MassiveJobs.RabbitMqBroker
{
    public sealed class RabbitMqMessagePublisher : RabbitMqMessageBroker, IMessagePublisher
    {
        private const int MaxPooledChannels = 4;

        private static readonly CreateChannelOptions ConfirmedChannelOptions =
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);

        private readonly ConcurrentBag<IChannel> _channels = new ConcurrentBag<IChannel>();

        public RabbitMqMessagePublisher(RabbitMqOptions rmqOptions, MassiveJobsOptions jobsOptions, ILogger<RabbitMqMessagePublisher> logger)
            : this(new RabbitMqOptionsSource(rmqOptions), jobsOptions, logger)
        {
        }

        /// <summary>Follows reloaded options (<c>UseRabbitMq</c>'s registration).</summary>
        internal RabbitMqMessagePublisher(RabbitMqOptionsSource optionsSource, MassiveJobsOptions jobsOptions, ILogger<RabbitMqMessagePublisher> logger)
            : base(optionsSource, jobsOptions, logger)
        {
        }

        /// <summary>
        /// Header with the time (Unix milliseconds) at which a quorum queue makes a message available (RabbitMQ 4.4+).
        /// </summary>
        public const string DeliveryTimeHeader = "x-opt-delivery-time";

        public async Task PublishAsync(string routingKey, IReadOnlyList<RawMessage> messages, CancellationToken cancellationToken = default)
        {
            if (messages.Count == 0) return;

            var exchange = ExchangeName;

            for (var attempt = 1; ; attempt++)
            {
                var channel = await RentChannelAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var confirms = new List<Task>(messages.Count);

                    foreach (var msg in messages)
                    {
                        var properties = new BasicProperties
                        {
                            Type = msg.TypeTag,
                            Persistent = msg.IsPersistent,
                            Headers = GetHeaders(msg)
                        };

                        // With confirmation tracking each task completes when the broker confirms the message, and fails
                        // if the broker rejects it or (mandatory) can't route it.
                        confirms.Add(channel.BasicPublishAsync(exchange, routingKey, true, properties, msg.Body, cancellationToken).AsTask());
                    }

                    await Task.WhenAll(confirms).ConfigureAwait(false);

                    ReturnChannel(channel);
                    return;
                }
                catch (Exception ex) when (!channel.IsOpen && attempt == 1 && !cancellationToken.IsCancellationRequested)
                {
                    // C4: the channel was closed (by the broker after an error, or with the connection). It's discarded,
                    // never pooled again, and the publish is retried once on a fresh channel. Messages confirmed before
                    // the close may be published twice; delivery is at-least-once anyway.
                    Log.PublishRetrying(Logger, ex, exchange, routingKey);
                    await DisposeChannelAsync(channel).ConfigureAwait(false);
                }
                catch
                {
                    ReturnChannel(channel);
                    throw;
                }
            }
        }

        private static IDictionary<string, object?>? GetHeaders(RawMessage message)
        {
            if (!message.DeliverAtUtc.HasValue) return message.Headers;

            // A copy: the caller's dictionary isn't changed.
            var headers = message.Headers != null ? new Dictionary<string, object?>(message.Headers) : new Dictionary<string, object?>();

            var deliverAt = message.DeliverAtUtc.Value;
            if (deliverAt.Kind != DateTimeKind.Utc) deliverAt = DateTime.SpecifyKind(deliverAt, DateTimeKind.Utc);

            headers[DeliveryTimeHeader] = new DateTimeOffset(deliverAt).ToUnixTimeMilliseconds();
            return headers;
        }

        private async Task<IChannel> RentChannelAsync(CancellationToken cancellationToken)
        {
            while (_channels.TryTake(out var pooled))
            {
                if (pooled.IsOpen) return pooled;
                await DisposeChannelAsync(pooled).ConfigureAwait(false);
            }

            var connection = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);
            return await connection.CreateChannelAsync(ConfirmedChannelOptions, cancellationToken).ConfigureAwait(false);
        }

        private void ReturnChannel(IChannel channel)
        {
            if (channel.IsOpen && _channels.Count < MaxPooledChannels)
            {
                _channels.Add(channel);
                return;
            }

            _ = DisposeChannelAsync(channel);
        }

        private async Task DisposeChannelAsync(IChannel channel)
        {
            try
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.PublisherChannelDisposeFailed(Logger, ex);
            }
        }

        private protected override async Task OnDisposingAsync()
        {
            while (_channels.TryTake(out var channel))
            {
                await DisposeChannelAsync(channel).ConfigureAwait(false);
            }
        }
    }
}
