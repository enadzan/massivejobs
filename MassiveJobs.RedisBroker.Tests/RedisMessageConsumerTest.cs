using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using StackExchange.Redis;

using MassiveJobs.Core;

namespace MassiveJobs.RedisBroker.Tests
{
    /// <summary>
    /// Needs Redis 8.8+ on localhost:6379. Each test has its own queue names (a prefix), and deletes its keys. Real time:
    /// Redis measures idle times by its own clock.
    /// </summary>
    [TestClass]
    public class RedisMessageConsumerTest
    {
        private RedisConnection _connection = null;
        private MassiveJobsOptions _options = null;
        private IDatabase _db = null;
        private string _queue = null;
        private readonly List<IMessageReceiver> _receivers = new List<IMessageReceiver>();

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
            foreach (var receiver in _receivers) await receiver.DisposeAsync();

            if (_connection == null) return;

            if (_db != null)
            {
                foreach (var queue in new[] { _queue, _options.FailedQueueName })
                {
                    await _db.KeyDeleteAsync(new[] { RedisKeys.Ready(queue), RedisKeys.Delayed(queue), RedisKeys.Schedule(queue) });
                }
            }

            await _connection.DisposeAsync();
        }

        private RedisMessagePublisher Publisher => new RedisMessagePublisher(_connection, _options);

        private RedisMessageConsumer CreateConsumer(RedisReceiverSettings settings = null)
        {
            var consumer = new RedisMessageConsumer(_connection, Publisher, _options, TimeProvider.System, NullLoggerFactory.Instance);
            if (settings != null) consumer.Settings = settings;
            return consumer;
        }

        private async Task<RedisMessageReceiver> CreateReceiverAsync(ushort prefetchCount = 10, RedisReceiverSettings settings = null)
        {
            var receiver = (RedisMessageReceiver)await CreateConsumer(settings)
                .CreateReceiverAsync(_queue, new ReceiverOptions { PrefetchCount = prefetchCount });
            _receivers.Add(receiver);
            return receiver;
        }

        private Task PublishAsync(params string[] bodies)
            => Publisher.PublishAsync(_queue, bodies.Select(b => new RawMessage { TypeTag = "job", Body = Encoding.UTF8.GetBytes(b) }).ToList());

        private static string Body(RawMessage message) => Encoding.UTF8.GetString(message.Body);

        /// <summary>The next message, or null if none arrives within <paramref name="timeoutMs"/>.</summary>
        private static async Task<RawMessage> ReceiveAsync(IMessageReceiver receiver, int timeoutMs = 5000)
        {
            using (var cts = new CancellationTokenSource(timeoutMs))
            {
                try
                {
                    return await receiver.Messages.ReadAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            }
        }

        private static async Task<List<RawMessage>> ReceiveManyAsync(IMessageReceiver receiver, int count, int timeoutMs = 5000)
        {
            var messages = new List<RawMessage>();
            while (messages.Count < count)
            {
                var message = await ReceiveAsync(receiver, timeoutMs);
                if (message == null) Assert.Fail($"Received {messages.Count} of {count} messages");
                messages.Add(message);
            }

            return messages;
        }

        private async Task<StreamPendingMessageInfo[]> PendingAsync()
            => await _db.StreamPendingMessagesAsync(RedisKeys.Ready(_queue), RedisKeys.ConsumerGroup, 100, RedisValue.Null);

        /// <summary>A consumer of an app that crashed: it read the message and never acknowledged it.</summary>
        private async Task<RedisValue> ReadAsDeadConsumerAsync(string body)
        {
            await PublishAsync(body);
            await RedisMessageConsumer.CreateGroupAsync(_db, _queue);
            var entries = await _db.StreamReadGroupAsync(RedisKeys.Ready(_queue), RedisKeys.ConsumerGroup, "dead", StreamPosition.NewMessages, 1);
            Assert.HasCount(1, entries);
            return entries[0].Id;
        }

        [TestMethod]
        public async Task A_message_published_before_the_first_receiver_is_delivered_with_its_tag_body_and_headers()
        {
            await Publisher.PublishAsync(_queue, new[]
            {
                new RawMessage
                {
                    TypeTag = "job", Body = Encoding.UTF8.GetBytes("{\"A\":1}"),
                    Headers = new Dictionary<string, object> { ["traceparent"] = "00-abc-def-01", ["massivejobs-unknown-since"] = 1234L }
                }
            });

            var receiver = await CreateReceiverAsync();
            var message = await ReceiveAsync(receiver);

            Assert.IsNotNull(message);
            Assert.AreEqual("job", message.TypeTag);
            Assert.AreEqual("{\"A\":1}", Body(message));
            Assert.AreEqual("00-abc-def-01", message.Headers["traceparent"]);
            Assert.AreEqual("1234", message.Headers["massivejobs-unknown-since"]);
            Assert.AreEqual(1UL, message.DeliveryTag);
        }

        [TestMethod]
        public async Task An_ack_deletes_the_message_and_a_multiple_ack_settles_every_message_up_to_its_tag()
        {
            await PublishAsync("1", "2", "3", "4");
            var receiver = await CreateReceiverAsync();
            var messages = await ReceiveManyAsync(receiver, 4);
            CollectionAssert.AreEqual(new[] { "1", "2", "3", "4" }, messages.Select(Body).ToArray());

            await receiver.AckAsync(messages[1].DeliveryTag);
            Assert.AreEqual(3, await _db.StreamLengthAsync(RedisKeys.Ready(_queue)));

            await receiver.AckAsync(messages[2].DeliveryTag, multiple: true);
            Assert.AreEqual(1, await _db.StreamLengthAsync(RedisKeys.Ready(_queue)));
            Assert.HasCount(1, await PendingAsync());

            // Settled tags are ignored, like an ack of a tag the receiver never delivered
            await receiver.AckAsync(messages[0].DeliveryTag);
            await receiver.AckAsync(99);

            await receiver.AckAsync(messages[3].DeliveryTag);
            Assert.AreEqual(0, await _db.StreamLengthAsync(RedisKeys.Ready(_queue)));
            Assert.IsEmpty(await PendingAsync());
        }

        [TestMethod]
        public async Task The_prefetch_count_limits_the_messages_held_until_some_are_settled()
        {
            await PublishAsync("1", "2", "3", "4", "5");
            var receiver = await CreateReceiverAsync(prefetchCount: 2);

            var first = await ReceiveManyAsync(receiver, 2);
            Assert.IsNull(await ReceiveAsync(receiver, 500));
            Assert.HasCount(2, await PendingAsync());

            await receiver.AckAsync(first[0].DeliveryTag);
            var third = await ReceiveAsync(receiver);
            Assert.AreEqual("3", Body(third));
            Assert.IsNull(await ReceiveAsync(receiver, 300));

            await receiver.AckAsync(third.DeliveryTag, multiple: true);
            CollectionAssert.AreEqual(new[] { "4", "5" }, (await ReceiveManyAsync(receiver, 2)).Select(Body).ToArray());
        }

        [TestMethod]
        public async Task A_message_published_to_an_idle_queue_arrives_within_the_poll_delay()
        {
            var receiver = await CreateReceiverAsync();

            // Long enough for the poll delay to grow to its longest
            Assert.IsNull(await ReceiveAsync(receiver, 2500));

            var watch = Stopwatch.StartNew();
            await PublishAsync("late");
            var message = await ReceiveAsync(receiver);
            watch.Stop();

            Assert.AreEqual("late", Body(message));
            Assert.IsTrue(watch.Elapsed < new RedisReceiverSettings().MaxPollDelay + TimeSpan.FromSeconds(1), watch.Elapsed.ToString());
        }

        [TestMethod]
        public async Task A_message_rejected_with_requeue_is_delivered_again_and_counts_as_a_delivery()
        {
            await PublishAsync("again");
            var receiver = await CreateReceiverAsync();
            var message = await ReceiveAsync(receiver);

            await receiver.RejectAsync(message.DeliveryTag, requeue: true);

            var again = await ReceiveAsync(receiver);
            Assert.AreEqual("again", Body(again));
            Assert.AreNotEqual(message.DeliveryTag, again.DeliveryTag);
            Assert.AreEqual(2, (await PendingAsync()).Single().DeliveryCount);
        }

        [TestMethod]
        public async Task A_message_rejected_without_requeue_goes_to_the_failed_queue()
        {
            await PublishAsync("bad");
            var receiver = await CreateReceiverAsync();
            var message = await ReceiveAsync(receiver);

            await receiver.RejectAsync(message.DeliveryTag, requeue: false);

            Assert.AreEqual(0, await _db.StreamLengthAsync(RedisKeys.Ready(_queue)));
            var failed = (await _db.StreamRangeAsync(RedisKeys.Ready(_options.FailedQueueName))).Single();
            Assert.AreEqual("bad", (string)failed["b"]);
            Assert.AreEqual("Rejected by the worker", (string)failed["h:massivejobs-error"]);
            Assert.AreEqual(_queue, (string)failed["h:massivejobs-original-queue"]);
        }

        [TestMethod]
        public async Task Disposing_returns_the_unsettled_messages_at_once_uncounted_and_removes_the_consumer()
        {
            await PublishAsync("done", "held");
            var first = await CreateReceiverAsync();
            var messages = await ReceiveManyAsync(first, 2);
            await first.AckAsync(messages[0].DeliveryTag);

            await first.DisposeAsync();
            CollectionAssert.DoesNotContain(await ConsumerNamesAsync(), first.ConsumerName);

            // Not after the claim idle time (30 s): the next read takes it
            var second = await CreateReceiverAsync();
            var message = await ReceiveAsync(second, 3000);
            Assert.AreEqual("held", Body(message));
            Assert.AreEqual(1, (await PendingAsync()).Single().DeliveryCount);
            CollectionAssert.AreEqual(new[] { second.ConsumerName }, await ConsumerNamesAsync());
        }

        private async Task<string[]> ConsumerNamesAsync()
            => (await _db.StreamConsumerInfoAsync(RedisKeys.Ready(_queue), RedisKeys.ConsumerGroup)).Select(c => c.Name).ToArray();

        [TestMethod]
        public async Task The_message_of_a_crashed_consumer_is_claimed_once_it_has_been_idle_long_enough()
        {
            var id = await ReadAsDeadConsumerAsync("orphan");
            var receiver = await CreateReceiverAsync();

            Assert.IsNull(await ReceiveAsync(receiver, 500), "held by the dead consumer, not idle long enough yet");

            // As if it had been idle for a minute
            await _db.ExecuteAsync("XCLAIM", RedisKeys.Ready(_queue), RedisKeys.ConsumerGroup, "dead", 0, id, "IDLE", 60000, "JUSTID");

            var message = await ReceiveAsync(receiver);
            Assert.AreEqual("orphan", Body(message));
            var pending = (await PendingAsync()).Single();
            Assert.AreEqual(receiver.ConsumerName, (string)pending.ConsumerName);
            Assert.AreEqual(2, pending.DeliveryCount);
        }

        [TestMethod]
        public async Task The_heartbeat_keeps_the_messages_a_receiver_holds_from_being_claimed()
        {
            var settings = new RedisReceiverSettings { ClaimIdleTime = TimeSpan.FromSeconds(1), HeartbeatInterval = TimeSpan.FromMilliseconds(200) };
            await PublishAsync("long job");

            var holder = await CreateReceiverAsync(settings: settings);
            var message = await ReceiveAsync(holder);
            Assert.IsNotNull(message);

            // Without the heartbeat either would claim it after a second (the holder's own reads too) and get it again
            var other = await CreateReceiverAsync(settings: settings);
            var claims = await Task.WhenAll(ReceiveAsync(other, 2500), ReceiveAsync(holder, 2500));
            Assert.IsNull(claims[0], "claimed by another receiver while its job runs");
            Assert.IsNull(claims[1], "delivered to the holder again while its job runs");
            var pending = (await PendingAsync()).Single();
            Assert.AreEqual(holder.ConsumerName, (string)pending.ConsumerName);
            Assert.AreEqual(1, pending.DeliveryCount);

            await holder.AckAsync(message.DeliveryTag);
            Assert.IsEmpty(await PendingAsync());
        }

        [TestMethod]
        public async Task A_message_delivered_too_many_times_goes_to_the_failed_queue()
        {
            var id = await ReadAsDeadConsumerAsync("crasher");
            // Delivered 20 times, and idle: the next claim would be the 21st delivery
            await _db.ExecuteAsync("XCLAIM", RedisKeys.Ready(_queue), RedisKeys.ConsumerGroup, "dead", 0, id,
                "IDLE", 60000, "RETRYCOUNT", RedisMessageReceiver.MaxDeliveries, "JUSTID");

            var receiver = await CreateReceiverAsync();

            await WaitForAsync(async () => await _db.StreamLengthAsync(RedisKeys.Ready(_options.FailedQueueName)) == 1, 5000);
            Assert.IsNull(await ReceiveAsync(receiver, 300));
            await WaitForAsync(async () => await _db.StreamLengthAsync(RedisKeys.Ready(_queue)) == 0, 5000);
            Assert.IsEmpty(await PendingAsync());

            var failed = (await _db.StreamRangeAsync(RedisKeys.Ready(_options.FailedQueueName))).Single();
            Assert.AreEqual("crasher", (string)failed["b"]);
            Assert.AreEqual("job", (string)failed["t"]);
            StringAssert.Contains((string)failed["h:massivejobs-error"], "Delivered too many times");
            Assert.AreEqual(_queue, (string)failed["h:massivejobs-original-queue"]);
        }

        [TestMethod]
        public async Task A_late_heartbeat_doesnt_deliver_a_held_message_to_its_receiver_again()
        {
            // No heartbeat within the claim idle time (a starved thread pool, a failing script): the receiver's own reads claim
            // the message back
            var settings = new RedisReceiverSettings { ClaimIdleTime = TimeSpan.FromSeconds(1), HeartbeatInterval = TimeSpan.FromHours(1) };
            await PublishAsync("long job");

            var holder = await CreateReceiverAsync(settings: settings);
            var message = await ReceiveAsync(holder);
            Assert.IsNotNull(message);

            Assert.IsNull(await ReceiveAsync(holder, 2500), "delivered to the worker a second time while it runs");

            await holder.AckAsync(message.DeliveryTag);
            Assert.IsEmpty(await PendingAsync());
            Assert.AreEqual(0, await _db.StreamLengthAsync(RedisKeys.Ready(_queue)));
        }

        [TestMethod]
        public async Task A_message_whose_ack_failed_is_returned_at_once_when_the_receiver_is_disposed()
        {
            await PublishAsync("unlucky");
            var first = await CreateReceiverAsync();
            var message = await ReceiveAsync(first);

            // The ack fails: the ready key holds another type for a moment
            var ready = RedisKeys.Ready(_queue);
            var aside = (RedisKey)((string)ready + ":aside");
            await _db.KeyRenameAsync(ready, aside);
            await _db.StringSetAsync(ready, "not a stream");
            await Assert.ThrowsAsync<RedisServerException>(() => first.AckAsync(message.DeliveryTag));
            await _db.KeyDeleteAsync(ready);
            await _db.KeyRenameAsync(aside, ready);

            await first.DisposeAsync();

            // Not after the claim idle time (30 s)
            var second = await CreateReceiverAsync();
            Assert.AreEqual("unlucky", Body(await ReceiveAsync(second, 3000)));
        }

        [TestMethod]
        public async Task A_failed_move_to_the_failed_queue_still_delivers_the_other_messages_of_the_read()
        {
            var id = await ReadAsDeadConsumerAsync("crasher");
            await _db.ExecuteAsync("XCLAIM", RedisKeys.Ready(_queue), RedisKeys.ConsumerGroup, "dead", 0, id,
                "IDLE", 60000, "RETRYCOUNT", RedisMessageReceiver.MaxDeliveries, "JUSTID");
            await PublishAsync("fine");

            // Publishing to the failed queue fails: its key holds another type
            await _db.StringSetAsync(RedisKeys.Ready(_options.FailedQueueName), "not a stream");

            var receiver = await CreateReceiverAsync();

            Assert.AreEqual("fine", Body(await ReceiveAsync(receiver)));
            using (var cts = new CancellationTokenSource(5000))
            {
                await Assert.ThrowsAsync<ReceiverLostException>(async () => await receiver.Messages.WaitToReadAsync(cts.Token));
            }
        }

        [TestMethod]
        public async Task A_message_delivered_fewer_times_than_the_limit_is_delivered()
        {
            var id = await ReadAsDeadConsumerAsync("still ok");
            await _db.ExecuteAsync("XCLAIM", RedisKeys.Ready(_queue), RedisKeys.ConsumerGroup, "dead", 0, id,
                "IDLE", 60000, "RETRYCOUNT", RedisMessageReceiver.MaxDeliveries - 1, "JUSTID");

            var receiver = await CreateReceiverAsync();

            Assert.AreEqual("still ok", Body(await ReceiveAsync(receiver)));
        }

        [TestMethod]
        public async Task A_receiver_delivers_the_delayed_messages_of_its_queue_when_their_time_comes()
        {
            var receiver = await CreateReceiverAsync();

            await Publisher.PublishAsync(_queue, new[]
            {
                new RawMessage { TypeTag = "job", Body = Encoding.UTF8.GetBytes("later"), DeliverAtUtc = DateTime.UtcNow.AddMilliseconds(300) }
            });

            Assert.AreEqual("later", Body(await ReceiveAsync(receiver)));
        }

        [TestMethod]
        public async Task A_deleted_queue_ends_the_messages_with_a_receiver_lost_exception()
        {
            var receiver = await CreateReceiverAsync();
            Assert.IsNull(await ReceiveAsync(receiver, 300));

            await _db.KeyDeleteAsync(RedisKeys.Ready(_queue));

            using (var cts = new CancellationTokenSource(5000))
            {
                await Assert.ThrowsAsync<ReceiverLostException>(async () =>
                {
                    while (await receiver.Messages.WaitToReadAsync(cts.Token)) receiver.Messages.TryRead(out _);
                });
            }
        }

        [TestMethod]
        public async Task Only_idle_consumers_without_messages_are_removed()
        {
            await PublishAsync("held");
            await RedisMessageConsumer.CreateGroupAsync(_db, _queue);
            await _db.StreamReadGroupAsync(RedisKeys.Ready(_queue), RedisKeys.ConsumerGroup, "with-message", StreamPosition.NewMessages, 1);
            await _db.StreamReadGroupAsync(RedisKeys.Ready(_queue), RedisKeys.ConsumerGroup, "without", StreamPosition.NewMessages, 1);

            await RedisMessageReceiver.RemoveIdleConsumersAsync(_db, _queue, TimeSpan.FromHours(1), null, NullLogger.Instance);
            CollectionAssert.AreEquivalent(new[] { "with-message", "without" }, await ConsumerNamesAsync());

            // Once it has been idle for 10 ms (Redis's clock)
            await WaitForAsync(async () =>
            {
                await RedisMessageReceiver.RemoveIdleConsumersAsync(_db, _queue, TimeSpan.FromMilliseconds(10), null, NullLogger.Instance);
                return !(await ConsumerNamesAsync()).Contains("without");
            }, 5000);
            CollectionAssert.AreEqual(new[] { "with-message" }, await ConsumerNamesAsync());

            // The named one goes whatever its idle time, but never with messages
            await RedisMessageReceiver.RemoveIdleConsumersAsync(_db, _queue, TimeSpan.FromHours(1), "with-message", NullLogger.Instance);
            CollectionAssert.AreEqual(new[] { "with-message" }, await ConsumerNamesAsync());
        }

        [TestMethod]
        public async Task Creating_the_group_again_keeps_its_position()
        {
            await PublishAsync("1");
            var receiver = await CreateReceiverAsync();
            await receiver.AckAsync((await ReceiveAsync(receiver)).DeliveryTag);

            await PublishAsync("2");
            var second = await CreateReceiverAsync();
            await receiver.DisposeAsync();

            Assert.AreEqual("2", Body(await ReceiveAsync(second)));
        }

        private static async Task WaitForAsync(Func<Task<bool>> condition, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (!await condition())
            {
                if (watch.ElapsedMilliseconds > timeoutMs) Assert.Fail($"Not true within {timeoutMs} ms");
                await Task.Delay(20);
            }
        }
    }
}
