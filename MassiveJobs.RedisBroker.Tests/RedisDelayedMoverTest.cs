using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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

        private RedisDelayedMover CreateMover(ILogger<RedisDelayedMover> logger = null)
            => new RedisDelayedMover(_connection, TimeProvider.System, logger ?? NullLogger<RedisDelayedMover>.Instance);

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

            var movers = Enumerable.Range(0, 4).Select(_ => CreateMover()).ToArray();
            var rounds = await Task.WhenAll(movers.Select(m => m.MoveDueAsync(_queue, default)));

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
                // At its time (give or take the clocks), and at most MaxWait (1 s) after it
                Assert.IsTrue(watch.Elapsed > TimeSpan.FromMilliseconds(300) && watch.Elapsed < TimeSpan.FromMilliseconds(2500), watch.Elapsed.ToString());

                cts.Cancel();
                await AssertStopsAsync(loop);
            }
        }

        [TestMethod]
        public async Task A_failed_round_is_logged_and_the_loop_goes_on()
        {
            // The schedule key holds another type: the script fails until it's fixed
            await _db.StringSetAsync(RedisKeys.Schedule(_queue), "not a sorted set");
            var logger = new Collector();

            using (var cts = new CancellationTokenSource())
            {
                var loop = CreateMover(logger).RunAsync(_queue, cts.Token);

                await WaitForAsync(() => Task.FromResult(logger.Has(2007)), 5000);
                Assert.IsTrue(logger.Has(2007), "the failure is logged");

                await _db.KeyDeleteAsync(RedisKeys.Schedule(_queue));
                await AddDelayedAsync("after the fix", -1000);

                await WaitForAsync(async () => await _db.StreamLengthAsync(RedisKeys.Ready(_queue)) == 1, 5000);
                Assert.AreEqual(1, await _db.StreamLengthAsync(RedisKeys.Ready(_queue)));

                cts.Cancel();
                await AssertStopsAsync(loop);
            }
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
            while (!await condition() && watch.ElapsedMilliseconds < timeoutMs)
            {
                await Task.Delay(20);
            }
        }

        private sealed class Collector : ILogger<RedisDelayedMover>
        {
            private readonly List<int> _events = new List<int>();

            public bool Has(int eventId)
            {
                lock (_events) return _events.Contains(eventId);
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
