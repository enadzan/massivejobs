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
        // Moves the due messages in order of their time (messages due in the same millisecond in no particular order: ties
        // are sorted as text): each one's fields from the delayed stream to a new ready entry. An id whose delayed entry is
        // gone, or that isn't a stream id (pcall: one bad entry would fail every round), is dropped from the schedule.
        // Returns the moved count and the milliseconds until the next message is due (0: more are due now; -1: none).
        // allow-oom: a move adds an entry and deletes one, and it's what lets the workers drain a queue and free memory, so
        // it runs when the server is out of memory (the publisher's script doesn't).
        internal const string MoveScript = @"#!lua flags=allow-oom
local time = redis.call('TIME')
local now = tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000)
local ids = redis.call('ZRANGE', KEYS[3], '-inf', now, 'BYSCORE', 'LIMIT', 0, tonumber(ARGV[1]))
local moved = 0
for _, id in ipairs(ids) do
  local entries = redis.pcall('XRANGE', KEYS[2], id, id)
  if type(entries) == 'table' and not entries.err and #entries > 0 then
    redis.call('XADD', KEYS[1], '*', unpack(entries[1][2]))
    moved = moved + 1
  end
  redis.pcall('XDEL', KEYS[2], id)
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
        /// Moves the queue's due messages until <paramref name="cancellationToken"/> is cancelled, then returns at once (a
        /// round in flight finishes on its own: Redis calls take no token) and never throws. A failed round is logged, as a
        /// warning the first time and at Debug until a round works again, and the next one is tried after <see cref="RetryDelay"/>.
        /// </summary>
        public async Task RunAsync(string queueName, CancellationToken cancellationToken)
        {
            var failing = false;

            while (!cancellationToken.IsCancellationRequested)
            {
                TimeSpan wait;
                try
                {
                    var round = await MoveDueUntilCancelledAsync(queueName, cancellationToken).ConfigureAwait(false);
                    if (round == null) return;

                    if (failing)
                    {
                        failing = false;
                        Log.MoveRecovered(_logger, queueName);
                    }

                    var next = round.Value.NextDueIn;
                    wait = next.HasValue && next.Value < MaxWait ? next.Value : MaxWait;
                }
                catch (Exception ex)
                {
                    // Also an error that arrives after the stop (Redis down, the connection disposed): not a failure then
                    if (cancellationToken.IsCancellationRequested) return;

                    if (failing)
                    {
                        Log.MoveStillFailing(_logger, ex, queueName);
                    }
                    else
                    {
                        failing = true;
                        Log.MoveFailed(_logger, ex, queueName);
                    }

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
        /// A round's result, or null as soon as the token is cancelled; the round then finishes on its own, and its error,
        /// if any, is observed (not left unobserved).
        /// </summary>
        private async Task<(int Moved, TimeSpan? NextDueIn)?> MoveDueUntilCancelledAsync(string queueName, CancellationToken cancellationToken)
        {
            var round = MoveDueAsync(queueName, cancellationToken);

            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = cancellationToken.Register(() => cancelled.TrySetResult(true));
            try
            {
                if (await Task.WhenAny(round, cancelled.Task).ConfigureAwait(false) == round) return await round.ConfigureAwait(false);
            }
            finally
            {
#if NET
                await registration.DisposeAsync().ConfigureAwait(false);
#else
                registration.Dispose();
#endif
            }

            _ = round.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return null;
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
