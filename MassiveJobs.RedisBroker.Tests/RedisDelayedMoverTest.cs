using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using StackExchange.Redis;

using MassiveJobs.Core;

namespace MassiveJobs.RedisBroker.Tests
{
    /// <summary>
    /// Needs Redis 8.8+ on localhost:6379. Due messages are written straight into the schedule with a time in the past,
    /// so most tests don't wait; the loop test waits for real time (Redis delays by its own clock).
    /// </summary>
    [TestClass]
    public class RedisDelayedMoverTest
    {
        private RedisConnection _connection = null;
        private IDatabase _db = null;
        private string _queue = null;

        [TestInitialize]
        public async Task Init()
        {
            _connection = new RedisConnection(ConfigurationOptions.Parse("localhost:6379"), NullLogger<RedisConnection>.Instance);
            _queue = $"test-{Guid.NewGuid():N}.massivejobs.immediate.00";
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

        private RedisDelayedMover CreateMover(ILogger<RedisDelayedMover> logger = null, TimeProvider time = null, RedisConnection connection = null)
            => new RedisDelayedMover(connection ?? _connection, time ?? TimeProvider.System, logger ?? NullLogger<RedisDelayedMover>.Instance);

        /// <summary>A delayed message as the publisher stores it, due <paramref name="dueInMs"/> from the server's now.</summary>
        private async Task AddDelayedAsync(string body, long dueInMs, string tag = "job")
        {
            var now = await ServerNowMsAsync();
            var id = await _db.StreamAddAsync(RedisKeys.Delayed(_queue), new[]
            {
                new NameValueEntry("t", tag), new NameValueEntry("b", body), new NameValueEntry("h:traceparent", "00-abc-def-01")
            });
            await _db.SortedSetAddAsync(RedisKeys.Schedule(_queue), id, now + dueInMs);
        }

        private async Task<long> ServerNowMsAsync()
        {
            var time = await _db.ExecuteAsync("TIME");
            var parts = (RedisResult[])time;
            return (long)parts[0] * 1000 + (long)parts[1] / 1000;
        }

        private async Task<string[]> ReadyBodiesAsync()
            => (await _db.StreamRangeAsync(RedisKeys.Ready(_queue))).Select(e => e.Values.First(v => v.Name == "b").Value.ToString()).ToArray();

        [TestMethod]
        public async Task Due_messages_move_to_the_ready_stream_in_order_of_their_time_with_their_fields()
        {
            await AddDelayedAsync("second", -1000);
            await AddDelayedAsync("first", -2000);
            await AddDelayedAsync("later", 60_000);

            var (moved, nextDueIn) = await CreateMover().MoveDueAsync(_queue, default);

            Assert.AreEqual(2, moved);
            CollectionAssert.AreEqual(new[] { "first", "second" }, await ReadyBodiesAsync());

            var fields = (await _db.StreamRangeAsync(RedisKeys.Ready(_queue)))[0].Values.ToDictionary(v => v.Name.ToString(), v => v.Value.ToString());
            CollectionAssert.AreEquivalent(new Dictionary<string, string> { ["t"] = "job", ["b"] = "first", ["h:traceparent"] = "00-abc-def-01" }, fields);

            Assert.AreEqual(1, await _db.SortedSetLengthAsync(RedisKeys.Schedule(_queue)), "the later one waits");
            Assert.AreEqual(1, await _db.StreamLengthAsync(RedisKeys.Delayed(_queue)), "the moved ones are deleted from the delayed stream");

            Assert.IsNotNull(nextDueIn);
            Assert.IsTrue(nextDueIn > TimeSpan.FromSeconds(55) && nextDueIn <= TimeSpan.FromSeconds(60), nextDueIn.ToString());
        }

        [TestMethod]
        public async Task Nothing_waiting_moves_nothing_and_has_no_next_time()
        {
            var (moved, nextDueIn) = await CreateMover().MoveDueAsync(_queue, default);

            Assert.AreEqual(0, moved);
            Assert.IsNull(nextDueIn);
            Assert.IsFalse(await _db.KeyExistsAsync(RedisKeys.Ready(_queue)));
        }

        [TestMethod]
        public async Task A_round_moves_at_most_its_limit_and_says_more_are_due()
        {
            var due = RedisDelayedMover.MaxMovedPerRound + 3;
            for (var i = 0; i < due; i++) await AddDelayedAsync($"{i}", -1000);

            var mover = CreateMover();
            var first = await mover.MoveDueAsync(_queue, default);
            Assert.AreEqual(RedisDelayedMover.MaxMovedPerRound, first.Moved);
            Assert.AreEqual(TimeSpan.Zero, first.NextDueIn);

            var second = await mover.MoveDueAsync(_queue, default);
            Assert.AreEqual(3, second.Moved);
            Assert.IsNull(second.NextDueIn);
            Assert.AreEqual(due, await _db.StreamLengthAsync(RedisKeys.Ready(_queue)));
        }

        [TestMethod]
        public async Task An_id_without_its_delayed_entry_is_dropped_from_the_schedule()
        {
            await _db.SortedSetAddAsync(RedisKeys.Schedule(_queue), "1-1", 1);

            var (moved, _) = await CreateMover().MoveDueAsync(_queue, default);

            Assert.AreEqual(0, moved);
            Assert.AreEqual(0, await _db.SortedSetLengthAsync(RedisKeys.Schedule(_queue)));
        }

        [TestMethod]
        public async Task Movers_of_several_apps_move_each_message_once()
        {
            for (var i = 0; i < 300; i++) await AddDelayedAsync($"{i}", -1000);

            // Each "app" has its own connection, so the scripts really arrive at once
            var connections = Enumerable.Range(0, 4)
                .Select(_ => new RedisConnection(ConfigurationOptions.Parse("localhost:6379"), NullLogger<RedisConnection>.Instance)).ToArray();
            (int Moved, TimeSpan? NextDueIn)[] rounds;
            try
            {
                rounds = await Task.WhenAll(connections.Select(c => CreateMover(connection: c).MoveDueAsync(_queue, default)));
            }
            finally
            {
                foreach (var connection in connections) await connection.DisposeAsync();
            }

            Assert.AreEqual(300, rounds.Sum(r => r.Moved));
            Assert.AreEqual(300, await _db.StreamLengthAsync(RedisKeys.Ready(_queue)));
            CollectionAssert.AreEquivalent(Enumerable.Range(0, 300).Select(i => $"{i}").ToArray(), await ReadyBodiesAsync());
        }

        [TestMethod]
        public async Task The_loop_moves_a_published_message_at_its_time_and_stops_when_cancelled()
        {
            var publisher = new RedisMessagePublisher(_connection, new MassiveJobsOptions());
            var queue = _queue;

            using (var cts = new CancellationTokenSource())
            {
                var loop = CreateMover().RunAsync(queue, cts.Token);

                var watch = Stopwatch.StartNew();
                await publisher.PublishAsync(queue, new[]
                {
                    new RawMessage { TypeTag = "job", Body = Encoding.UTF8.GetBytes("soon"), DeliverAtUtc = DateTime.UtcNow.AddMilliseconds(500) }
                });

                await WaitForAsync(async () => await _db.StreamLengthAsync(RedisKeys.Ready(queue)) == 1, 5000);
                watch.Stop();

                CollectionAssert.AreEqual(new[] { "soon" }, await ReadyBodiesAsync());
                // Not before its time (give or take the clocks); the upper bound only catches a loop that doesn't move it
                Assert.IsTrue(watch.Elapsed > TimeSpan.FromMilliseconds(300) && watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());

                cts.Cancel();
                await AssertStopsAsync(loop);
            }
        }

        [TestMethod]
        public async Task A_failure_is_a_warning_once_then_debug_until_a_round_works_again()
        {
            // The schedule key holds another type: every round fails until it's fixed
            await _db.StringSetAsync(RedisKeys.Schedule(_queue), "not a sorted set");
            var logger = new Collector();
            var time = new TimerCountingTime();

            using (var cts = new CancellationTokenSource())
            {
                var loop = CreateMover(logger, time).RunAsync(_queue, cts.Token);

                // Each round ends with a wait on the fake clock: wait for its timer (a timer created after an advance would
                // wait for the next one), then let the next round run
                for (var rounds = 1; rounds <= 3; rounds++)
                {
                    await WaitForAsync(() => Task.FromResult(time.Timers == rounds), 5000);
                    if (rounds == 3) await _db.KeyDeleteAsync(RedisKeys.Schedule(_queue));
                    time.Advance(RedisDelayedMover.RetryDelay);
                }

                await WaitForAsync(() => Task.FromResult(time.Timers == 4), 5000);
                await _db.StringSetAsync(RedisKeys.Schedule(_queue), "broken again");
                time.Advance(RedisDelayedMover.MaxWait);
                await WaitForAsync(() => Task.FromResult(time.Timers == 5), 5000);

                CollectionAssert.AreEqual(new[] { 2007, 2008, 2008, 2009, 2007 }, logger.Events(2007, 2008, 2009));

                cts.Cancel();
                await AssertStopsAsync(loop);
            }
        }

        [TestMethod]
        public async Task Cancelling_stops_the_loop_at_once_while_redis_is_unreachable()
        {
            // A non-routable address: the connect hangs until its timeout (or fails at once where the network refuses it)
            var unreachable = new RedisConnection(ConfigurationOptions.Parse("10.255.255.1:6379,connectTimeout=10000"),
                NullLogger<RedisConnection>.Instance);
            try
            {
                using (var cts = new CancellationTokenSource())
                {
                    var loop = CreateMover(connection: unreachable).RunAsync(_queue, cts.Token);
                    await Task.Delay(200);

                    var watch = Stopwatch.StartNew();
                    cts.Cancel();
                    await AssertStopsAsync(loop);
                    Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(1), $"stopped after {watch.Elapsed}");
                }
            }
            finally
            {
                await unreachable.DisposeAsync();
            }
        }

        [TestMethod]
        public async Task An_invalid_id_in_the_schedule_is_dropped_and_the_others_still_move()
        {
            await _db.SortedSetAddAsync(RedisKeys.Schedule(_queue), "not-a-stream-id", 1);
            await AddDelayedAsync("valid", -1000);

            var (moved, _) = await CreateMover().MoveDueAsync(_queue, default);

            Assert.AreEqual(1, moved);
            CollectionAssert.AreEqual(new[] { "valid" }, await ReadyBodiesAsync());
            Assert.AreEqual(0, await _db.SortedSetLengthAsync(RedisKeys.Schedule(_queue)));
        }

        /// <summary>The loop returns (not throws) soon after its token is cancelled. Not Task.WaitAsync: net481 lacks it.</summary>
        private static async Task AssertStopsAsync(Task loop)
        {
            var finished = await Task.WhenAny(loop, Task.Delay(5000));
            Assert.AreSame(loop, finished, "the loop stops when cancelled");
            await loop;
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

        /// <summary>A fake clock that counts the timers created on it (each wait of the loop creates one).</summary>
        private sealed class TimerCountingTime : FakeTimeProvider
        {
            private int _timers;

            public int Timers => Volatile.Read(ref _timers);

            public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
            {
                var timer = base.CreateTimer(callback, state, dueTime, period);
                Interlocked.Increment(ref _timers);
                return timer;
            }
        }

        private sealed class Collector : ILogger<RedisDelayedMover>
        {
            private readonly List<int> _events = new List<int>();

            public bool Has(int eventId)
            {
                lock (_events) return _events.Contains(eventId);
            }

            public int Count(params int[] eventIds)
            {
                lock (_events) return _events.Count(eventIds.Contains);
            }

            public int[] Events(params int[] eventIds)
            {
                lock (_events) return _events.Where(eventIds.Contains).ToArray();
            }

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                lock (_events) _events.Add(eventId.Id);
            }
        }
    }
}
