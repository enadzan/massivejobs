using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using StackExchange.Redis;

using MassiveJobs.Core;

namespace MassiveJobs.RedisBroker
{
    /// <summary>
    /// Reads a queue's ready stream as one consumer of the queue's group. StackExchange.Redis has no blocking reads (they
    /// would stall every caller of the shared connection), so it polls: at once while there are messages, after a short
    /// wait that grows to <see cref="RedisReceiverSettings.MaxPollDelay"/> while there are none. Each read also claims the
    /// messages other consumers have held for <see cref="RedisReceiverSettings.ClaimIdleTime"/> (their app crashed); a
    /// heartbeat keeps the messages this receiver holds from being claimed while their jobs run. It also runs the queue's
    /// <see cref="RedisDelayedMover"/>. A receiver of the periodic queue reads it only while it holds the queue's lease
    /// (<see cref="RedisKeys.Lease"/>); until then it's a standby that tries to take the lease at each poll.
    /// </summary>
    internal sealed class RedisMessageReceiver : IMessageReceiver
    {
        /// <summary>
        /// A message delivered this many times that comes back again goes to the failed queue: like RabbitMQ's delivery
        /// limit, so a job that crashes the process doesn't crash every app forever.
        /// </summary>
        internal const int MaxDeliveries = 20;

        /// <summary>The most messages one read takes (also with an unlimited prefetch count).</summary>
        internal const int MaxReadCount = 250;

        /// <summary>The idle consumers are removed every this many heartbeats (with the default interval every 5 minutes).</summary>
        internal const int HeartbeatsPerCleanup = 30;

        // Core's headers (Worker.ErrorHeader, Worker.OriginalQueueHeader), which the failed jobs show
        internal const string ErrorHeader = "massivejobs-error";
        internal const string OriginalQueueHeader = "massivejobs-original-queue";

        // KEYS: 1 ready stream. ARGV: 1 group, 2 consumer.
        // Resets the idle time of the consumer's pending messages: XCLAIM JUSTID doesn't count a delivery. Only its own (XPENDING
        // with the consumer): a message another consumer has claimed stays with it. allow-oom: it adds nothing, and refusing it
        // would let other consumers claim running jobs.
        internal const string HeartbeatScript = @"#!lua flags=allow-oom
local start = '-'
local count = 0
while true do
  local pending = redis.call('XPENDING', KEYS[1], ARGV[1], start, '+', 1000, ARGV[2])
  if #pending == 0 then break end
  local args = { 'XCLAIM', KEYS[1], ARGV[1], ARGV[2], 0 }
  for _, entry in ipairs(pending) do args[#args + 1] = entry[1] end
  args[#args + 1] = 'JUSTID'
  redis.call(unpack(args))
  count = count + #pending
  if #pending < 1000 then break end
  start = '(' .. pending[#pending][1]
end
return count";

        // KEYS: 1 ready stream. ARGV: 1 group, 2 idle milliseconds, 3 a consumer to remove whatever its idle time ('' none).
        // Removes the consumers without pending messages that haven't read for that long: removing one with messages would
        // lose them. In one script, so no message is delivered to a consumer between the check and the removal; a live
        // consumer removed anyway is created again by its next read.
        internal const string RemoveIdleConsumersScript = @"#!lua flags=allow-oom
local removed = 0
for _, consumer in ipairs(redis.call('XINFO', 'CONSUMERS', KEYS[1], ARGV[1])) do
  local info = {}
  for i = 1, #consumer, 2 do info[consumer[i]] = consumer[i + 1] end
  if info['pending'] == 0 and (info['name'] == ARGV[3] or info['idle'] >= tonumber(ARGV[2])) then
    redis.call('XGROUP', 'DELCONSUMER', KEYS[1], ARGV[1], info['name'])
    removed = removed + 1
  end
end
return removed";

        // KEYS: 1 lease. ARGV: 1 consumer, 2 lease time in milliseconds.
        // Takes the lease when nobody holds it, or renews it when this consumer does: 1; another consumer holds it: 0.
        // allow-oom: the key is small, and refusing it would stop the periodic jobs when the server is out of memory.
        internal const string HoldLeaseScript = @"#!lua flags=allow-oom
local holder = redis.call('GET', KEYS[1])
if holder and holder ~= ARGV[1] then return 0 end
redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[2])
return 1";

        // KEYS: 1 lease. ARGV: 1 consumer. Deletes the lease if this consumer holds it.
        internal const string ReleaseLeaseScript = @"#!lua flags=allow-oom
if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) end
return 0";

        // The lease's states (_lease)
        private const int Standby = 0, Holding = 1, Lost = 2;

        private readonly RedisConnection _connection;
        private readonly IMessagePublisher _publisher;
        private readonly RedisDelayedMover _mover;
        private readonly string _queueName;
        private readonly string _failedQueueName;
        private readonly RedisKey _readyKey;
        private readonly bool _leased; // the queue has a lease (the periodic queue)
        private readonly RedisKey _leaseKey;
        private readonly RedisReceiverSettings _settings;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger _logger;
        private readonly int _readCount;

        private readonly Channel<RawMessage> _messages = Channel.CreateUnbounded<RawMessage>(new UnboundedChannelOptions { SingleWriter = true });
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();

        // The prefetch count's free places; null when it's unlimited
        private readonly SemaphoreSlim? _slots;

        // The messages delivered and not yet acknowledged or rejected: delivery tag -> stream id, and their ids. Under _lock.
        private readonly SortedDictionary<ulong, RedisValue> _unsettled = new SortedDictionary<ulong, RedisValue>();
        private readonly HashSet<RedisValue> _unsettledIds = new HashSet<RedisValue>();
        private readonly object _lock = new object();
        private ulong _lastTag;
        private bool _returned; // the dispose took the unsettled messages to return them
        private int _lease = Standby;

        private Task _readLoop = Task.CompletedTask;
        private Task _heartbeatLoop = Task.CompletedTask;
        private Task _moverLoop = Task.CompletedTask;
        private int _disposed;

        public RedisMessageReceiver(RedisConnection connection, IMessagePublisher publisher, RedisDelayedMover mover, string queueName,
            string failedQueueName, ushort prefetchCount, bool leased, RedisReceiverSettings settings, TimeProvider timeProvider,
            ILogger<RedisMessageReceiver> logger)
        {
            _connection = connection;
            _publisher = publisher;
            _mover = mover;
            _queueName = queueName;
            _failedQueueName = failedQueueName;
            _readyKey = RedisKeys.Ready(queueName);
            _leased = leased;
            _leaseKey = RedisKeys.Lease(queueName);
            _settings = settings;
            _timeProvider = timeProvider;
            _logger = logger;

            if (prefetchCount > 0) _slots = new SemaphoreSlim(prefetchCount, prefetchCount);
            _readCount = prefetchCount > 0 ? Math.Min((int)prefetchCount, MaxReadCount) : MaxReadCount;

            // Unique: a consumer's pending messages are its own, and a new receiver must not take over an old one's. The machine
            // name tells in XINFO CONSUMERS whose it is.
            ConsumerName = $"{Environment.MachineName}:{Guid.NewGuid():N}";
        }

        internal string ConsumerName { get; }

        public ChannelReader<RawMessage> Messages => _messages.Reader;

        public void Start()
        {
            var stop = _stop.Token;
            _readLoop = Task.Run(() => ReadLoopAsync(stop));
            _heartbeatLoop = Task.Run(() => HeartbeatLoopAsync(stop));
            _moverLoop = Task.Run(() => _mover.RunAsync(_queueName, stop));
        }

        private async Task ReadLoopAsync(CancellationToken stop)
        {
            var pollDelay = _settings.MinPollDelay;

            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var count = await TakeSlotsAsync(stop).ConfigureAwait(false);
                    var delivered = 0;
                    StreamEntry[] entries;
                    try
                    {
                        var database = await _connection.GetDatabaseAsync(stop).ConfigureAwait(false);

                        // Right before the read, so the lease can't run out in between (unless the process stalls for the
                        // whole lease time: then this read and the new holder's can overlap once, at-least-once)
                        if (_leased && !await HoldLeaseAsync(database).ConfigureAwait(false))
                        {
                            if (Volatile.Read(ref _lease) == Lost) return;

                            entries = Array.Empty<StreamEntry>(); // a standby: waits like an empty read, then tries again
                        }
                        else
                        {
                            // With CLAIM, the messages other consumers held too long come first (and messages returned with
                            // XNACK at once), then new ones. Each claimed one carries how many times it was delivered before.
                            entries = await database.StreamReadGroupAsync(_readyKey, RedisKeys.ConsumerGroup, ConsumerName,
                                StreamPosition.NewMessages, count, noAck: false, claimMinIdleTime: _settings.ClaimIdleTime).ConfigureAwait(false);
                        }

                        // The others first: a failed move then leaves only the messages over the limit behind (claimed later)
                        List<StreamEntry>? overLimit = null;
                        foreach (var entry in entries)
                        {
                            if (entry.DeliveryCount >= MaxDeliveries)
                            {
                                (overLimit ??= new List<StreamEntry>()).Add(entry);
                            }
                            else if (Deliver(entry))
                            {
                                delivered++;
                            }
                        }

                        foreach (var entry in overLimit ?? (IEnumerable<StreamEntry>)Array.Empty<StreamEntry>())
                        {
                            Log.DeliveryLimitReached(_logger, entry.Id.ToString(), _queueName, entry.DeliveryCount, _failedQueueName);
                            await MoveToFailedQueueAsync(database, entry, "Delivered too many times without being acknowledged (does the job crash the process?)")
                                .ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        ReleaseSlots(count - delivered);
                    }

                    if (entries.Length > 0)
                    {
                        pollDelay = _settings.MinPollDelay;
                        continue;
                    }

                    await _timeProvider.DelayAsync(pollDelay, stop).ConfigureAwait(false);

                    var doubled = TimeSpan.FromTicks(pollDelay.Ticks * 2);
                    pollDelay = doubled < _settings.MaxPollDelay ? doubled : _settings.MaxPollDelay;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                // Redis unreachable, the stream or its group deleted (NOGROUP), ...: the worker disposes this receiver and
                // creates a new one, which creates the group again
                if (!stop.IsCancellationRequested)
                {
                    _messages.Writer.TryComplete(new ReceiverLostException($"Reading {_queueName} from Redis failed", ex));
                }
            }
        }

        /// <summary>
        /// Takes or renews the queue's lease; true while this receiver holds it. Once it held the lease, finding another
        /// receiver's in its place means this one stopped reading: <see cref="Messages"/> drops what it hasn't handed out
        /// and completes with <see cref="ReceiverLostException"/>, and the worker creates a new receiver, a standby.
        /// </summary>
        private async Task<bool> HoldLeaseAsync(IDatabase database)
        {
            var held = (int)await database.ScriptEvaluateAsync(HoldLeaseScript, new[] { _leaseKey },
                new RedisValue[] { ConsumerName, (long)_settings.LeaseTime.TotalMilliseconds }).ConfigureAwait(false) == 1;

            if (held)
            {
                if (Interlocked.CompareExchange(ref _lease, Holding, Standby) == Standby) Log.LeaseTaken(_logger, _queueName);

                // Not after it was lost: it took the lease again only because nobody had (the dispose releases it)
                return Volatile.Read(ref _lease) == Holding;
            }

            if (Interlocked.CompareExchange(ref _lease, Lost, Holding) == Holding)
            {
                Log.LeaseLost(_logger, _queueName);
                _messages.Writer.TryComplete(new ReceiverLostException($"Another receiver took the lease of {_queueName}"));

                // Completing doesn't drop what's buffered, and the worker would run it next to the new holder. Taken out, it
                // stays unsettled, so the dispose returns it and the new holder reads it at once. (A message the worker
                // takes at this moment still runs.)
                while (_messages.Reader.TryRead(out _)) { }
            }

            return false;
        }

        /// <summary>Waits for a free place of the prefetch count, then takes the others that are free, up to one read's worth.</summary>
        private async Task<int> TakeSlotsAsync(CancellationToken stop)
        {
            if (_slots == null) return _readCount;

            await _slots.WaitAsync(stop).ConfigureAwait(false);

            var count = 1;
            while (count < _readCount && await _slots.WaitAsync(0).ConfigureAwait(false)) count++;

            return count;
        }

        private void ReleaseSlots(int count)
        {
            if (count > 0) _slots?.Release(count);
        }

        /// <summary>
        /// Hands the message to the worker, unless this receiver holds it already: its heartbeat came too late (a starved thread
        /// pool, a failing script), and its own read claimed it back. Its job is running; a second run is what the heartbeat is for.
        /// </summary>
        private bool Deliver(StreamEntry entry)
        {
            var message = ToRawMessage(entry);

            lock (_lock)
            {
                if (!_unsettledIds.Add(entry.Id))
                {
                    Log.ClaimedBackOwnMessage(_logger, entry.Id.ToString(), _queueName);
                    return false;
                }

                message.DeliveryTag = ++_lastTag;
                _unsettled.Add(message.DeliveryTag, entry.Id);
            }

            _messages.Writer.TryWrite(message);
            return true;
        }

        internal static RawMessage ToRawMessage(StreamEntry entry)
        {
            var message = new RawMessage { IsPersistent = true };
            Dictionary<string, object?>? headers = null;

            foreach (var field in entry.Values)
            {
                var name = (string?)field.Name;
                if (name == null) continue;

                if (name == RedisFields.TypeTag)
                {
                    message.TypeTag = field.Value;
                }
                else if (name == RedisFields.Body)
                {
                    message.Body = (byte[]?)field.Value ?? Array.Empty<byte>();
                }
                else if (name.StartsWith(RedisFields.HeaderPrefix, StringComparison.Ordinal))
                {
                    headers ??= new Dictionary<string, object?>(StringComparer.Ordinal);
                    headers[name.Substring(RedisFields.HeaderPrefix.Length)] = (string?)field.Value;
                }
            }

            message.Headers = headers;
            return message;
        }

        public async Task AckAsync(ulong deliveryTag, bool multiple = false, CancellationToken cancellationToken = default)
        {
            var settled = Settle(deliveryTag, multiple);
            if (settled.Count == 0) return;

            try
            {
                var database = await _connection.GetDatabaseAsync(cancellationToken).ConfigureAwait(false);

                // Deletes the entries too: the queue's length limit counts the stream's entries
                await database.StreamAcknowledgeAndDeleteAsync(_readyKey, RedisKeys.ConsumerGroup, StreamTrimMode.DeleteReferences, Ids(settled))
                    .ConfigureAwait(false);
            }
            catch
            {
                Unsettle(settled);
                throw;
            }

            ReleaseSlots(settled.Count);
        }

        /// <summary>
        /// With <paramref name="requeue"/> the message goes back to the group (<c>XNACK FAIL</c>: it counts as a delivery) and
        /// the next read delivers it again, to this receiver or another; without, it goes to the failed queue, like a message
        /// RabbitMQ dead-letters.
        /// </summary>
        public async Task RejectAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken = default)
        {
            var settled = Settle(deliveryTag, false);
            if (settled.Count == 0) return;

            var ids = Ids(settled);
            try
            {
                var database = await _connection.GetDatabaseAsync(cancellationToken).ConfigureAwait(false);

                if (requeue)
                {
                    await database.StreamNegativeAcknowledgeAsync(_readyKey, RedisKeys.ConsumerGroup, StreamNackMode.Fail, ids)
                        .ConfigureAwait(false);
                }
                else
                {
                    var entries = await database.StreamRangeAsync(_readyKey, ids[0], ids[0]).ConfigureAwait(false);
                    if (entries.Length > 0)
                    {
                        await MoveToFailedQueueAsync(database, entries[0], "Rejected by the worker").ConfigureAwait(false);
                    }
                    else
                    {
                        await database.StreamAcknowledgeAndDeleteAsync(_readyKey, RedisKeys.ConsumerGroup, StreamTrimMode.DeleteReferences, ids)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                Unsettle(settled);
                throw;
            }

            ReleaseSlots(settled.Count);
        }

        /// <summary>The messages an ack or reject settles (tag and stream id), no longer unsettled. Unknown tags are ignored.</summary>
        private List<KeyValuePair<ulong, RedisValue>> Settle(ulong deliveryTag, bool multiple)
        {
            var settled = new List<KeyValuePair<ulong, RedisValue>>();

            lock (_lock)
            {
                if (!multiple)
                {
                    if (_unsettled.TryGetValue(deliveryTag, out var id)) settled.Add(new KeyValuePair<ulong, RedisValue>(deliveryTag, id));
                }
                else
                {
                    foreach (var pair in _unsettled)
                    {
                        if (pair.Key > deliveryTag) break;
                        settled.Add(pair);
                    }
                }

                foreach (var pair in settled)
                {
                    _unsettled.Remove(pair.Key);
                    _unsettledIds.Remove(pair.Value);
                }
            }

            return settled;
        }

        /// <summary>
        /// Unsettled again after the ack or reject failed: the message is still this consumer's in Redis, so disposing returns it
        /// at once (not only after the claim idle time). It keeps its place of the prefetch count.
        /// </summary>
        private void Unsettle(List<KeyValuePair<ulong, RedisValue>> settled)
        {
            lock (_lock)
            {
                // Not after the dispose took the unsettled messages: then it's claimed after the idle time
                if (_returned) return;

                foreach (var pair in settled)
                {
                    _unsettled[pair.Key] = pair.Value;
                    _unsettledIds.Add(pair.Value);
                }
            }
        }

        private static RedisValue[] Ids(List<KeyValuePair<ulong, RedisValue>> settled)
        {
            var ids = new RedisValue[settled.Count];
            for (var i = 0; i < ids.Length; i++) ids[i] = settled[i].Value;
            return ids;
        }

        /// <summary>
        /// Publishes the message to the failed queue, with the reason and the queue it came from, then deletes it here. Two
        /// steps (the queues can be on different cluster nodes): a crash in between leaves it in both, and it's delivered again.
        /// </summary>
        private async Task MoveToFailedQueueAsync(IDatabase database, StreamEntry entry, string reason)
        {
            var message = ToRawMessage(entry);
            message.Headers ??= new Dictionary<string, object?>(StringComparer.Ordinal);
            message.Headers[ErrorHeader] = reason;
            message.Headers[OriginalQueueHeader] = _queueName;

            await _publisher.PublishAsync(_failedQueueName, new[] { message }).ConfigureAwait(false);

            await database.StreamAcknowledgeAndDeleteAsync(_readyKey, RedisKeys.ConsumerGroup, StreamTrimMode.DeleteReferences, entry.Id)
                .ConfigureAwait(false);
        }

        private async Task HeartbeatLoopAsync(CancellationToken stop)
        {
            var failing = false;
            var beats = 0;

            while (true)
            {
                try
                {
                    await _timeProvider.DelayAsync(_settings.HeartbeatInterval, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    var database = await _connection.GetDatabaseAsync(stop).ConfigureAwait(false);

                    await database.ScriptEvaluateAsync(HeartbeatScript, new[] { _readyKey },
                        new RedisValue[] { RedisKeys.ConsumerGroup, ConsumerName }).ConfigureAwait(false);

                    // The reads renew the lease too, but they stop while the prefetch count is full
                    if (Volatile.Read(ref _lease) == Holding) await HoldLeaseAsync(database).ConfigureAwait(false);

                    if (failing)
                    {
                        failing = false;
                        Log.HeartbeatRecovered(_logger, _queueName);
                    }

                    if (++beats % HeartbeatsPerCleanup == 0)
                    {
                        await RemoveIdleConsumersAsync(database, _queueName, _settings.IdleConsumerTimeout, null, _logger).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    if (stop.IsCancellationRequested) return;

                    // The reads fail too then, and the worker creates a new receiver; until then, the next beat tries again
                    if (failing)
                    {
                        Log.HeartbeatStillFailing(_logger, ex, _queueName);
                    }
                    else
                    {
                        failing = true;
                        Log.HeartbeatFailed(_logger, ex, _queueName, _settings.ClaimIdleTime);
                    }
                }
            }
        }

        /// <summary>
        /// Removes the queue's consumers without messages that haven't read for <paramref name="idleTimeout"/>, and
        /// <paramref name="consumer"/> if it has none. Never throws: a failure is logged at Debug, and a later call tries again.
        /// </summary>
        internal static async Task RemoveIdleConsumersAsync(IDatabase database, string queueName, TimeSpan idleTimeout, string? consumer, ILogger logger)
        {
            try
            {
                var removed = (int)await database.ScriptEvaluateAsync(RemoveIdleConsumersScript, new[] { RedisKeys.Ready(queueName) },
                    new RedisValue[] { RedisKeys.ConsumerGroup, (long)idleTimeout.TotalMilliseconds, consumer ?? "" }).ConfigureAwait(false);

                if (removed > 0) Log.IdleConsumersRemoved(logger, removed, queueName);
            }
            catch (Exception ex)
            {
                Log.RemovingIdleConsumersFailed(logger, ex, queueName);
            }
        }

        /// <summary>
        /// Stops reading, then returns the messages not acknowledged or rejected to the group at once (<c>XNACK SILENT</c>: not
        /// counted as a delivery), releases the lease and removes this consumer from the group. If Redis can't be reached, other
        /// receivers claim them after <see cref="RedisReceiverSettings.ClaimIdleTime"/> (and take the lease after
        /// <see cref="RedisReceiverSettings.LeaseTime"/>).
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

#if NET
            await _stop.CancelAsync().ConfigureAwait(false);
#else
            _stop.Cancel();
#endif

            // They don't throw. A read in flight finishes first, so what it delivers is returned below.
#pragma warning disable VSTHRD003 // the loops this receiver started
            await Task.WhenAll(_readLoop, _heartbeatLoop, _moverLoop).ConfigureAwait(false);
#pragma warning restore VSTHRD003

            _messages.Writer.TryComplete();

            RedisValue[] ids;
            lock (_lock)
            {
                ids = new RedisValue[_unsettled.Count];
                _unsettled.Values.CopyTo(ids, 0);
                _unsettled.Clear();
                _unsettledIds.Clear();
                _returned = true;
            }

            try
            {
                var database = await _connection.GetDatabaseAsync(CancellationToken.None).ConfigureAwait(false);

                for (var i = 0; i < ids.Length; i += 1000)
                {
                    var chunk = new RedisValue[Math.Min(1000, ids.Length - i)];
                    Array.Copy(ids, i, chunk, 0, chunk.Length);
                    await database.StreamNegativeAcknowledgeAsync(_readyKey, RedisKeys.ConsumerGroup, StreamNackMode.Silent, chunk)
                        .ConfigureAwait(false);
                }

                await RemoveIdleConsumersAsync(database, _queueName, _settings.IdleConsumerTimeout, ConsumerName, _logger).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.ReturningMessagesFailed(_logger, ex, ids.Length, _queueName, _settings.ClaimIdleTime);
            }

            // On its own: this app's next receiver has another name, and would wait the whole lease time for a lease left behind.
            // After the messages are back (when that worked), so the next holder reads them at once. Released even when it was
            // lost: it may have taken it again since.
            if (_leased)
            {
                try
                {
                    var database = await _connection.GetDatabaseAsync(CancellationToken.None).ConfigureAwait(false);
                    await database.ScriptEvaluateAsync(ReleaseLeaseScript, new[] { _leaseKey }, new RedisValue[] { ConsumerName })
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.ReleasingLeaseFailed(_logger, ex, _queueName, _settings.LeaseTime);
                }
            }

            _stop.Dispose();
        }
    }
}
