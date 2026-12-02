using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core.Memory
{
    public class InMemoryMessagePublisher : IMessagePublisher
    {
        private readonly MassiveJobsSettings _settings;
        private readonly InMemoryMessages _messages;

        public InMemoryMessagePublisher(MassiveJobsSettings settings, InMemoryMessages messages)
        {
            _messages = messages;
            _messages.EnsureQueues(settings);

            _settings = settings;
        }

        public Task PublishAsync(string routingKey, IReadOnlyList<RawMessage> messages, CancellationToken cancellationToken = default)
        {
            if (routingKey == _settings.StatsQueueName) return Task.CompletedTask;

            foreach (var msg in messages)
            {
                _messages.EnqueueMessage(routingKey, msg, _settings.MaxQueueLength);
            }

            return Task.CompletedTask;
        }

        public Task PublishDelayedAsync(string routingKey, IReadOnlyList<RawMessage> messages, TimeSpan delay, CancellationToken cancellationToken = default)
        {
            _messages.EnsureQueueExists(routingKey);
            _messages.EnqueueDelayed(routingKey, messages, delay, _settings.MaxQueueLength);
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

    public class InMemoryMessageConsumer : IMessageConsumer
    {
        private readonly InMemoryMessages _messages;
        private readonly ILoggerFactory _loggerFactory;

        public InMemoryMessageConsumer(MassiveJobsSettings settings, InMemoryMessages messages, ILoggerFactory loggerFactory)
        {
            _messages = messages;
            _messages.EnsureQueues(settings);

            _loggerFactory = loggerFactory;
        }

        public void Dispose()
        {
        }

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IMessageReceiver> CreateReceiverAsync(string queueName, ReceiverOptions options, CancellationToken cancellationToken = default)
        {
            _messages.EnsureQueueExists(queueName);

            IMessageReceiver receiver = new InMemoryMessageReceiver(_messages, queueName, options?.PrefetchCount ?? DefaultPrefetchCount,
                _loggerFactory.CreateLogger<InMemoryMessageReceiver>());

            return Task.FromResult(receiver);
        }

        // Everything is in memory anyway, so by default a receiver takes all ready messages (as in 0.4x).
        // The queue length limit applies to ready messages only, like RabbitMQ's x-max-length.
        private const ushort DefaultPrefetchCount = 0;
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
                        // The poll is a safety net only; enqueueing signals the queue.
                        waitTask.Wait(100, token);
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
                _logger.LogError(ex, "In-memory receiver for {QueueName} failed", _queueName);
                _channel.Writer.TryComplete(new ReceiverLostException($"In-memory receiver for {_queueName} failed", ex));
            }
        }

        public Task AckAsync(ulong deliveryTag, CancellationToken cancellationToken = default)
        {
            _messages.Ack(_queueName, deliveryTag);
            Settle(deliveryTag);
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
                _messages.Ack(_queueName, deliveryTag);
            }

            Settle(deliveryTag);
            return Task.CompletedTask;
        }

        private void Settle(ulong deliveryTag)
        {
            lock (_unacknowledged)
            {
                if (!_unacknowledged.Remove(deliveryTag)) return;
            }

            _ackSignal.Release();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            _stopSource.Cancel();
            await _pumpTask.ConfigureAwait(false);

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
