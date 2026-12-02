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
    public sealed class RawMessage
    {
        /// <summary>The job's tag (on RabbitMQ the message type). Null in a message that some other publisher sent.</summary>
        public string? TypeTag;
        public byte[] Body = Array.Empty<byte>();
        public bool IsPersistent;

        /// <summary>
        /// When the broker should make the message available to consumers. Null (or a past time) delivers it at once.
        /// Used when publishing; on RabbitMQ it's the quorum queues' <c>x-opt-delivery-time</c>.
        /// </summary>
        public DateTime? DeliverAtUtc;

        /// <summary>
        /// Broker-assigned tag of a received message, used to acknowledge it. Unused when publishing.
        /// </summary>
        public ulong DeliveryTag;

        /// <summary>
        /// Optional broker message headers. Null when there are none.
        /// </summary>
        public IDictionary<string, object?>? Headers;
    }

    internal static class RawMessageExtensions
    {
        /// <summary>A header's text: RabbitMQ delivers text headers as UTF-8 bytes.</summary>
        public static string? GetHeaderString(this RawMessage message, string name)
        {
            if (message.Headers == null || !message.Headers.TryGetValue(name, out var value)) return null;

            switch (value)
            {
                case string s:
                    return s;
                case byte[] bytes:
                    return System.Text.Encoding.UTF8.GetString(bytes);
                default:
                    return value?.ToString();
            }
        }
    }

    /// <summary>
    /// Publishes messages to the broker. Implementations are singletons and must be thread-safe.
    /// </summary>
    public interface IMessagePublisher : IDisposable
    {
        /// <summary>
        /// Publishes messages to the queue identified by <paramref name="routingKey"/>. Completes when the broker
        /// has accepted (confirmed) all of them, and throws if it didn't. A message with
        /// <see cref="RawMessage.DeliverAtUtc"/> in the future is stored at once and delivered at that time.
        /// </summary>
        Task PublishAsync(string routingKey, IReadOnlyList<RawMessage> messages, CancellationToken cancellationToken = default);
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

    /// <summary>
    /// Direct access to the messages of a queue, for tools such as <see cref="IFailedJobs"/>. Each broker implements it.
    /// Implementations are singletons and must be thread-safe.
    /// </summary>
    public interface IQueueBrowser
    {
        /// <summary>
        /// The messages ready in the queue: not delayed, and not held by a consumer. Approximate: on RabbitMQ, messages
        /// a browse has just returned are counted a moment later.
        /// </summary>
        Task<long> GetReadyCountAsync(string queueName, CancellationToken cancellationToken = default);

        /// <summary>
        /// Takes messages from the head of the queue until it has <paramref name="maxCount"/> or the queue has no more
        /// ready, holding them; then calls <paramref name="handle"/> with them, and a function that removes one of them
        /// from the queue at once. The others go back to the queue, to their places, when the browse ends. Nobody else
        /// gets the held messages meanwhile, and a message published while <paramref name="handle"/> runs (e.g. a
        /// requeued job that failed again) isn't in this browse.
        /// </summary>
        Task BrowseAsync(string queueName, int maxCount, Func<IReadOnlyList<RawMessage>, Func<RawMessage, Task>, Task> handle,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Removes every ready message of the queue. Returns how many.
        /// </summary>
        Task<long> PurgeAsync(string queueName, CancellationToken cancellationToken = default);
    }

    public sealed class ReceiverOptions
    {
        /// <summary>
        /// Maximum number of unacknowledged messages the broker delivers to this receiver. 0 means unlimited.
        /// </summary>
        public ushort PrefetchCount { get; set; }
    }

    /// <summary>
    /// Consumes one queue. Each received message must be acknowledged or rejected exactly once.
    /// Messages that are neither when the receiver is disposed are redelivered.
    /// </summary>
    public interface IMessageReceiver : IAsyncDisposable
    {
        /// <summary>
        /// Received messages, in delivery tag order. The channel completes normally when the receiver is disposed, and
        /// completes with an exception when the receiver is lost (connection or channel closed, consumer cancelled by
        /// the broker). The worker then disposes the receiver and creates a new one.
        /// </summary>
        ChannelReader<RawMessage> Messages { get; }

        /// <summary>
        /// Acknowledges one message, or with <paramref name="multiple"/> every unsettled message of this receiver up to
        /// and including <paramref name="deliveryTag"/>.
        /// </summary>
        Task AckAsync(ulong deliveryTag, bool multiple = false, CancellationToken cancellationToken = default);

        Task RejectAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Thrown through <see cref="IMessageReceiver.Messages"/> when a receiver stops delivering.
    /// </summary>
    public sealed class ReceiverLostException : Exception
    {
        public ReceiverLostException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }
    }
}
