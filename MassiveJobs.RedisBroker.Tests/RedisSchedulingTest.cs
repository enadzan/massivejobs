using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core;

namespace MassiveJobs.RedisBroker.Tests
{
    /// <summary>
    /// Apps on Redis through UseRedis, like RabbitMqSchedulingTest: delayed delivery, failed jobs, and periodic jobs
    /// chained as delayed messages, with several apps sharing the queues (the periodic queue's lease). Each test uses its
    /// own name prefix, so queues don't mix. Needs Redis 8.8+ on localhost:6379.
    /// </summary>
    [TestClass]
    public class RedisSchedulingTest
    {
        private static int _performCount;
        private static int _otherCount;

        // A new prefix for each test: runs left in the broker by an earlier test (or test run) would come due at once.
        private string _prefix;

        [TestInitialize]
        public void TestInit()
        {
            _performCount = 0;
            _otherCount = 0;
            _prefix = $"t{Guid.NewGuid():N}.".Substring(0, 10) + ".";
        }

        [TestCleanup]
        public async Task TestCleanup()
        {
            MassiveJobsMediator.Deinitialize();

            var options = new MassiveJobsOptions { NamePrefix = _prefix };
            await using var connection = await ConnectionMultiplexer.ConnectAsync("localhost:6379");
            var db = connection.GetDatabase();
            foreach (var queue in new[]
                     {
                         string.Format(options.ImmediateQueueNameTemplate, 0), string.Format(options.LongRunningQueueNameTemplate, 0),
                         options.PeriodicQueueName, options.FailedQueueName
                     })
            {
                await db.KeyDeleteAsync(new[] { RedisKeys.Ready(queue), RedisKeys.Delayed(queue), RedisKeys.Schedule(queue), RedisKeys.Lease(queue) });
            }
        }

        /// <summary>
        /// One app: its own service provider and workers. Not the static mediator, so several can run at once.
        /// </summary>
        internal sealed class App : IAsyncDisposable
        {
            private readonly ServiceProvider _services;

            public App(string prefix, Action<MassiveJobsBuilder> configure = null, Action<MassiveJobsOptions> configureOptions = null)
            {
                var services = new ServiceCollection();
                services.AddLogging();

                var builder = services
                    .AddMassiveJobs(o =>
                    {
                        o.NamePrefix = prefix;
                        o.ImmediateWorkersCount = 1;
                        o.LongRunningWorkersCount = 1;
                        configureOptions?.Invoke(o);
                    })
                    .WithJobsFromAssembly(typeof(RedisSchedulingTest).Assembly)
                    .UseRedis();
                configure?.Invoke(builder);

                _services = services.BuildServiceProvider();
            }

            public IJobPublisher Publisher => _services.GetRequiredService<IJobPublisher>();

            public MassiveJobsOptions Options => _services.GetRequiredService<MassiveJobsOptions>();

            public IMessagePublisher MessagePublisher => _services.GetRequiredService<IMessagePublisher>();

            public IFailedJobs FailedJobs => _services.GetRequiredService<IFailedJobs>();

            public Task StartAsync() => _services.GetRequiredService<IWorkerCoordinator>().StartAsync();

            public async ValueTask DisposeAsync()
            {
                await _services.GetRequiredService<IWorkerCoordinator>().StopAsync();
                await _services.DisposeAsync();
            }
        }

        [TestMethod]
        public async Task Unknown_job_tag_waits_then_goes_to_the_failed_queue()
        {
            // If the unknown-since header didn't survive the broker, the message would be delayed forever.
            await using var app = new App(_prefix, configureOptions: s => s.UnknownJobTimeout = TimeSpan.FromSeconds(2));
            await app.StartAsync();

            var immediateQueue = string.Format(app.Options.ImmediateQueueNameTemplate, 0);
            await app.MessagePublisher.PublishAsync(immediateQueue, new[]
            {
                new RawMessage { TypeTag = "no-such-job", Body = System.Text.Encoding.UTF8.GetBytes("{}"), IsPersistent = true }
            });

            var stopwatch = Stopwatch.StartNew();
            while (await CountAsync(app.Options.FailedQueueName) == 0 && stopwatch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(200);

            Assert.AreEqual(1u, await CountAsync(app.Options.FailedQueueName), "in the failed queue after the timeout");
            Assert.IsTrue(stopwatch.Elapsed >= TimeSpan.FromSeconds(1.5), $"not failed at once: {stopwatch.Elapsed}");
            Assert.AreEqual(0u, await CountAsync(immediateQueue));

            var failed = (await app.FailedJobs.PeekAsync()).Single();
            Assert.AreEqual("no-such-job", failed.JobTag);
            Assert.AreEqual(immediateQueue, failed.OriginalQueue);
            StringAssert.Contains(failed.Error, "isn't registered");
        }

        [TestMethod]
        public async Task A_job_run_links_to_the_trace_that_published_it()
        {
            // .NET Framework's default is hierarchical ids, which don't propagate; OpenTelemetry's SDK sets W3C like this.
            Activity.DefaultIdFormat = ActivityIdFormat.W3C;
            Activity.ForceDefaultIdFormat = true;

            var runs = new System.Collections.Concurrent.ConcurrentQueue<Activity>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == MassiveJobsTelemetry.ActivitySourceName || source.Name == "MassiveJobs.RedisTests",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (activity.Source.Name == MassiveJobsTelemetry.ActivitySourceName) runs.Enqueue(activity);
                }
            };
            ActivitySource.AddActivityListener(listener);

            await using var app = new App(_prefix);
            await app.StartAsync();

            using var source = new ActivitySource("MassiveJobs.RedisTests");
            ActivityContext publishedBy;
            using (var request = source.StartActivity("request"))
            {
                publishedBy = request.Context;
                await app.Publisher.PublishAsync<CountingJob>();
            }

            var stopwatch = Stopwatch.StartNew();
            while (runs.IsEmpty && stopwatch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(100);

            var link = runs.Single().Links.Single().Context;
            Assert.AreEqual(publishedBy.TraceId, link.TraceId);
            Assert.AreEqual(publishedBy.SpanId, link.SpanId);
        }

        [TestMethod]
        public async Task Failed_jobs_can_be_peeked_many_times_and_requeued()
        {
            FlakyJob.Succeed = false;

            await using var app = new App(_prefix, configureOptions: o => o.MaxRetries = 0);
            await app.StartAsync();

            await app.Publisher.PublishAsync<FlakyJob>();

            var stopwatch = Stopwatch.StartNew();
            while (await app.FailedJobs.CountAsync() == 0 && stopwatch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(100);
            Assert.AreEqual(1L, await app.FailedJobs.CountAsync());

            // More than the delivery limit (20): a browse doesn't deliver, so nothing is moved or dropped.
            for (var i = 0; i < 25; i++)
            {
                var failed = (await app.FailedJobs.PeekAsync()).Single();
                Assert.AreEqual(typeof(FlakyJob), failed.Job.JobType);
                StringAssert.Contains(failed.Error, "flaky");
            }

            FlakyJob.Succeed = true;
            Assert.AreEqual(1, await app.FailedJobs.RequeueAsync());

            stopwatch.Restart();
            while (_performCount == 0 && stopwatch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(100);
            Assert.AreEqual(1, _performCount);
            Assert.AreEqual(0L, await app.FailedJobs.CountAsync());
        }

        [TestMethod]
        public async Task Job_of_a_newer_version_runs_once_the_new_version_runs()
        {
            const int jobs = 10;

            // A rolling deploy. The old version consumes the jobs only the new version knows, and delays them.
            await using (var oldVersion = new App(_prefix))
            {
                await oldVersion.StartAsync();

                await using (var publisher = new App(_prefix, b => b.WithJob<NewVersionJob>("new-version-job")))
                {
                    for (var i = 0; i < jobs; i++) await publisher.Publisher.PublishAsync<NewVersionJob, int>(1);
                }

                await Task.Delay(1000);
                Assert.AreEqual(0, _performCount);
            }

            // The new version takes over; the delayed jobs come back (after 5 s) and run once each.
            await using var newVersion = new App(_prefix, b => b.WithJob<NewVersionJob>("new-version-job"));
            await newVersion.StartAsync();

            var stopwatch = Stopwatch.StartNew();
            while (_performCount < jobs && stopwatch.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(100);
            await Task.Delay(500);

            Assert.AreEqual(jobs, _performCount);
            Assert.AreEqual(0u, await CountAsync(newVersion.Options.FailedQueueName));
        }

        private static async Task<uint> CountAsync(string queue)
        {
            await using var connection = await ConnectionMultiplexer.ConnectAsync("localhost:6379");
            return (uint)await connection.GetDatabase().StreamLengthAsync(RedisKeys.Ready(queue));
        }

        [TestMethod]
        public async Task Scheduled_job_runs_at_its_time()
        {
            await using var app = new App(_prefix);
            await app.StartAsync();

            var stopwatch = Stopwatch.StartNew();
            await app.Publisher.PublishAsync<CountingJob>(TimeSpan.FromSeconds(3));

            await Task.Delay(2800);
            Assert.AreEqual(0, _performCount, "must not run early");

            while (_performCount == 0 && stopwatch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50);

            Assert.AreEqual(1, _performCount);
            Assert.IsTrue(stopwatch.Elapsed >= TimeSpan.FromSeconds(2.95), $"ran after {stopwatch.Elapsed}");
            // The mover moves it at its time; an idle receiver reads at most 1 s later (it polls)
            Assert.IsTrue(stopwatch.Elapsed < TimeSpan.FromSeconds(4.5), $"ran late: {stopwatch.Elapsed}");
        }

        [TestMethod]
        public async Task Periodic_job_runs_once_per_period_with_several_apps()
        {
            // Three apps with the same definition: each seeds the runs, one at a time consumes the periodic queue.
            void Define(MassiveJobsBuilder b) => b.WithJob<EverySecondJob>();

            await using var app1 = new App(_prefix, Define);
            await using var app2 = new App(_prefix, Define);
            await using var app3 = new App(_prefix, Define);
            await Task.WhenAll(app1.StartAsync(), app2.StartAsync(), app3.StartAsync());

            // Counted from the first run (it can come up to about 2 s late), over a fixed window
            await WaitForFirstRunAsync();
            var first = _performCount;
            await Task.Delay(TimeSpan.FromSeconds(5.5));
            var runs = _performCount - first;

            Assert.IsTrue(runs >= 4 && runs <= 6, $"expected 4-6 runs in 5.5 s, got {runs}");
        }

        [TestMethod]
        public async Task App_without_periodic_jobs_does_not_consume_the_periodic_queue()
        {
            // Started first, an app that runs workers but defines no periodic jobs would become the active consumer of
            // the periodic queue and drop every run as unknown. It runs only a long-running worker: it doesn't register
            // the periodic job's class, so on the immediate queue it would delay the job's runs (an unknown tag).
            await using var withoutPeriodic = new App(_prefix, configureOptions: s => s.ImmediateWorkersCount = 0);
            await withoutPeriodic.StartAsync();
            await Task.Delay(500);

            await using var withPeriodic = new App(_prefix, b => b.WithJob<EverySecondJob>());
            await withPeriodic.StartAsync();

            await WaitForRunsAsync(() => _performCount, 2, "the periodic job should run each second");
        }

        [TestMethod]
        public async Task Removed_periodic_job_stops_running()
        {
            await using (var before = new App(_prefix, b => b.WithJob<RemovedJobV1>().WithJob<KeptJob>()))
            {
                await before.StartAsync();
                await WaitForFirstRunAsync();
            }

            // The next run of "removed" is still in the broker. The new version still has the job, without the attribute.
            var runsBefore = _performCount;
            var otherBefore = _otherCount;

            await using var after = new App(_prefix, b => b.WithJob<RemovedJobV2>().WithJob<KeptJob>());
            await after.StartAsync();
            await WaitForRunsAsync(() => _otherCount, otherBefore + 2, "the kept job goes on");

            Assert.AreEqual(runsBefore, _performCount, "a job whose attribute was removed must not run again");
        }

        [TestMethod]
        public async Task Changed_periodic_job_runs_only_in_its_new_version()
        {
            await using (var before = new App(_prefix, b => b.WithJob<ChangedJobV1>()))
            {
                await before.StartAsync();
                await WaitForFirstRunAsync();
            }

            var oldRuns = _performCount;
            Assert.IsTrue(oldRuns >= 1);

            // Another config: a new version. The old version's pending run is dropped, the new one runs each second.
            await using var after = new App(_prefix, b => b.WithJob<ChangedJobV2>());
            await after.StartAsync();
            await WaitForRunsAsync(() => _performCount, oldRuns + 2000, "the new version should run each second");

            var added = _performCount - oldRuns;
            Assert.AreEqual(0, added % 1000, $"only the new version (+1000 per run) must run; added {added}");
            Assert.IsTrue(added >= 2000, $"the new version should run each second; added {added}");
        }

        /// <summary>
        /// The first run of a periodic job. Not a fixed wait: on Redis a run arrives up to about 2 s after its time when the
        /// app has just started (the mover waits up to 1 s for a message published after it looked, an idle receiver polls
        /// every second).
        /// </summary>
        private static async Task WaitForFirstRunAsync()
        {
            var stopwatch = Stopwatch.StartNew();
            while (Volatile.Read(ref _performCount) == 0 && stopwatch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50);
            Assert.IsTrue(_performCount >= 1, "the job ran while it was periodic");
        }

        /// <summary>Until <paramref name="count"/> reaches <paramref name="expected"/>, within 10 s.</summary>
        private static async Task WaitForRunsAsync(Func<int> count, int expected, string message)
        {
            var stopwatch = Stopwatch.StartNew();
            while (count() < expected && stopwatch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50);
            Assert.IsGreaterThanOrEqualTo(expected, count(), message);
        }

        // The periodic jobs aren't derived from Job, so the assembly scan doesn't register them (they'd run in every
        // test): each test registers the ones it needs. The V1/V2 classes stand for two versions of one class.

        [PeriodicJob("every-second", 1)]
        internal class EverySecondJob
        {
            public void Perform() => Interlocked.Increment(ref _performCount);
        }

        [PeriodicJob("kept", 1)]
        internal class KeptJob
        {
            public void Perform() => Interlocked.Increment(ref _otherCount);
        }

        [JobTag("removed-job")]
        [PeriodicJob("removed", 1)]
        internal class RemovedJobV1
        {
            public void Perform() => Interlocked.Increment(ref _performCount);
        }

        [JobTag("removed-job")]
        internal class RemovedJobV2
        {
            public void Perform() => Interlocked.Increment(ref _performCount);
        }

        [JobTag("changed-job")]
        [PeriodicJob("changed", 1, Config = "1")]
        internal class ChangedJobV1
        {
            public void Perform(string config) => Interlocked.Add(ref _performCount, int.Parse(config));
        }

        [JobTag("changed-job")]
        [PeriodicJob("changed", 1, Config = "1000")]
        internal class ChangedJobV2
        {
            public void Perform(string config) => Interlocked.Add(ref _performCount, int.Parse(config));
        }

        // Not derived from Job, so the assembly scan doesn't register it: only the "new version" registers it.
        internal class NewVersionJob
        {
            public void Perform(int args)
            {
                Interlocked.Add(ref _performCount, args);
            }
        }

        internal class FlakyJob : Job<FlakyJob>
        {
            public static volatile bool Succeed;

            public override void Perform()
            {
                if (!Succeed) throw new InvalidOperationException("flaky");
                Interlocked.Increment(ref _performCount);
            }
        }

        internal class CountingJob : Job<CountingJob>
        {
            public override void Perform()
            {
                Interlocked.Increment(ref _performCount);
            }
        }
    }
}
