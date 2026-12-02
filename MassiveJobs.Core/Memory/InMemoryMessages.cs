using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MassiveJobs.Core.Memory
{
    /// <summary>
    /// The queues of the in-memory broker. Single process only; used by tests and simple apps.
    /// </summary>
    public sealed class InMemoryMessages : IDisposable
    {
        private readonly Dictionary<string, InMemoryQueue> _queues = new Dictionary<string, InMemoryQueue>();
        private readonly CancellationTokenSource _disposedSource = new CancellationTokenSource();
        private readonly TimeProvider _timeProvider;

        // Like RabbitMQ: a message keeps its place in the queue when it's requeued, but each delivery gets a new tag. A
        // redelivered message must not reuse its old tag: a receiver's multiple ack would cover it before it was read.
        private ulong _lastPosition;
        private ulong _lastDeliveryTag;

        /// <param name="timeProvider">The clock of the delayed deliveries; the system clock if null. Tests pass a fake one.</param>
        public InMemoryMessages(TimeProvider? timeProvider = null)
        {
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        internal void EnsureQueues(MassiveJobsOptions options)
        {
            lock (_queues)
            {
                for (var i = 0; i < options.ImmediateWorkersCount; i++)
                {
                    EnsureQueue(string.Format(options.ImmediateQueueNameTemplate, i));
                }

                EnsureQueue(options.PeriodicQueueName);

                for (var i = 0; i < options.LongRunningWorkersCount; i++)
                {
                    EnsureQueue(string.Format(options.LongRunningQueueNameTemplate, i));
                }

                EnsureQueue(options.FailedQueueName);
            }
        }

        /// <summary>
        /// Adds a copy of <paramref name="rawMessage"/> to a queue: at once, or at its <see cref="RawMessage.DeliverAtUtc"/>.
        /// A delayed message counts as a message of the queue in <see cref="GetCount(string)"/> and toward its length limit.
        /// </summary>
        public void EnqueueMessage(string routingKey, RawMessage rawMessage, int maxQueueLength)
        {
            lock (_queues)
            {
                var queue = GetQueue(routingKey);
                if (maxQueueLength > 0 && queue.Ready.Count + queue.Delayed >= maxQueueLength) throw new InvalidOperationException($"Queue {routingKey} is full!");

                var delay = rawMessage.DeliverAtUtc.HasValue ? rawMessage.DeliverAtUtc.Value - _timeProvider.UtcNow() : TimeSpan.Zero;
                if (delay > TimeSpan.Zero)
                {
                    queue.Delayed++;
                    var delayed = new RawMessage
                    {
                        TypeTag = rawMessage.TypeTag,
                        Body = rawMessage.Body,
                        IsPersistent = rawMessage.IsPersistent,
                        Headers = rawMessage.Headers != null ? new Dictionary<string, object?>(rawMessage.Headers) : null
                    };

                    _ = DeliverLaterAsync(routingKey, delayed, delay);
                    return;
                }

                AddReady(queue, rawMessage);
            }
        }

        private async Task DeliverLaterAsync(string routingKey, RawMessage message, TimeSpan delay)
        {
            try
            {
                // Task.Delay takes at most about 24 days at once
                var maxStep = TimeSpan.FromDays(1);
                while (delay > TimeSpan.Zero)
                {
                    var step = delay < maxStep ? delay : maxStep;
                    await _timeProvider.DelayAsync(step, _disposedSource.Token).ConfigureAwait(false);
                    delay -= step;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }

            lock (_queues)
            {
                if (!_queues.TryGetValue(routingKey, out var queue)) return;
                queue.Delayed--;
                AddReady(queue, message);
            }
        }

        // Called with the lock held.
        private void AddReady(InMemoryQueue queue, RawMessage rawMessage)
        {
            var copy = new RawMessage
            {
                TypeTag = rawMessage.TypeTag,
                Body = rawMessage.Body,
                IsPersistent = rawMessage.IsPersistent,
                Headers = rawMessage.Headers != null ? new Dictionary<string, object?>(rawMessage.Headers) : null,
            };

            queue.Ready.Add(++_lastPosition, copy);
            queue.Signal();
        }

        /// <summary>
        /// Ready, unacknowledged and delayed messages of a queue.
        /// </summary>
        public int GetCount(string queueName)
        {
            lock (_queues)
            {
                return GetQueue(queueName).Count;
            }
        }

        internal int GetReadyCount(string queueName)
        {
            lock (_queues)
            {
                return GetQueue(queueName).Ready.Count;
            }
        }

        internal int PurgeReady(string queueName)
        {
            lock (_queues)
            {
                var queue = GetQueue(queueName);
                var count = queue.Ready.Count;
                queue.Ready.Clear();
                return count;
            }
        }

        /// <summary>
        /// Messages of a queue that wait for their delivery time.
        /// </summary>
        internal int GetDelayedCount(string queueName)
        {
            lock (_queues)
            {
                return GetQueue(queueName).Delayed;
            }
        }

        /// <summary>
        /// Ready, unacknowledged and delayed messages of all queues.
        /// </summary>
        public int GetCount()
        {
            lock (_queues)
            {
                return _queues.Values.Sum(q => q.Count);
            }
        }

        internal List<RawMessage> Take(string queueName, int maxCount)
        {
            var batch = new List<RawMessage>();

            lock (_queues)
            {
                var queue = GetQueue(queueName);

                // The first messages in one pass (First() in a loop would walk the tree, and allocate, for each one).
                var taken = new List<KeyValuePair<ulong, RawMessage>>(Math.Min(maxCount, queue.Ready.Count));
                foreach (var ready in queue.Ready)
                {
                    if (taken.Count >= maxCount) break;
                    taken.Add(ready);
                }

                foreach (var kvp in taken)
                {
                    queue.Ready.Remove(kvp.Key);

                    var delivery = new RawMessage
                    {
                        TypeTag = kvp.Value.TypeTag,
                        Body = kvp.Value.Body,
                        IsPersistent = kvp.Value.IsPersistent,
                        Headers = kvp.Value.Headers,
                        DeliveryTag = ++_lastDeliveryTag
                    };

                    queue.Unacknowledged.Add(delivery.DeliveryTag, (kvp.Key, kvp.Value));
                    batch.Add(delivery);
                }
            }

            return batch;
        }

        /// <summary>
        /// Completes when the queue may have ready messages.
        /// </summary>
        internal Task WaitForMessagesAsync(string queueName)
        {
            lock (_queues)
            {
                var queue = GetQueue(queueName);
                return queue.Ready.Count > 0 ? Task.CompletedTask : queue.NextSignal;
            }
        }

        internal void Ack(string queueName, IEnumerable<ulong> deliveryTags)
        {
            lock (_queues)
            {
                if (!_queues.TryGetValue(queueName, out var queue)) return;
                foreach (var tag in deliveryTags) queue.Unacknowledged.Remove(tag);
            }
        }

        internal void Requeue(string queueName, IEnumerable<ulong> deliveryTags)
        {
            lock (_queues)
            {
                if (!_queues.TryGetValue(queueName, out var queue)) return;

                foreach (var tag in deliveryTags)
                {
                    if (queue.Unacknowledged.TryGetValue(tag, out var unacknowledged))
                    {
                        queue.Unacknowledged.Remove(tag);
                        queue.Ready.Add(unacknowledged.Position, unacknowledged.Message);
                    }
                }

                queue.Signal();
            }
        }

        internal void EnsureQueueExists(string queueName)
        {
            lock (_queues)
            {
                GetQueue(queueName);
            }
        }

        private InMemoryQueue GetQueue(string queueName)
        {
            if (!_queues.TryGetValue(queueName, out var queue)) throw new InvalidOperationException($"Unknown queue ({queueName})");
            return queue;
        }

        private void EnsureQueue(string queueName)
        {
            if (!_queues.ContainsKey(queueName))
            {
                _queues.Add(queueName, new InMemoryQueue());
            }
        }

        public void Dispose()
        {
            _disposedSource.Cancel();

            lock (_queues)
            {
                foreach (var queue in _queues.Values)
                {
                    queue.Signal();
                }

                _queues.Clear();
            }
        }

        private class InMemoryQueue
        {
            // Created when a receiver waits, so that enqueueing doesn't allocate one per message.
            private TaskCompletionSource<bool>? _signal;

            // By position in the queue, so requeued messages go back to their original position.
            public SortedDictionary<ulong, RawMessage> Ready { get; } = new SortedDictionary<ulong, RawMessage>();

            // By delivery tag.
            public Dictionary<ulong, (ulong Position, RawMessage Message)> Unacknowledged { get; } = new Dictionary<ulong, (ulong, RawMessage)>();

            public int Delayed { get; set; }

            public int Count => Ready.Count + Unacknowledged.Count + Delayed;

#pragma warning disable VSTHRD003 // a TaskCompletionSource's task, completed by Signal (continuations run asynchronously)
            public Task NextSignal => (_signal ??= NewSignal()).Task;
#pragma warning restore VSTHRD003

            public void Signal()
            {
                var signal = _signal;
                _signal = null;
                signal?.TrySetResult(true);
            }

            private static TaskCompletionSource<bool> NewSignal()
                => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
