using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using StackExchange.Redis;

using MassiveJobs.Core;

namespace MassiveJobs.RedisBroker.Tests
{
    /// <summary>
    /// Needs Redis 8.8+ on localhost:6379 (see AGENTS.md). Each test has its own queue names (a prefix), and deletes its keys.
    /// </summary>
    [TestClass]
    public class RedisMessagePublisherTest
    {
        private RedisConnection _connection = null;
        private MassiveJobsOptions _options = null;
        private IDatabase _db = null;
        private string _queue = null;

        [TestInitialize]
        public async Task Init()
        {
            _connection = new RedisConnection(ConfigurationOptions.Parse("localhost:6379"), NullLogger<RedisConnection>.Instance);
            _options = new MassiveJobsOptions { NamePrefix = $"test-{Guid.NewGuid():N}." };
            _queue = string.Format(_options.ImmediateQueueNameTemplate, 0);
            _db = await _connection.GetDatabaseAsync(default);
        }

        [TestCleanup]
        public async Task Cleanup()
        {
            if (_connection == null) return;

            // Without Redis, Init failed before the database was set: nothing to delete
            if (_db != null)
            {
                foreach (var queue in new[] { _queue, _options.FailedQueueName })
                {
                    await _db.KeyDeleteAsync(new[] { RedisKeys.Ready(queue), RedisKeys.Delayed(queue), RedisKeys.Schedule(queue) });
                }
            }

            await _connection.DisposeAsync();
        }

        private RedisMessagePublisher CreatePublisher() => new RedisMessagePublisher(_connection, _options);

        private static RawMessage Message(string body, DateTime? deliverAtUtc = null, string tag = "job", IDictionary<string, object> headers = null)
            => new RawMessage { TypeTag = tag, Body = Encoding.UTF8.GetBytes(body), DeliverAtUtc = deliverAtUtc, Headers = headers };

        private static Dictionary<string, string> Fields(StreamEntry entry)
            => entry.Values.ToDictionary(v => v.Name.ToString(), v => v.Value.ToString());

        [TestMethod]
        public async Task A_message_to_run_now_goes_to_the_ready_stream_with_its_tag_body_and_headers()
        {
            var headers = new Dictionary<string, object> { ["traceparent"] = "00-abc-def-01", ["massivejobs-periodic-job-id"] = "nightly" };

            await CreatePublisher().PublishAsync(_queue, new[] { Message("{\"A\":1}", headers: headers) });

            var entries = await _db.StreamRangeAsync(RedisKeys.Ready(_queue));
            Assert.HasCount(1, entries);
            CollectionAssert.AreEquivalent(new Dictionary<string, string>
            {
                ["t"] = "job",
                ["b"] = "{\"A\":1}",
                ["h:traceparent"] = "00-abc-def-01",
                ["h:massivejobs-periodic-job-id"] = "nightly"
            }, Fields(entries[0]));

            Assert.AreEqual(0, await _db.SortedSetLengthAsync(RedisKeys.Schedule(_queue)));
            Assert.AreEqual(0, await _db.StreamLengthAsync(RedisKeys.Delayed(_queue)));
        }

        [TestMethod]
        public async Task A_batch_keeps_its_order()
        {
            await CreatePublisher().PublishAsync(_queue, Enumerable.Range(1, 5).Select(i => Message($"{i}")).ToArray());

            var entries = await _db.StreamRangeAsync(RedisKeys.Ready(_queue));
            CollectionAssert.AreEqual(new[] { "1", "2", "3", "4", "5" }, entries.Select(e => Fields(e)["b"]).ToArray());
        }

        [TestMethod]
        public async Task A_delayed_message_waits_in_the_delayed_stream_with_its_delivery_time_in_the_schedule()
        {
            var deliverAt = DateTime.UtcNow.AddMinutes(5);

            await CreatePublisher().PublishAsync(_queue, new[] { Message("later", deliverAt) });

            Assert.AreEqual(0, await _db.StreamLengthAsync(RedisKeys.Ready(_queue)));

            var delayed = await _db.StreamRangeAsync(RedisKeys.Delayed(_queue));
            Assert.HasCount(1, delayed);
            Assert.AreEqual("later", Fields(delayed[0])["b"]);

            var schedule = await _db.SortedSetRangeByRankWithScoresAsync(RedisKeys.Schedule(_queue));
            Assert.HasCount(1, schedule);
            Assert.AreEqual(delayed[0].Id.ToString(), schedule[0].Element.ToString());
            Assert.AreEqual(new DateTimeOffset(deliverAt).ToUnixTimeMilliseconds(), (long)schedule[0].Score);
        }

        [TestMethod]
        public async Task A_message_whose_time_has_come_goes_to_the_ready_stream()
        {
            await CreatePublisher().PublishAsync(_queue, new[]
            {
                Message("past", DateTime.UtcNow.AddMinutes(-5)),
                Message("unix-epoch", new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                Message("later", DateTime.UtcNow.AddMinutes(5))
            });

            var ready = await _db.StreamRangeAsync(RedisKeys.Ready(_queue));
            CollectionAssert.AreEqual(new[] { "past", "unix-epoch" }, ready.Select(e => Fields(e)["b"]).ToArray());
            Assert.AreEqual(1, await _db.SortedSetLengthAsync(RedisKeys.Schedule(_queue)));
        }

        [TestMethod]
        public async Task An_unspecified_delivery_time_is_taken_as_utc()
        {
            var deliverAt = DateTime.SpecifyKind(DateTime.UtcNow.AddMinutes(5), DateTimeKind.Unspecified);

            await CreatePublisher().PublishAsync(_queue, new[] { Message("later", deliverAt) });

            var schedule = await _db.SortedSetRangeByRankWithScoresAsync(RedisKeys.Schedule(_queue));
            Assert.AreEqual(new DateTimeOffset(DateTime.SpecifyKind(deliverAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds(), (long)schedule[0].Score);
        }

        [TestMethod]
        public async Task A_local_delivery_time_is_converted_to_utc()
        {
            var deliverAtUtc = DateTime.UtcNow.AddMinutes(5);

            await CreatePublisher().PublishAsync(_queue, new[] { Message("later", deliverAtUtc.ToLocalTime()) });

            var schedule = await _db.SortedSetRangeByRankWithScoresAsync(RedisKeys.Schedule(_queue));
            Assert.AreEqual(new DateTimeOffset(deliverAtUtc).ToUnixTimeMilliseconds(), (long)schedule[0].Score);
        }

        [TestMethod]
        public void A_queues_keys_share_a_hash_slot_whatever_its_name()
        {
            Assert.AreEqual(12182, HashSlot("foo"), "CLUSTER KEYSLOT foo");

            foreach (var queue in new[] { _queue, "}odd{name}", "{", "}" })
            {
                var slots = new[] { RedisKeys.Ready(queue), RedisKeys.Delayed(queue), RedisKeys.Schedule(queue) }
                    .Select(k => HashSlot(k)).Distinct().ToArray();
                Assert.HasCount(1, slots, queue);
            }
        }

        /// <summary>Redis Cluster's slot of a key: CRC16 (XMODEM) of its hash tag if it has a non-empty one, else of the key.</summary>
        private static int HashSlot(string key)
        {
            var start = key.IndexOf('{');
            if (start >= 0)
            {
                var end = key.IndexOf('}', start + 1);
                if (end > start + 1) key = key.Substring(start + 1, end - start - 1);
            }

            ushort crc = 0;
            foreach (var b in Encoding.UTF8.GetBytes(key))
            {
                crc ^= (ushort)(b << 8);
                for (var i = 0; i < 8; i++) crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }

            return crc % 16384;
        }

        [TestMethod]
        public async Task Header_values_are_stored_as_text_and_null_ones_left_out()
        {
            var headers = new Dictionary<string, object>
            {
                ["massivejobs-unknown-since"] = 1796763695520L,
                ["bytes"] = Encoding.UTF8.GetBytes("utf-8"),
                ["none"] = null
            };

            await CreatePublisher().PublishAsync(_queue, new[] { Message("x", tag: null, headers: headers) });

            var fields = Fields((await _db.StreamRangeAsync(RedisKeys.Ready(_queue)))[0]);
            CollectionAssert.AreEquivalent(new Dictionary<string, string>
            {
                ["b"] = "x",
                ["h:massivejobs-unknown-since"] = "1796763695520",
                ["h:bytes"] = "utf-8"
            }, fields);
        }

        [TestMethod]
        public async Task A_batch_over_the_length_limit_is_refused_whole()
        {
            _options.MaxQueueLength = 3;
            var publisher = CreatePublisher();

            await publisher.PublishAsync(_queue, new[] { Message("1"), Message("2", DateTime.UtcNow.AddMinutes(5)) });

            var ex = await Assert.ThrowsAsync<RedisServerException>(() => publisher.PublishAsync(_queue, new[] { Message("3"), Message("4") }));
            StringAssert.Contains(ex.Message, "MASSIVEJOBS_QUEUE_FULL");

            Assert.AreEqual(1, await _db.StreamLengthAsync(RedisKeys.Ready(_queue)));
            Assert.AreEqual(1, await _db.SortedSetLengthAsync(RedisKeys.Schedule(_queue)));

            await publisher.PublishAsync(_queue, new[] { Message("3") });
            Assert.AreEqual(2, await _db.StreamLengthAsync(RedisKeys.Ready(_queue)));
        }

        [TestMethod]
        public async Task The_failed_queue_has_no_length_limit()
        {
            _options.MaxQueueLength = 1;

            await CreatePublisher().PublishAsync(_options.FailedQueueName, new[] { Message("1"), Message("2") });

            Assert.AreEqual(2, await _db.StreamLengthAsync(RedisKeys.Ready(_options.FailedQueueName)));
        }

        [TestMethod]
        public async Task Nothing_to_publish_sends_nothing()
        {
            await CreatePublisher().PublishAsync(_queue, Array.Empty<RawMessage>());

            Assert.IsFalse(await _db.KeyExistsAsync(RedisKeys.Ready(_queue)));
        }

        [TestMethod]
        public void A_server_older_than_8_8_is_refused()
        {
            var ex = Assert.Throws<NotSupportedException>(() => RedisConnection.CheckServerVersion(new Version(8, 6, 2), "redis:6379"));
            StringAssert.Contains(ex.Message, "Redis 8.6.2 on redis:6379 is too old");

            RedisConnection.CheckServerVersion(new Version(8, 8), "redis:6379");
            RedisConnection.CheckServerVersion(new Version(9, 0), "redis:6379");
        }

        [TestMethod]
        public async Task A_connect_that_reaches_no_server_fails_and_the_next_use_tries_again()
        {
            // abortConnect=false: StackExchange.Redis returns before any server is connected
            var connection = new RedisConnection(ConfigurationOptions.Parse("localhost:1,abortConnect=false,connectTimeout=200"),
                NullLogger<RedisConnection>.Instance);
            try
            {
                var ex = await Assert.ThrowsAsync<RedisConnectionException>(() => connection.GetDatabaseAsync(default));
                StringAssert.Contains(ex.Message, "localhost:1");

                await Assert.ThrowsAsync<RedisConnectionException>(() => connection.GetDatabaseAsync(default));
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }

        [TestMethod]
        public async Task A_disposed_connection_refuses_to_connect()
        {
            var connection = new RedisConnection(ConfigurationOptions.Parse("localhost:6379"), NullLogger<RedisConnection>.Instance);
            await connection.DisposeAsync();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => connection.GetDatabaseAsync(default));
        }
    }
}
