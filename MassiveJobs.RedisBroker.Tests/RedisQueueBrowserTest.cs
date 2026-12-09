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
    /// What <c>IFailedJobs</c> reads the failed queue with. Needs Redis 8.8+ on localhost:6379; each test has its own queue
    /// names and deletes its keys.
    /// </summary>
    [TestClass]
    public class RedisQueueBrowserTest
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
            _queue = _options.FailedQueueName;
            _db = await _connection.GetDatabaseAsync(default);
        }

        [TestCleanup]
        public async Task Cleanup()
        {
            if (_connection == null) return;

            if (_db != null)
            {
                await _db.KeyDeleteAsync(new[] { RedisKeys.Ready(_queue), RedisKeys.Delayed(_queue), RedisKeys.Schedule(_queue) });
            }

            await _connection.DisposeAsync();
        }

        private RedisQueueBrowser Browser => new RedisQueueBrowser(_connection);

        private RedisMessagePublisher Publisher => new RedisMessagePublisher(_connection, _options);

        private Task PublishAsync(params string[] bodies)
            => Publisher.PublishAsync(_queue, bodies.Select(b => new RawMessage { TypeTag = "job", Body = Encoding.UTF8.GetBytes(b) }).ToList());

        private static string Body(RawMessage message) => Encoding.UTF8.GetString(message.Body);

        private RedisKey Ready => RedisKeys.Ready(_queue);

        /// <summary>Browses up to <paramref name="maxCount"/> messages and returns their bodies, removing none.</summary>
        private async Task<List<string>> PeekAsync(int maxCount = int.MaxValue)
        {
            var bodies = new List<string>();
            await Browser.BrowseAsync(_queue, maxCount, (messages, remove) =>
            {
                bodies.AddRange(messages.Select(Body));
                return Task.CompletedTask;
            });
            return bodies;
        }

        [TestMethod]
        public async Task The_ready_count_is_the_ready_streams_length_without_the_delayed_messages()
        {
            Assert.AreEqual(0, await Browser.GetReadyCountAsync(_queue));

            await PublishAsync("a", "b");
            await Publisher.PublishAsync(_queue, new[]
            {
                new RawMessage { TypeTag = "job", Body = Encoding.UTF8.GetBytes("later"), DeliverAtUtc = DateTime.UtcNow.AddHours(1) }
            });

            Assert.AreEqual(2, await Browser.GetReadyCountAsync(_queue));
        }

        [TestMethod]
        public async Task A_browse_reads_up_to_max_count_from_the_head_in_order_with_tag_body_and_headers()
        {
            await Publisher.PublishAsync(_queue, new[]
            {
                new RawMessage
                {
                    TypeTag = "job", Body = Encoding.UTF8.GetBytes("a"),
                    Headers = new Dictionary<string, object> { ["massivejobs-error"] = "boom" }
                }
            });
            await PublishAsync("b", "c", "d");

            IReadOnlyList<RawMessage> browsed = null;
            await Browser.BrowseAsync(_queue, 3, (messages, remove) =>
            {
                browsed = messages;
                return Task.CompletedTask;
            });

            CollectionAssert.AreEqual(new[] { "a", "b", "c" }, browsed.Select(Body).ToArray());
            Assert.AreEqual("job", browsed[0].TypeTag);
            Assert.AreEqual("boom", browsed[0].Headers["massivejobs-error"]);
            Assert.AreEqual(4, await _db.StreamLengthAsync(Ready));
        }

        [TestMethod]
        public async Task A_browse_of_the_whole_queue_reads_it_in_pages()
        {
            var bodies = Enumerable.Range(0, 2500).Select(i => i.ToString()).ToArray();
            await PublishAsync(bodies);

            CollectionAssert.AreEqual(bodies, await PeekAsync());
            CollectionAssert.AreEqual(bodies.Take(RedisQueueBrowser.PageSize + 1).ToArray(), await PeekAsync(RedisQueueBrowser.PageSize + 1));
        }

        [TestMethod]
        public async Task A_browse_of_a_queue_that_doesnt_exist_finds_nothing_and_doesnt_create_it()
        {
            Assert.IsEmpty(await PeekAsync());
            Assert.IsFalse(await _db.KeyExistsAsync(Ready));
        }

        [TestMethod]
        public async Task Remove_deletes_only_the_messages_of_its_browse()
        {
            await PublishAsync("a", "b", "c", "d", "e");

            await Browser.BrowseAsync(_queue, int.MaxValue, async (messages, remove) =>
            {
                await remove(messages[1]);
                await remove(messages[3]);
                await remove(messages[3]); // twice: nothing more

                // A message of another browse: not one of this one's, though its tag is
                await Browser.BrowseAsync(_queue, 1, async (inner, removeInner) => await remove(inner[0]));
            });

            CollectionAssert.AreEqual(new[] { "a", "c", "e" }, await PeekAsync());
        }

        [TestMethod]
        public async Task Remove_also_deletes_the_reference_a_consumer_group_holds()
        {
            await PublishAsync("held");
            await RedisMessageConsumer.CreateGroupAsync(_db, _queue);
            await _db.StreamReadGroupAsync(Ready, RedisKeys.ConsumerGroup, "worker", StreamPosition.NewMessages, 1);

            await Browser.BrowseAsync(_queue, int.MaxValue, (messages, remove) => remove(messages.Single()));

            Assert.AreEqual(0, await _db.StreamLengthAsync(Ready));
            Assert.AreEqual(0, (await _db.StreamPendingAsync(Ready, RedisKeys.ConsumerGroup)).PendingMessageCount);
        }

        [TestMethod]
        public async Task A_message_published_during_a_browse_isnt_in_it()
        {
            await PublishAsync("a", "b");

            var browsed = new List<string>();
            await Browser.BrowseAsync(_queue, int.MaxValue, async (messages, remove) =>
            {
                await PublishAsync("published meanwhile");
                browsed.AddRange(messages.Select(Body));
            });

            CollectionAssert.AreEqual(new[] { "a", "b" }, browsed);
            Assert.AreEqual(3, await _db.StreamLengthAsync(Ready));
        }

        [TestMethod]
        public async Task A_purge_deletes_the_ready_messages_and_leaves_the_delayed_ones()
        {
            await PublishAsync(Enumerable.Range(0, 2500).Select(i => i.ToString()).ToArray());
            await Publisher.PublishAsync(_queue, new[]
            {
                new RawMessage { TypeTag = "job", Body = Encoding.UTF8.GetBytes("later"), DeliverAtUtc = DateTime.UtcNow.AddHours(1) }
            });

            Assert.AreEqual(2500, await Browser.PurgeAsync(_queue));

            Assert.AreEqual(0, await _db.StreamLengthAsync(Ready));
            Assert.AreEqual(1, await _db.SortedSetLengthAsync(RedisKeys.Schedule(_queue)));
            Assert.AreEqual(0, await Browser.PurgeAsync(_queue));
        }
    }
}
