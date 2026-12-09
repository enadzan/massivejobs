using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using StackExchange.Redis;

using MassiveJobs.Core;

namespace MassiveJobs.RedisBroker
{
    /// <summary>
    /// Counts, browses and purges a queue's ready stream: what <c>IFailedJobs</c> reads the failed queue with. It reads
    /// without holding anything (<c>XRANGE</c>), so two browses at once see the same messages: two requeues at once publish
    /// the same jobs. Meant for the failed queue, which no worker reads: on a worker queue a browse also shows the messages
    /// workers are running, and a purge deletes the queue's consumer group too (its receivers start again).
    /// </summary>
    internal sealed class RedisQueueBrowser : IQueueBrowser
    {
        /// <summary>The most messages one read of a browse takes.</summary>
        internal const int PageSize = 1000;

        // KEYS: 1 ready stream. Deletes it and returns how many entries it had, in one step. UNLINK: frees it in the background.
        internal const string PurgeScript = @"#!lua flags=allow-oom
local length = redis.call('XLEN', KEYS[1])
redis.call('UNLINK', KEYS[1])
return length";

        private readonly RedisConnection _connection;

        public RedisQueueBrowser(RedisConnection connection)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        }

        /// <summary>Every entry of the ready stream: the delayed messages wait in another one.</summary>
        public async Task<long> GetReadyCountAsync(string queueName, CancellationToken cancellationToken = default)
        {
            var database = await _connection.GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
            return await database.StreamLengthAsync(RedisKeys.Ready(queueName)).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads up to <paramref name="maxCount"/> messages from the head, then calls <paramref name="handle"/>: a message
        /// published meanwhile (a requeued job that failed again) isn't in this browse. Remove deletes one.
        /// </summary>
        public async Task BrowseAsync(string queueName, int maxCount, Func<IReadOnlyList<RawMessage>, Func<RawMessage, Task>, Task> handle,
            CancellationToken cancellationToken = default)
        {
            if (handle == null) throw new ArgumentNullException(nameof(handle));

            var database = await _connection.GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
            var ready = RedisKeys.Ready(queueName);

            var messages = new List<RawMessage>();
            var ids = new Dictionary<RawMessage, RedisValue>(); // by reference: RawMessage doesn't override Equals
            RedisValue start = "-";

            while (messages.Count < maxCount)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var count = Math.Min(PageSize, maxCount - messages.Count);
                var entries = await database.StreamRangeAsync(ready, start, "+", count).ConfigureAwait(false);

                foreach (var entry in entries)
                {
                    var message = RedisMessageReceiver.ToRawMessage(entry);
                    message.DeliveryTag = (ulong)messages.Count + 1;
                    ids.Add(message, entry.Id);
                    messages.Add(message);
                }

                if (entries.Length < count) break;
                start = "(" + entries[entries.Length - 1].Id;
            }

            await handle(messages, async message =>
            {
                if (message == null || !ids.TryGetValue(message, out var id)) return;

                // With any group's reference to it, so no consumer's pending list keeps an entry that's gone
                await database.StreamDeleteAsync(ready, new[] { id }, StreamTrimMode.DeleteReferences).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>Deletes the ready stream (the delayed messages stay); returns how many messages it had.</summary>
        public async Task<long> PurgeAsync(string queueName, CancellationToken cancellationToken = default)
        {
            var database = await _connection.GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
            return (long)await database.ScriptEvaluateAsync(PurgeScript, new[] { RedisKeys.Ready(queueName) }).ConfigureAwait(false);
        }
    }
}
