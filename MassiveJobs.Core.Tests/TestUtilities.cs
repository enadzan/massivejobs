using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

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
    /// Message publisher that fails every publish to one routing key (e.g. to simulate a broker error while
    /// rescheduling) and counts delayed publishes. Pass a null routing key to only count.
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

        public int DelayedPublishCount;

        public Task PublishAsync(string routingKey, IReadOnlyList<RawMessage> messages, CancellationToken cancellationToken = default)
        {
            if (routingKey == _failingRoutingKey) throw new InvalidOperationException($"Simulated publish failure to {routingKey}");
            return _inner.PublishAsync(routingKey, messages, cancellationToken);
        }

        public Task PublishDelayedAsync(string routingKey, IReadOnlyList<RawMessage> messages, TimeSpan delay, CancellationToken cancellationToken = default)
        {
            if (routingKey == _failingRoutingKey) throw new InvalidOperationException($"Simulated publish failure to {routingKey}");
            Interlocked.Add(ref DelayedPublishCount, messages.Count);
            return _inner.PublishDelayedAsync(routingKey, messages, delay, cancellationToken);
        }

        public void Dispose() => _inner.Dispose();
    }
}
