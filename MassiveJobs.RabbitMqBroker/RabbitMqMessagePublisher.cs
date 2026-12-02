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
    public class RabbitMqMessagePublisher : RabbitMqMessageBroker, IMessagePublisher
    {
        private const int MaxPooledChannels = 4;

        private static readonly CreateChannelOptions ConfirmedChannelOptions =
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);

        private readonly ConcurrentBag<IChannel> _channels = new ConcurrentBag<IChannel>();

        public RabbitMqMessagePublisher(RabbitMqSettings rmqSettings, MassiveJobsSettings jobsSettings, ILogger<RabbitMqMessagePublisher> logger)
            : base(rmqSettings, jobsSettings, logger)
        {
        }

        public Task PublishAsync(string routingKey, IReadOnlyList<RawMessage> messages, CancellationToken cancellationToken = default)
        {
            return PublishAsync(ExchangeName, routingKey, messages, cancellationToken);
        }

        public Task PublishDelayedAsync(string routingKey, IReadOnlyList<RawMessage> messages, TimeSpan delay, CancellationToken cancellationToken = default)
        {
            // Published to the tier's exchange with the destination queue as routing key; dead-lettered back to the
            // main exchange with that key when the tier's TTL expires.
            var tier = DelayTiers.Choose(delay);
            return PublishAsync(tier.GetName(MassiveJobsSettings.NamePrefix), routingKey, messages, cancellationToken);
        }

        private async Task PublishAsync(string exchange, string routingKey, IReadOnlyList<RawMessage> messages, CancellationToken cancellationToken)
        {
            if (messages.Count == 0) return;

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
                            Headers = msg.Headers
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
                    Logger.LogWarning(ex, "Publishing to {Exchange}/{RoutingKey} failed on a closed channel; retrying on a new channel", exchange, routingKey);
                    await DisposeChannelAsync(channel).ConfigureAwait(false);
                }
                catch
                {
                    ReturnChannel(channel);
                    throw;
                }
            }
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
                Logger.LogDebug(ex, "Failed disposing a publisher channel");
            }
        }

        protected override async Task OnDisposingAsync()
        {
            while (_channels.TryTake(out var channel))
            {
                await DisposeChannelAsync(channel).ConfigureAwait(false);
            }
        }
    }
}
