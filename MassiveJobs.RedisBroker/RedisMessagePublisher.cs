using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using StackExchange.Redis;

using MassiveJobs.Core;

namespace MassiveJobs.RedisBroker
{
    /// <summary>
    /// Publishes to a queue's streams: a message to run now to its ready stream, a delayed one (scheduled jobs, retries,
    /// periodic runs) to its delayed stream, with its id in the schedule by delivery time. One script per call: no other
    /// client sees part of a batch, and a server out of memory refuses the script before it writes anything. Redis doesn't
    /// undo a script's writes, so an error partway (a key of another type) keeps the messages before it; delivery is
    /// at-least-once anyway. The reply means the primary has the messages in memory; how durable they are is the
    /// server's configuration (persistence, replication), so <see cref="RawMessage.IsPersistent"/> isn't used.
    /// </summary>
    internal sealed class RedisMessagePublisher : IMessagePublisher
    {
        // KEYS: 1 ready stream, 2 delayed stream, 3 schedule (sorted set).
        // ARGV: 1 the queue's length limit (0: none), 2 the message count, then for each message: its delivery time in Unix
        // milliseconds (0: now), its field count, its fields and values.
        // A delivery time that has come (the server's clock, like RabbitMQ's delays) goes to the ready stream at once.
        // The limit counts the ready stream (read and not yet acknowledged messages too) and the delayed messages. XLEN counts
        // every entry, so the consumer must delete what it acknowledges (XACKDEL), or the queue would look full one day.
        // A call over the limit is refused whole (RabbitMQ rejects per message, but then the call fails too, and the caller
        // republishes the accepted ones); calls are batches of PublishBatchSize (default 100) or single messages.
        // The shebang: Redis checks for memory before the script runs (deny-oom), not at its first write.
        internal const string PublishScript = @"#!lua
local limit = tonumber(ARGV[1])
local count = tonumber(ARGV[2])
if limit > 0 and redis.call('XLEN', KEYS[1]) + redis.call('ZCARD', KEYS[3]) + count > limit then
  return redis.error_reply('MASSIVEJOBS_QUEUE_FULL ' .. KEYS[1] .. ' is full: at most ' .. limit .. ' messages')
end
local time = redis.call('TIME')
local now = tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000)
local i = 3
for _ = 1, count do
  local deliverAt = tonumber(ARGV[i])
  local fieldCount = tonumber(ARGV[i + 1])
  local fields = {}
  for f = 1, fieldCount do fields[f] = ARGV[i + 1 + f] end
  if deliverAt > now then
    local id = redis.call('XADD', KEYS[2], '*', unpack(fields))
    redis.call('ZADD', KEYS[3], deliverAt, id)
  else
    redis.call('XADD', KEYS[1], '*', unpack(fields))
  end
  i = i + 2 + fieldCount
end
return count";

        private readonly RedisConnection _connection;
        private readonly MassiveJobsOptions _jobsOptions;

        public RedisMessagePublisher(RedisConnection connection, MassiveJobsOptions jobsOptions)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _jobsOptions = jobsOptions ?? throw new ArgumentNullException(nameof(jobsOptions));
        }

        public async Task PublishAsync(string routingKey, IReadOnlyList<RawMessage> messages, CancellationToken cancellationToken = default)
        {
            if (messages.Count == 0) return;

            cancellationToken.ThrowIfCancellationRequested();

            var database = await _connection.GetDatabaseAsync(cancellationToken).ConfigureAwait(false);

            var keys = new[] { RedisKeys.Ready(routingKey), RedisKeys.Delayed(routingKey), RedisKeys.Schedule(routingKey) };

            // StackExchange.Redis takes no cancellation token: a sent command completes (or fails) on its own.
            await database.ScriptEvaluateAsync(PublishScript, keys, GetArguments(routingKey, messages)).ConfigureAwait(false);
        }

        /// <summary>Nothing to release: the connection is shared, and disposed by its owner.</summary>
        public void Dispose()
        {
        }

        /// <summary>
        /// The queue's length limit, like RabbitMQ's x-max-length on the job queues; the failed queue has none.
        /// </summary>
        private int GetLengthLimit(string queueName)
            => _jobsOptions.MaxQueueLength > 0 && queueName != _jobsOptions.FailedQueueName ? _jobsOptions.MaxQueueLength : 0;

        private RedisValue[] GetArguments(string routingKey, IReadOnlyList<RawMessage> messages)
        {
            var arguments = new List<RedisValue>(2 + messages.Count * 6) { GetLengthLimit(routingKey), messages.Count };

            foreach (var message in messages)
            {
                arguments.Add(GetDeliveryTime(message));

                var countIndex = arguments.Count;
                arguments.Add(0);

                if (message.TypeTag != null)
                {
                    arguments.Add(RedisFields.TypeTag);
                    arguments.Add(message.TypeTag);
                }

                arguments.Add(RedisFields.Body);
                arguments.Add(message.Body);

                if (message.Headers != null)
                {
                    foreach (var header in message.Headers)
                    {
                        if (header.Value == null) continue;

                        arguments.Add(RedisFields.HeaderPrefix + header.Key);
                        arguments.Add(ToHeaderValue(header.Value));
                    }
                }

                arguments[countIndex] = arguments.Count - countIndex - 1;
            }

            return arguments.ToArray();
        }

        private static long GetDeliveryTime(RawMessage message)
        {
            if (!message.DeliverAtUtc.HasValue) return 0;

            // Core passes UTC; a local time is converted, and one of unspecified kind is taken as UTC
            var deliverAt = message.DeliverAtUtc.Value;
            if (deliverAt.Kind == DateTimeKind.Local) deliverAt = deliverAt.ToUniversalTime();
            else if (deliverAt.Kind != DateTimeKind.Utc) deliverAt = DateTime.SpecifyKind(deliverAt, DateTimeKind.Utc);

            return Math.Max(1, new DateTimeOffset(deliverAt).ToUnixTimeMilliseconds());
        }

        /// <summary>
        /// Text: the workers read header values as strings (numbers in invariant format). Headers are strings, byte arrays
        /// (UTF-8 text) or integers, all Core writes; other types (dates, doubles) wouldn't come back exactly.
        /// </summary>
        private static RedisValue ToHeaderValue(object value)
        {
            switch (value)
            {
                case string s:
                    return s;
                case byte[] bytes:
                    return bytes;
                case IFormattable formattable:
                    return formattable.ToString(null, CultureInfo.InvariantCulture);
                default:
                    return value.ToString();
            }
        }
    }
}
