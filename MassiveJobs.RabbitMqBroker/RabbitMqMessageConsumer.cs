using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using RabbitMQ.Client;
using RabbitMQ.Client.Events;

using MassiveJobs.Core;

namespace MassiveJobs.RabbitMqBroker
{
    public sealed class RabbitMqMessageConsumer : RabbitMqMessageBroker, IMessageConsumer
    {
        private readonly ILoggerFactory _loggerFactory;

        public RabbitMqMessageConsumer(RabbitMqOptions rmqOptions,
            MassiveJobsOptions jobsOptions,
            ILoggerFactory loggerFactory,
            ILogger<RabbitMqMessageConsumer> consumerLogger)
            : this(new RabbitMqOptionsSource(rmqOptions), jobsOptions, loggerFactory, consumerLogger)
        {
        }

        /// <summary>Follows reloaded options (<c>UseRabbitMq</c>'s registration).</summary>
        internal RabbitMqMessageConsumer(RabbitMqOptionsSource optionsSource,
            MassiveJobsOptions jobsOptions,
            ILoggerFactory loggerFactory,
            ILogger<RabbitMqMessageConsumer> consumerLogger)
            : base(optionsSource, jobsOptions, consumerLogger)
        {
            _loggerFactory = loggerFactory;
        }

        public async Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            await GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<IMessageReceiver> CreateReceiverAsync(string queueName, ReceiverOptions options, CancellationToken cancellationToken = default)
        {
            var connection = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);

            var receiver = new MessageReceiver(queueName, _loggerFactory.CreateLogger<MessageReceiver>());
            try
            {
                await receiver.StartAsync(connection, options?.PrefetchCount ?? 0, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await receiver.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            return receiver;
        }

        internal static RawMessage ToRawMessage(IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body, ulong deliveryTag)
        {
            return new RawMessage
            {
                TypeTag = properties.Type,
                IsPersistent = properties.Persistent,
                Body = body.ToArray(), // the body's memory is only valid during the callback
                DeliveryTag = deliveryTag,
                Headers = properties.Headers != null ? new Dictionary<string, object?>(properties.Headers) : null
            };
        }

        private sealed class MessageReceiver : IMessageReceiver
        {
            private readonly string _queueName;
            private readonly ILogger<MessageReceiver> _logger;
            private readonly Channel<RawMessage> _messages = Channel.CreateUnbounded<RawMessage>(new UnboundedChannelOptions { SingleWriter = true });

            // Acks and nacks come from several worker tasks; one at a time on the channel.
            private readonly SemaphoreSlim _channelLock = new SemaphoreSlim(1, 1);

            // Set by StartAsync, before the receiver is returned.
            private IChannel? _channel;
            private AsyncEventingBasicConsumer? _consumer;
            private volatile bool _disposing;

            public MessageReceiver(string queueName, ILogger<MessageReceiver> logger)
            {
                _queueName = queueName;
                _logger = logger;
            }

            public ChannelReader<RawMessage> Messages => _messages.Reader;

            public async Task StartAsync(IConnection connection, ushort prefetchCount, CancellationToken cancellationToken)
            {
                _channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

                // C1: a closed channel used to go unnoticed and the worker stopped consuming silently. Now the
                // message stream fails and the worker re-creates its receiver.
                _channel.ChannelShutdownAsync += OnChannelShutdownAsync;

                await _channel.BasicQosAsync(0, prefetchCount, false, cancellationToken).ConfigureAwait(false);

                _consumer = new AsyncEventingBasicConsumer(_channel);
                _consumer.ReceivedAsync += OnReceivedAsync;

                // Raised when the broker cancels the consumer, e.g. RabbitMQ 4.4's consumer_timeout_response = notify_consumer
                // or a deleted queue. Also raised by our own cancel during disposal, which is ignored.
                _consumer.UnregisteredAsync += OnUnregisteredAsync;

                await _channel.BasicConsumeAsync(_queueName, false, _consumer, cancellationToken).ConfigureAwait(false);
            }

            private Task OnReceivedAsync(object sender, BasicDeliverEventArgs e)
            {
                _messages.Writer.TryWrite(ToRawMessage(e.BasicProperties, e.Body, e.DeliveryTag));
                return Task.CompletedTask;
            }

            private Task OnChannelShutdownAsync(object sender, ShutdownEventArgs e)
            {
                if (!_disposing)
                {
                    _messages.Writer.TryComplete(new ReceiverLostException(
                        $"RabbitMQ channel for {_queueName} was closed ({e.Initiator}: {e.ReplyCode} {e.ReplyText})", e.Exception));
                }

                return Task.CompletedTask;
            }

            private Task OnUnregisteredAsync(object sender, ConsumerEventArgs e)
            {
                if (!_disposing)
                {
                    _messages.Writer.TryComplete(new ReceiverLostException($"RabbitMQ consumer for {_queueName} was cancelled by the broker"));
                }

                return Task.CompletedTask;
            }

            public async Task AckAsync(ulong deliveryTag, bool multiple = false, CancellationToken cancellationToken = default)
            {
                await _channelLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await _channel!.BasicAckAsync(deliveryTag, multiple, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _channelLock.Release();
                }
            }

            public async Task RejectAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken = default)
            {
                await _channelLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await _channel!.BasicNackAsync(deliveryTag, false, requeue, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _channelLock.Release();
                }
            }

            public async ValueTask DisposeAsync()
            {
                if (_disposing) return;
                _disposing = true;

                _messages.Writer.TryComplete();

                var channel = _channel;
                if (channel == null) return;

                channel.ChannelShutdownAsync -= OnChannelShutdownAsync;

                if (_consumer != null)
                {
                    _consumer.ReceivedAsync -= OnReceivedAsync;
                    _consumer.UnregisteredAsync -= OnUnregisteredAsync;
                }

                try
                {
                    // Closing the channel returns every unacknowledged delivery to the queue.
                    if (channel.IsOpen) await channel.CloseAsync().ConfigureAwait(false);
                    await channel.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.ChannelCloseFailed(_logger, ex, _queueName);
                }
            }
        }
    }
}
