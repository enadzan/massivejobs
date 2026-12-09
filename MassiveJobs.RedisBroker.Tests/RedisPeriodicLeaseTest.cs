using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using StackExchange.Redis;

using MassiveJobs.Core;

namespace MassiveJobs.RedisBroker.Tests
{
    /// <summary>
    /// The periodic queue's lease: one receiver of all apps reads it at a time, like RabbitMQ's single active consumer.
    /// Needs Redis 8.8+ on localhost:6379; real time (the lease expires by Redis's clock).
    /// </summary>
    [TestClass]
    public class RedisPeriodicLeaseTest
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
            _queue = _options.PeriodicQueueName;
            _db = await _connection.GetDatabaseAsync(default);
        }

        [TestCleanup]
        public async Task Cleanup()
        {
            foreach (var receiver in _receivers) await receiver.DisposeAsync();

            if (_connection == null) return;

            if (_db != null)
            {
                var immediate = string.Format(_options.ImmediateQueueNameTemplate, 0);
                foreach (var queue in new[] { _queue, immediate, _options.FailedQueueName })
                {
                    await _db.KeyDeleteAsync(new[] { RedisKeys.Ready(queue), RedisKeys.Delayed(queue), RedisKeys.Schedule(queue), RedisKeys.Lease(queue) });
                }
            }

            await _connection.DisposeAsync();
        }

        private RedisMessagePublisher Publisher => new RedisMessagePublisher(_connection, _options);

        private async Task<RedisMessageReceiver> CreateReceiverAsync(string queue = null, ushort prefetchCount = 10, RedisReceiverSettings settings = null)
        {
            var consumer = new RedisMessageConsumer(_connection, Publisher, _options, TimeProvider.System, NullLoggerFactory.Instance);
            if (settings != null) consumer.Settings = settings;

            var receiver = (RedisMessageReceiver)await consumer.CreateReceiverAsync(queue ?? _queue, new ReceiverOptions { PrefetchCount = prefetchCount });
            _receivers.Add(receiver);
            return receiver;
        }

        private Task PublishAsync(params string[] bodies) => PublishToAsync(_queue, bodies);

        private Task PublishToAsync(string queue, params string[] bodies)
            => Publisher.PublishAsync(queue, bodies.Select(b => new RawMessage { TypeTag = "job", Body = Encoding.UTF8.GetBytes(b) }).ToList());

        private static string Body(RawMessage message) => Encoding.UTF8.GetString(message.Body);

        private async Task<string> LeaseHolderAsync() => await _db.StringGetAsync(RedisKeys.Lease(_queue));

        private async Task<RedisMessageReceiver> CreateHolderAsync(RedisReceiverSettings settings = null, ushort prefetchCount = 10)
        {
            var receiver = await CreateReceiverAsync(prefetchCount: prefetchCount, settings: settings);
            await WaitForAsync(async () => await LeaseHolderAsync() == receiver.ConsumerName, 5000);
            return receiver;
        }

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

        [TestMethod]
        public async Task Only_the_receiver_that_holds_the_lease_gets_messages()
        {
            var holder = await CreateHolderAsync();
            var standby = await CreateReceiverAsync();

            await PublishAsync("a", "b", "c", "d", "e");

            var bodies = new List<string>();
            for (var i = 0; i < 5; i++)
            {
                var message = await ReceiveAsync(holder);
                Assert.IsNotNull(message, $"Received {i} of 5");
                bodies.Add(Body(message));
                await holder.AckAsync(message.DeliveryTag);
            }

            CollectionAssert.AreEqual(new[] { "a", "b", "c", "d", "e" }, bodies);
            Assert.IsNull(await ReceiveAsync(standby, 1500));
            Assert.AreEqual(holder.ConsumerName, await LeaseHolderAsync());
        }

        [TestMethod]
        public async Task Disposing_the_holder_hands_the_queue_and_its_unacknowledged_messages_over_at_once()
        {
            var holder = await CreateHolderAsync();
            var standby = await CreateReceiverAsync();

            await PublishAsync("held");
            Assert.AreEqual("held", Body(await ReceiveAsync(holder)));

            await holder.DisposeAsync();

            var watch = Stopwatch.StartNew();
            var message = await ReceiveAsync(standby);
            Assert.IsNotNull(message);
            Assert.AreEqual("held", Body(message));
            Assert.IsLessThan(3000, watch.ElapsedMilliseconds); // the lease time is 30 s: released, not expired
            Assert.AreEqual(standby.ConsumerName, await LeaseHolderAsync());
        }

        [TestMethod]
        public async Task Disposing_the_receiver_releases_the_lease()
        {
            var holder = await CreateHolderAsync();

            await holder.DisposeAsync();

            Assert.IsFalse(await _db.KeyExistsAsync(RedisKeys.Lease(_queue)));
        }

        [TestMethod]
        public async Task The_lease_of_a_crashed_holder_runs_out_and_a_standby_takes_over()
        {
            await PublishAsync("waiting");
            await _db.StringSetAsync(RedisKeys.Lease(_queue), "crashed", TimeSpan.FromMilliseconds(1500));

            var standby = await CreateReceiverAsync();

            Assert.IsNull(await ReceiveAsync(standby, 500));

            var message = await ReceiveAsync(standby);
            Assert.IsNotNull(message);
            Assert.AreEqual("waiting", Body(message));
            Assert.AreEqual(standby.ConsumerName, await LeaseHolderAsync());
        }

        [TestMethod]
        public async Task A_holder_whose_lease_another_receiver_took_is_lost()
        {
            var holder = await CreateHolderAsync();

            await _db.StringSetAsync(RedisKeys.Lease(_queue), "other", TimeSpan.FromMinutes(1));
            await PublishAsync("not for the old holder");

            using (var cts = new CancellationTokenSource(5000))
            {
                await Assert.ThrowsAsync<ReceiverLostException>(async () =>
                {
                    while (await holder.Messages.WaitToReadAsync(cts.Token))
                    {
                        holder.Messages.TryRead(out var message);
                        Assert.Fail($"Received {Body(message)} without the lease");
                    }
                });
            }
        }

        [TestMethod]
        public async Task A_holder_that_lost_the_lease_doesnt_hand_out_the_runs_it_had_read()
        {
            var holder = await CreateHolderAsync();

            await PublishAsync("a", "b", "c", "d", "e");
            await WaitForAsync(async () => (await _db.StreamPendingAsync(RedisKeys.Ready(_queue), RedisKeys.ConsumerGroup)).PendingMessageCount == 5, 5000);

            await _db.StringSetAsync(RedisKeys.Lease(_queue), "other", TimeSpan.FromMinutes(1));

            // The reader completes only once nothing is left to read: the runs it had read aren't handed to the worker
            var completion = holder.Messages.Completion;
            Assert.AreSame(completion, await Task.WhenAny(completion, Task.Delay(5000)), "The messages read before the lease was lost are still handed out");
            await Assert.ThrowsAsync<ReceiverLostException>(() => completion);

            // They go back with the dispose, and the next holder gets them at once
            await holder.DisposeAsync();
            await _db.KeyDeleteAsync(RedisKeys.Lease(_queue));

            var next = await CreateReceiverAsync();
            var bodies = new List<string>();
            for (var i = 0; i < 5; i++)
            {
                var message = await ReceiveAsync(next, 3000);
                Assert.IsNotNull(message, $"Received {i} of 5");
                bodies.Add(Body(message));
            }

            CollectionAssert.AreEquivalent(new[] { "a", "b", "c", "d", "e" }, bodies);
        }

        [TestMethod]
        public async Task Disposing_releases_the_lease_even_when_returning_the_messages_fails()
        {
            var holder = await CreateHolderAsync();
            await PublishAsync("held");
            Assert.AreEqual("held", Body(await ReceiveAsync(holder)));

            // Returning it fails: the ready key holds another type for a moment
            var ready = RedisKeys.Ready(_queue);
            var aside = (RedisKey)((string)ready + ":aside");
            await _db.KeyRenameAsync(ready, aside);
            await _db.StringSetAsync(ready, "not a stream");
            try
            {
                await holder.DisposeAsync();

                Assert.IsFalse(await _db.KeyExistsAsync(RedisKeys.Lease(_queue)));
            }
            finally
            {
                await _db.KeyDeleteAsync(ready);
                await _db.KeyRenameAsync(aside, ready);
            }
        }

        [TestMethod]
        public async Task The_heartbeat_keeps_the_lease_while_the_prefetch_count_is_full()
        {
            // A full prefetch count stops the reads, so only the heartbeat renews the lease
            var settings = new RedisReceiverSettings { LeaseTime = TimeSpan.FromSeconds(2), HeartbeatInterval = TimeSpan.FromMilliseconds(200) };
            var holder = await CreateHolderAsync(settings, prefetchCount: 1);

            await PublishAsync("running");
            Assert.AreEqual("running", Body(await ReceiveAsync(holder)));

            var standby = await CreateReceiverAsync(settings: settings);
            await PublishAsync("next");

            Assert.IsNull(await ReceiveAsync(standby, 3000)); // over the lease time: renewed meanwhile
            Assert.AreEqual(holder.ConsumerName, await LeaseHolderAsync());
        }

        [TestMethod]
        public async Task Other_queues_have_no_lease()
        {
            var immediate = string.Format(_options.ImmediateQueueNameTemplate, 0);
            var first = await CreateReceiverAsync(immediate, prefetchCount: 1);
            var second = await CreateReceiverAsync(immediate, prefetchCount: 1);

            await PublishToAsync(immediate, "a", "b", "c");

            // Prefetch 1: each holds one message, so both read
            Assert.IsNotNull(await ReceiveAsync(first));
            Assert.IsNotNull(await ReceiveAsync(second));
            Assert.IsFalse(await _db.KeyExistsAsync(RedisKeys.Lease(immediate)));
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
