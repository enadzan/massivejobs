using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core.Memory
{
    public sealed class InMemoryMessagePublisher : IMessagePublisher
    {
        private readonly MassiveJobsOptions _options;
        private readonly InMemoryMessages _messages;

        public InMemoryMessagePublisher(MassiveJobsOptions options, InMemoryMessages messages)
        {
            _messages = messages;
            _messages.EnsureQueues(options);

            _options = options;
        }

        public Task PublishAsync(string routingKey, IReadOnlyList<RawMessage> messages, CancellationToken cancellationToken = default)
        {
            foreach (var msg in messages)
            {
                _messages.EnqueueMessage(routingKey, msg, _options.MaxQueueLength);
            }

            return Task.CompletedTask;
        }

        public int GetJobCount(string queueName)
        {
            return _messages.GetCount(queueName);
        }

        public void Dispose()
        {
        }
    }

    public sealed class InMemoryMessageConsumer : IMessageConsumer
    {
        private readonly InMemoryMessages _messages;
        private readonly ILoggerFactory _loggerFactory;

        public InMemoryMessageConsumer(MassiveJobsOptions options, InMemoryMessages messages, ILoggerFactory loggerFactory)
        {
            _messages = messages;
            _messages.EnsureQueues(options);

            _loggerFactory = loggerFactory;
        }

        public void Dispose()
        {
        }

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IMessageReceiver> CreateReceiverAsync(string queueName, ReceiverOptions options, CancellationToken cancellationToken = default)
        {
            _messages.EnsureQueueExists(queueName);

            IMessageReceiver receiver = new InMemoryMessageReceiver(_messages, queueName, options?.PrefetchCount ?? 0,
                _loggerFactory.CreateLogger<InMemoryMessageReceiver>());

            return Task.FromResult(receiver);
        }
    }

    public sealed class InMemoryQueueBrowser : IQueueBrowser
    {
        private readonly InMemoryMessages _messages;

        public InMemoryQueueBrowser(MassiveJobsOptions options, InMemoryMessages messages)
        {
            _messages = messages;
            _messages.EnsureQueues(options);
        }

        public Task<long> GetReadyCountAsync(string queueName, CancellationToken cancellationToken = default)
            => Task.FromResult((long)_messages.GetReadyCount(queueName));

        public async Task BrowseAsync(string queueName, int maxCount, Func<IReadOnlyList<RawMessage>, Func<RawMessage, Task>, Task> handle,
            CancellationToken cancellationToken = default)
        {
            if (handle == null) throw new ArgumentNullException(nameof(handle));

            var held = _messages.Take(queueName, maxCount);
            var removed = new HashSet<ulong>();

            try
            {
                await handle(held, message =>
                {
                    if (removed.Add(message.DeliveryTag)) _messages.Ack(queueName, new[] { message.DeliveryTag });
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
            }
            finally
            {
                // Like a closed RabbitMQ channel: the held messages go back to their places.
                var kept = new List<ulong>();
                foreach (var message in held)
                {
                    if (!removed.Contains(message.DeliveryTag)) kept.Add(message.DeliveryTag);
                }

                _messages.Requeue(queueName, kept);
            }
        }

        public Task<long> PurgeAsync(string queueName, CancellationToken cancellationToken = default)
            => Task.FromResult((long)_messages.PurgeReady(queueName));
    }

    internal sealed class InMemoryMessageReceiver : IMessageReceiver
    {
        private readonly InMemoryMessages _messages;
        private readonly string _queueName;
        private readonly int _prefetchCount;
        private readonly ILogger<InMemoryMessageReceiver> _logger;

        private readonly Channel<RawMessage> _channel = Channel.CreateUnbounded<RawMessage>(new UnboundedChannelOptions { SingleWriter = true });
        private readonly HashSet<ulong> _unacknowledged = new HashSet<ulong>();
        private readonly SemaphoreSlim _ackSignal = new SemaphoreSlim(0);
        private readonly CancellationTokenSource _stopSource = new CancellationTokenSource();
        private readonly Task _pumpTask;

        private int _disposed;

        // Set (under the _unacknowledged lock) while the pump waits for room in the prefetch window: an ack releases the
        // signal only then, so releases don't pile up.
        private bool _pumpWaitsForAck;

        public InMemoryMessageReceiver(InMemoryMessages messages, string queueName, ushort prefetchCount, ILogger<InMemoryMessageReceiver> logger)
        {
            _messages = messages;
            _queueName = queueName;
            _prefetchCount = prefetchCount == 0 ? int.MaxValue : prefetchCount;
            _logger = logger;

            // A dedicated thread, like the 0.4x receiver: moving messages out of the queue must not depend on free
            // thread-pool threads, or a burst of synchronous publishes fills the queue before anyone can drain it.
            _pumpTask = Task.Factory.StartNew(() => Pump(_stopSource.Token), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public ChannelReader<RawMessage> Messages => _channel.Reader;

        /// <summary>For tests: releases of the ack signal the pump hasn't consumed.</summary>
        internal int PendingAckSignals => _ackSignal.CurrentCount;

        private void Pump(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    int capacity;
                    lock (_unacknowledged)
                    {
                        capacity = _prefetchCount == int.MaxValue ? int.MaxValue : _prefetchCount - _unacknowledged.Count;
                        _pumpWaitsForAck = capacity <= 0;
                    }

                    if (capacity <= 0)
                    {
                        _ackSignal.Wait(token);
                        continue;
                    }

                    var waitTask = _messages.WaitForMessagesAsync(_queueName);
                    var batch = _messages.Take(_queueName, capacity);

                    if (batch.Count == 0)
                    {
                        // Taken before Take, so a message that arrives in between still completes it: everything that makes
                        // a message ready (enqueue, delayed delivery, requeue) signals the queue.
#pragma warning disable VSTHRD002 // the pump's own dedicated thread (see the constructor)
                        waitTask.Wait(token);
#pragma warning restore VSTHRD002
                        continue;
                    }

                    lock (_unacknowledged)
                    {
                        foreach (var message in batch) _unacknowledged.Add(message.DeliveryTag);
                    }

                    foreach (var message in batch)
                    {
                        _channel.Writer.TryWrite(message);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Log.InMemoryReceiverFailed(_logger, ex, _queueName);
                _channel.Writer.TryComplete(new ReceiverLostException($"In-memory receiver for {_queueName} failed", ex));
            }
        }

        public Task AckAsync(ulong deliveryTag, bool multiple = false, CancellationToken cancellationToken = default)
        {
            List<ulong> tags;
            lock (_unacknowledged)
            {
                if (multiple)
                {
                    tags = new List<ulong>();
                    foreach (var tag in _unacknowledged)
                    {
                        if (tag <= deliveryTag) tags.Add(tag);
                    }
                }
                else
                {
                    // Like RabbitMQ: acknowledging a tag that isn't outstanding is a protocol error.
                    if (!_unacknowledged.Contains(deliveryTag)) throw new InvalidOperationException($"Unknown delivery tag {deliveryTag}");
                    tags = new List<ulong> { deliveryTag };
                }
            }

            _messages.Ack(_queueName, tags);
            foreach (var tag in tags) Settle(tag);
            return Task.CompletedTask;
        }

        public Task RejectAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken = default)
        {
            if (requeue)
            {
                _messages.Requeue(_queueName, new[] { deliveryTag });
            }
            else
            {
                _messages.Ack(_queueName, new[] { deliveryTag });
            }

            Settle(deliveryTag);
            return Task.CompletedTask;
        }

        private void Settle(ulong deliveryTag)
        {
            bool release;
            lock (_unacknowledged)
            {
                if (!_unacknowledged.Remove(deliveryTag)) return;

                release = _pumpWaitsForAck;
                _pumpWaitsForAck = false;
            }

            if (release) _ackSignal.Release();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            await _stopSource.CancelAsync().ConfigureAwait(false);
#pragma warning disable VSTHRD003 // the pump this receiver started
            await _pumpTask.ConfigureAwait(false);
#pragma warning restore VSTHRD003

            _channel.Writer.TryComplete();

            // Like a closed broker channel: everything delivered but not acknowledged goes back to the queue.
            List<ulong> unacknowledged;
            lock (_unacknowledged)
            {
                unacknowledged = new List<ulong>(_unacknowledged);
                _unacknowledged.Clear();
            }

            _messages.Requeue(_queueName, unacknowledged);

            _stopSource.Dispose();
            _ackSignal.Dispose();
        }
    }
}
