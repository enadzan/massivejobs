using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using Microsoft.Extensions.DependencyInjection;

using MassiveJobs.Core.Memory;

namespace MassiveJobs.Core.Tests
{
    internal static class TestUtilities
    {
        /// <summary>
        /// Polls until the condition holds or the timeout elapses. Use for "eventually" assertions:
        /// worst-case pipeline latency (250 ms scheduler check + 100 ms receiver poll + thread wake-ups)
        /// is larger than fixed sleeps allow for.
        /// </summary>
        public static void WaitFor(Func<bool> condition, int timeoutMs)
        {
            var stopwatch = Stopwatch.StartNew();
            while (!condition() && stopwatch.ElapsedMilliseconds < timeoutMs)
            {
                Thread.Sleep(20);
            }
        }
    }

    internal class Counter
    {
        public int Value;
    }

    /// <summary>
    /// Wraps the in-memory consumer so that receivers acknowledge like RabbitMQ does:
    /// <see cref="IMessageReceiver.AckBatchMessageProcessed"/> is a no-op and
    /// <see cref="IMessageReceiver.AckBatchProcessed"/> acknowledges every delivered message up to the given tag.
    /// The plain in-memory receiver acknowledges each message as it completes, which hides batch-level bugs.
    /// </summary>
    internal class BatchAckInMemoryConsumer : IMessageConsumer
    {
        private readonly InMemoryMessageConsumer _inner;

        public event MessageConsumerDisconnected Disconnected
        {
            add => _inner.Disconnected += value;
            remove => _inner.Disconnected -= value;
        }

        public BatchAckInMemoryConsumer(InMemoryMessageConsumer inner)
        {
            _inner = inner;
        }

        public void Connect() => _inner.Connect();

        public IMessageReceiver CreateReceiver(string queueName) => new Receiver(_inner.CreateReceiver(queueName));

        public void Dispose() => _inner.Dispose();

        private class Receiver : IMessageReceiver
        {
            private readonly IMessageReceiver _inner;
            private readonly SortedSet<ulong> _unacked = new SortedSet<ulong>();

            public event MessageReceivedHandler MessageReceived;

            public Receiver(IMessageReceiver inner)
            {
                _inner = inner;
                _inner.MessageReceived += (_, message) =>
                {
                    lock (_unacked) _unacked.Add(message.DeliveryTag);
                    MessageReceived?.Invoke(this, message);
                };
            }

            public void Start() => _inner.Start();

            public void AckBatchProcessed(ulong lastDeliveryTag)
            {
                List<ulong> tags;
                lock (_unacked)
                {
                    tags = _unacked.Where(t => t <= lastDeliveryTag).ToList();
                    foreach (var tag in tags) _unacked.Remove(tag);
                }

                foreach (var tag in tags) _inner.AckMessageProcessed(null, tag);
            }

            public void AckBatchMessageProcessed(IServiceScope scope, ulong deliveryTag)
            {
            }

            public void AckMessageProcessed(IServiceScope scope, ulong deliveryTag)
            {
                lock (_unacked) _unacked.Remove(deliveryTag);
                _inner.AckMessageProcessed(scope, deliveryTag);
            }

            public IBrokerTransaction BeginTransaction(IServiceScope scope) => null;

            public void Dispose() => _inner.Dispose();
        }
    }

    /// <summary>
    /// Message publisher that fails every publish to one routing key, e.g. to simulate a broker error while rescheduling.
    /// </summary>
    internal class FailingRoutePublisher : IMessagePublisher
    {
        private readonly IMessagePublisher _inner;
        private readonly string _failingRoutingKey;

        public FailingRoutePublisher(IMessagePublisher inner, string failingRoutingKey)
        {
            _inner = inner;
            _failingRoutingKey = failingRoutingKey;
        }

        public void Publish(string routingKey, IEnumerable<RawMessage> messages, TimeSpan timeout)
        {
            if (routingKey == _failingRoutingKey) throw new InvalidOperationException($"Simulated publish failure to {routingKey}");
            _inner.Publish(routingKey, messages, timeout);
        }

        public void Dispose() => _inner.Dispose();
    }
}
