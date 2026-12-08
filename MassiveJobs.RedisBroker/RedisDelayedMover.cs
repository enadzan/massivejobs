using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using StackExchange.Redis;

namespace MassiveJobs.RedisBroker
{
    /// <summary>
    /// Moves a queue's delayed messages to its ready stream when their time comes: Redis has no delayed delivery, so every
    /// app with workers on the queue runs one (the consumer will start it). One script per round, by the server's clock
    /// (like RabbitMQ's delays), so movers of several apps never move a message twice, and their clocks don't matter.
    /// </summary>
    internal sealed class RedisDelayedMover
    {
        /// <summary>The most messages one round moves; Redis runs nothing else while the script runs.</summary>
        internal const int MaxMovedPerRound = 500;

        /// <summary>
        /// The longest wait between rounds: a message published with an earlier time than the next one waits at most this
        /// long after its time.
        /// </summary>
        internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(1);

        /// <summary>The wait after a failed round (Redis unreachable, ...).</summary>
        internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

        // KEYS: 1 ready stream, 2 delayed stream, 3 schedule (sorted set). ARGV: 1 the most messages to move.
        // Moves the due messages in order of their time: each one's fields from the delayed stream to a new ready entry.
        // An id whose delayed entry is gone is dropped from the schedule. Returns the moved count and the milliseconds
        // until the next message is due (0: more are due now; -1: none is waiting).
        internal const string MoveScript = @"#!lua
local time = redis.call('TIME')
local now = tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000)
local ids = redis.call('ZRANGE', KEYS[3], '-inf', now, 'BYSCORE', 'LIMIT', 0, tonumber(ARGV[1]))
local moved = 0
for _, id in ipairs(ids) do
  local entries = redis.call('XRANGE', KEYS[2], id, id)
  if #entries > 0 then
    redis.call('XADD', KEYS[1], '*', unpack(entries[1][2]))
    moved = moved + 1
  end
  redis.call('XDEL', KEYS[2], id)
  redis.call('ZREM', KEYS[3], id)
end
local first = redis.call('ZRANGE', KEYS[3], 0, 0, 'WITHSCORES')
local wait = -1
if #first > 0 then
  wait = math.max(0, tonumber(first[2]) - now)
end
return { moved, wait }";

        private readonly RedisConnection _connection;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger _logger;

        public RedisDelayedMover(RedisConnection connection, TimeProvider timeProvider, ILogger<RedisDelayedMover> logger)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            _logger = logger;
        }

        /// <summary>
        /// Moves the queue's due messages until <paramref name="cancellationToken"/> is cancelled, then returns. A failed
        /// round is logged, and the next one is tried after <see cref="RetryDelay"/>.
        /// </summary>
        public async Task RunAsync(string queueName, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TimeSpan wait;
                try
                {
                    var round = await MoveDueAsync(queueName, cancellationToken).ConfigureAwait(false);
                    wait = round.NextDueIn is TimeSpan next && next < MaxWait ? next : MaxWait;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    Log.MoveFailed(_logger, ex, queueName);
                    wait = RetryDelay;
                }

                if (wait <= TimeSpan.Zero) continue;

                try
                {
                    await _timeProvider.DelayAsync(wait, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// One round: moves up to <see cref="MaxMovedPerRound"/> due messages. Returns how many it moved, and when the next
        /// one is due (zero: more are due now; null: none is waiting).
        /// </summary>
        internal async Task<(int Moved, TimeSpan? NextDueIn)> MoveDueAsync(string queueName, CancellationToken cancellationToken)
        {
            var database = await _connection.GetDatabaseAsync(cancellationToken).ConfigureAwait(false);

            var keys = new[] { RedisKeys.Ready(queueName), RedisKeys.Delayed(queueName), RedisKeys.Schedule(queueName) };
            var result = (RedisResult[]?)await database.ScriptEvaluateAsync(MoveScript, keys, new RedisValue[] { MaxMovedPerRound })
                .ConfigureAwait(false);

            if (result == null || result.Length != 2) throw new InvalidOperationException("The move script returned an unexpected result");

            var moved = (int)result[0];
            var waitMs = (long)result[1];

            if (moved > 0) Log.DelayedMoved(_logger, moved, queueName);

            return (moved, waitMs < 0 ? (TimeSpan?)null : TimeSpan.FromMilliseconds(waitMs));
        }
    }
}
