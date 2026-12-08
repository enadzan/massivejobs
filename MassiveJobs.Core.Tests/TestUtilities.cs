using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MassiveJobs.Core.Tests
{
    internal static class TestUtilities
    {
        /// <summary>
        /// Copies the settable properties: tests keep an options object to change before they build the app, and the app
        /// gets its own through the options pipeline (<c>AddMassiveJobs(o => o.CopyFrom(options))</c>).
        /// </summary>
        public static void CopyFrom(this MassiveJobsOptions target, MassiveJobsOptions source)
        {
            foreach (var property in typeof(MassiveJobsOptions).GetProperties())
            {
                if (property.CanWrite) property.SetValue(target, property.GetValue(source));
            }
        }

        /// <summary>What the hosted service does at start, without a host.</summary>
        public static void StartJobs(IServiceProvider services, bool startWorkers = true)
        {
            var mediator = MassiveJobsMediator.Initialize(services);
            if (startWorkers) mediator.StartJobWorkers();
        }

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
    /// Message publisher that fails publishes to one routing key, all of them or only delayed ones (retries are
    /// delayed: that simulates a broker error while rescheduling), and counts delayed messages. Pass a null routing key
    /// to only count.
    /// </summary>
    internal class FailingRoutePublisher : IMessagePublisher
    {
        private readonly IMessagePublisher _inner;
        private readonly string _failingRoutingKey;
        private readonly bool _failDelayedOnly;

        private readonly TimeProvider _timeProvider;

        public FailingRoutePublisher(IMessagePublisher inner, string failingRoutingKey, bool failDelayedOnly = false, TimeProvider timeProvider = null)
        {
            _timeProvider = timeProvider ?? TimeProvider.System;
            _inner = inner;
            _failingRoutingKey = failingRoutingKey;
            _failDelayedOnly = failDelayedOnly;
        }

        public int DelayedPublishCount;

        /// <summary>How many more publishes fail; then they succeed.</summary>
        public int FailuresLeft = int.MaxValue;

        /// <summary>If set, only publishes of messages with this type tag fail.</summary>
        public string FailingTypeTag;

        public async Task PublishAsync(string routingKey, IReadOnlyList<RawMessage> messages, CancellationToken cancellationToken = default)
        {
            var delayed = 0;
            foreach (var message in messages)
            {
                if (message.DeliverAtUtc > _timeProvider.GetUtcNow().UtcDateTime) delayed++;
            }

            var tagMatches = FailingTypeTag == null || messages.Any(m => m.TypeTag == FailingTypeTag);

            if (routingKey == _failingRoutingKey && (!_failDelayedOnly || delayed > 0) && tagMatches && Interlocked.Decrement(ref FailuresLeft) >= 0)
            {
                throw new InvalidOperationException($"Simulated publish failure to {routingKey}");
            }

            await _inner.PublishAsync(routingKey, messages, cancellationToken);

            // Counted once published: a test that waits for the count then advances the clock, and the delayed message's
            // timer must exist by then (a timer created after the advance waits for the next one)
            Interlocked.Add(ref DelayedPublishCount, delayed);
        }

        public void Dispose() => _inner.Dispose();
    }
}
