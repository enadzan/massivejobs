using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace MassiveJobs.Core
{
    /// <summary>
    /// A message as the broker carries it: the serialized job plus the args type tag.
    /// </summary>
    public class RawMessage
    {
        public string TypeTag;
        public byte[] Body;
        public bool IsPersistent;

        /// <summary>
        /// Broker-assigned tag of a received message, used to acknowledge it. Unused when publishing.
        /// </summary>
        public ulong DeliveryTag;

        /// <summary>
        /// Optional broker message headers. Null when there are none.
        /// </summary>
        public IDictionary<string, object> Headers;
    }

    /// <summary>
    /// Publishes messages to the broker. Implementations are singletons and must be thread-safe.
    /// </summary>
    public interface IMessagePublisher : IDisposable
    {
        /// <summary>
        /// Publishes messages to the queue identified by <paramref name="routingKey"/>. Completes when the broker
        /// has accepted (confirmed) all of them, and throws if it didn't.
        /// </summary>
        Task PublishAsync(string routingKey, IReadOnlyList<RawMessage> messages, CancellationToken cancellationToken = default);

        /// <summary>
        /// Publishes messages that the broker holds and then delivers to <paramref name="routingKey"/> after about
        /// <paramref name="delay"/>. Delivery can be <b>earlier</b> than the delay (RabbitMQ uses fixed delay tiers),
        /// never much later, so consumers must check whether a delivered message is due.
        /// </summary>
        Task PublishDelayedAsync(string routingKey, IReadOnlyList<RawMessage> messages, TimeSpan delay, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Creates receivers for queues. Implementations are singletons and must be thread-safe.
    /// </summary>
    public interface IMessageConsumer : IDisposable
    {
        /// <summary>
        /// Connects to the broker (if not connected) and declares the topology.
        /// </summary>
        Task ConnectAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Starts consuming a queue. The returned receiver is already delivering messages.
        /// </summary>
        Task<IMessageReceiver> CreateReceiverAsync(string queueName, ReceiverOptions options, CancellationToken cancellationToken = default);
    }

    public class ReceiverOptions
    {
        /// <summary>
        /// Maximum number of unacknowledged messages the broker delivers to this receiver.
        /// Null uses the broker's default setting; 0 means unlimited.
        /// </summary>
        public ushort? PrefetchCount { get; set; }
    }

    /// <summary>
    /// Consumes one queue. Each received message must be acknowledged or rejected exactly once.
    /// Messages that are neither when the receiver is disposed are redelivered.
    /// </summary>
    public interface IMessageReceiver : IAsyncDisposable
    {
        /// <summary>
        /// Received messages. The channel completes normally when the receiver is disposed, and completes with an
        /// exception when the receiver is lost (connection or channel closed, consumer cancelled by the broker).
        /// The worker then disposes the receiver and creates a new one.
        /// </summary>
        ChannelReader<RawMessage> Messages { get; }

        Task AckAsync(ulong deliveryTag, CancellationToken cancellationToken = default);

        Task RejectAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Thrown through <see cref="IMessageReceiver.Messages"/> when a receiver stops delivering.
    /// </summary>
    public class ReceiverLostException : Exception
    {
        public ReceiverLostException(string message, Exception innerException = null)
            : base(message, innerException)
        {
        }
    }
}
