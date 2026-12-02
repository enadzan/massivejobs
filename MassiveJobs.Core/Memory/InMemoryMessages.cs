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
    public class InMemoryMessages : IDisposable
    {
        private readonly Dictionary<string, InMemoryQueue> _queues = new Dictionary<string, InMemoryQueue>();
        private readonly CancellationTokenSource _disposedSource = new CancellationTokenSource();

        private ulong _lastDeliveryTag;

        internal void EnsureQueues(MassiveJobsSettings settings)
        {
            lock (_queues)
            {
                for (var i = 0; i < settings.ImmediateWorkersCount; i++)
                {
                    EnsureQueue(string.Format(settings.ImmediateQueueNameTemplate, i));
                }

                for (var i = 0; i < settings.ScheduledWorkersCount; i++)
                {
                    EnsureQueue(string.Format(settings.ScheduledQueueNameTemplate, i));
                }

                for (var i = 0; i < settings.PeriodicWorkersCount; i++)
                {
                    EnsureQueue(string.Format(settings.PeriodicQueueNameTemplate, i));
                }

                for (var i = 0; i < settings.LongRunningWorkersCount; i++)
                {
                    EnsureQueue(string.Format(settings.LongRunningQueueNameTemplate, i));
                }

                EnsureQueue(settings.ErrorQueueName);
                EnsureQueue(settings.FailedQueueName);
            }
        }

        /// <summary>
        /// Adds a copy of <paramref name="rawMessage"/> to a queue.
        /// </summary>
        public void EnqueueMessage(string routingKey, RawMessage rawMessage, int maxQueueLength)
        {
            lock (_queues)
            {
                var queue = GetQueue(routingKey);
                if (maxQueueLength > 0 && queue.Ready.Count >= maxQueueLength) throw new InvalidOperationException($"Queue {routingKey} is full!");

                var copy = new RawMessage
                {
                    TypeTag = rawMessage.TypeTag,
                    Body = rawMessage.Body,
                    IsPersistent = rawMessage.IsPersistent,
                    Headers = rawMessage.Headers != null ? new Dictionary<string, object>(rawMessage.Headers) : null,
                    DeliveryTag = ++_lastDeliveryTag
                };

                queue.Ready.Add(copy.DeliveryTag, copy);
                queue.Signal();
            }
        }

        /// <summary>
        /// Adds copies of the messages to a queue after <paramref name="delay"/>. Until then they count as messages
        /// of that queue in <see cref="GetCount(string)"/>.
        /// </summary>
        internal void EnqueueDelayed(string routingKey, IReadOnlyList<RawMessage> messages, TimeSpan delay, int maxQueueLength)
        {
            lock (_queues)
            {
                GetQueue(routingKey).Delayed += messages.Count;
            }

            Task.Delay(delay, _disposedSource.Token).ContinueWith(t =>
            {
                if (t.IsCanceled) return;

                lock (_queues)
                {
                    if (!_queues.TryGetValue(routingKey, out var queue)) return;
                    queue.Delayed -= messages.Count;

                    foreach (var message in messages)
                    {
                        EnqueueMessage(routingKey, message, maxQueueLength);
                    }
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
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

                while (batch.Count < maxCount && queue.Ready.Count > 0)
                {
                    var kvp = queue.Ready.First();
                    queue.Ready.Remove(kvp.Key);
                    queue.Unacknowledged.Add(kvp.Key, kvp.Value);
                    batch.Add(kvp.Value);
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

        internal void Ack(string queueName, ulong deliveryTag)
        {
            lock (_queues)
            {
                if (_queues.TryGetValue(queueName, out var queue)) queue.Unacknowledged.Remove(deliveryTag);
            }
        }

        internal void Requeue(string queueName, IEnumerable<ulong> deliveryTags)
        {
            lock (_queues)
            {
                if (!_queues.TryGetValue(queueName, out var queue)) return;

                foreach (var tag in deliveryTags)
                {
                    if (queue.Unacknowledged.TryGetValue(tag, out var message))
                    {
                        queue.Unacknowledged.Remove(tag);
                        queue.Ready.Add(tag, message);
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
            private TaskCompletionSource<bool> _signal = NewSignal();

            // Ordered by delivery tag, so requeued messages go back to their original position.
            public SortedDictionary<ulong, RawMessage> Ready { get; } = new SortedDictionary<ulong, RawMessage>();

            public Dictionary<ulong, RawMessage> Unacknowledged { get; } = new Dictionary<ulong, RawMessage>();

            public int Delayed { get; set; }

            public int Count => Ready.Count + Unacknowledged.Count + Delayed;

            public Task NextSignal => _signal.Task;

            public void Signal()
            {
                var signal = _signal;
                _signal = NewSignal();
                signal.TrySetResult(true);
            }

            private static TaskCompletionSource<bool> NewSignal()
                => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
