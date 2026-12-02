using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// The failed queue (<see cref="IFailedJobs"/>), <see cref="MassiveJobsOptions.MaxRetries"/> and
    /// <see cref="MassiveJobsOptions.LongRunningThreshold"/>.
    /// </summary>
    [TestClass]
    public class FailedJobsTests : InMemoryTestBase
    {
        [TestInitialize]
        public void Init()
        {
            FlakyJob.Reset();
            UseFakeTime();
        }

        private IFailedJobs FailedJobs => Services.GetRequiredService<IFailedJobs>();

        private string FailedQueue => Options.FailedQueueName;

        private void WaitForFailed(int count)
        {
            WaitFor(() => Messages.GetCount(FailedQueue) == count, 2000);
            Assert.AreEqual(count, Messages.GetCount(FailedQueue));
        }

        [TestMethod]
        public async Task A_job_is_retried_MaxRetries_times_then_goes_to_the_failed_queue_at_once()
        {
            Options.MaxRetries = 2;
            Build();

            FlakyJob.Publish("a");

            for (var retry = 1; retry <= 2; retry++)
            {
                // The retry waits, delayed (15..44 s for the first ones).
                WaitFor(() => Messages.GetDelayedCount(ImmediateQueue) == 1, 2000);
                Assert.AreEqual(retry, FlakyJob.Runs);
                Time.Advance(TimeSpan.FromMinutes(5));
            }

            WaitForFailed(1);
            Assert.AreEqual(3, FlakyJob.Runs, "the first run and 2 retries");
            Assert.AreEqual(0, Messages.GetDelayedCount(FailedQueue), "not delayed in the failed queue");

            var failed = (await FailedJobs.PeekAsync()).Single();
            Assert.AreEqual(typeof(FlakyJob), failed.Job.JobType);
            Assert.AreEqual("a", failed.Job.Args);
            Assert.AreEqual(3, failed.Job.Retries, "failures counted");
            StringAssert.Contains(failed.Error, "boom a");
            Assert.AreEqual(1L, await FailedJobs.CountAsync(), "peeking leaves it in the queue");
        }

        [TestMethod]
        public void With_MaxRetries_0_a_failed_job_isnt_retried()
        {
            Options.MaxRetries = 0;
            Build();

            FlakyJob.Publish("a");

            WaitForFailed(1);
            Assert.AreEqual(1, FlakyJob.Runs);
            Assert.AreEqual(0, Messages.GetDelayedCount(ImmediateQueue));
        }

        [TestMethod]
        public async Task Requeued_jobs_start_over()
        {
            Options.MaxRetries = 0;
            Build();

            FlakyJob.Publish("a");
            FlakyJob.Publish("b");
            WaitForFailed(2);

            // Fixed: requeue one of them.
            FlakyJob.Succeed = true;
            Assert.AreEqual(1, await FailedJobs.RequeueAsync(f => (string)f.Job.Args == "b"));

            WaitFor(() => FlakyJob.Succeeded.Contains("b"), 2000);
            CollectionAssert.AreEqual(new[] { "b" }, FlakyJob.Succeeded.ToArray());

            var left = (await FailedJobs.PeekAsync()).Single();
            Assert.AreEqual("a", left.Job.Args, "the other one stays");

            // Broken again: a requeued job gets a fresh retry count (with MaxRetries 0 it goes straight back).
            FlakyJob.Succeed = false;
            Assert.AreEqual(1, await FailedJobs.RequeueAsync());
            WaitFor(() => FlakyJob.Runs == 4, 2000);
            WaitForFailed(1);
            Assert.AreEqual(1, (await FailedJobs.PeekAsync()).Single().Job.Retries);
        }

        [TestMethod]
        public async Task Peeking_keeps_the_jobs_in_their_order()
        {
            Options.MaxRetries = 0;
            Build();

            var labels = new[] { "a", "b", "c" };
            for (var i = 0; i < labels.Length; i++)
            {
                FlakyJob.Publish(labels[i]);
                WaitForFailed(i + 1);
            }

            for (var i = 0; i < 30; i++)
            {
                CollectionAssert.AreEqual(new[] { "a", "b" }, (await FailedJobs.PeekAsync(2)).Select(f => (string)f.Job.Args).ToArray());
            }

            CollectionAssert.AreEqual(new[] { "a", "b", "c" }, (await FailedJobs.PeekAsync()).Select(f => (string)f.Job.Args).ToArray());
            Assert.AreEqual(3L, await FailedJobs.CountAsync());
        }

        [TestMethod]
        public async Task Purging()
        {
            Options.MaxRetries = 0;
            Build();

            foreach (var label in new[] { "a", "b", "c" }) FlakyJob.Publish(label);
            WaitForFailed(3);

            Assert.AreEqual(1L, await FailedJobs.PurgeAsync(f => (string)f.Job.Args == "b"));
            CollectionAssert.AreEquivalent(new[] { "a", "c" }, (await FailedJobs.PeekAsync()).Select(f => (string)f.Job.Args).ToArray());

            Assert.AreEqual(2L, await FailedJobs.PurgeAsync());
            Assert.AreEqual(0L, await FailedJobs.CountAsync());
        }

        [TestMethod]
        public async Task A_message_this_app_cant_read_goes_back_to_the_queue_it_came_from()
        {
            Build(startWorkers: false);

            var publisher = Services.GetRequiredService<IMessagePublisher>();
            await publisher.PublishAsync(FailedQueue, new[]
            {
                new RawMessage
                {
                    TypeTag = "newer-job", Body = Encoding.UTF8.GetBytes("{}"), IsPersistent = true,
                    Headers = new Dictionary<string, object>
                    {
                        [Worker.ErrorHeader] = "Job tag 'newer-job' isn't registered",
                        [Worker.OriginalQueueHeader] = ImmediateQueue,
                        [Worker.UnknownSinceHeader] = 1L,
                        ["custom"] = "kept"
                    }
                },
                // Nowhere to go back to: stays.
                new RawMessage { TypeTag = "other-job", Body = Encoding.UTF8.GetBytes("{}"), IsPersistent = true }
            });

            var failed = await FailedJobs.PeekAsync();
            Assert.AreEqual(2, failed.Count);
            Assert.IsNull(failed[0].Job);
            StringAssert.Contains(failed[0].ReadError, "isn't registered");
            Assert.AreEqual("Job tag 'newer-job' isn't registered", failed[0].Error);
            Assert.AreEqual(ImmediateQueue, failed[0].OriginalQueue);

            Assert.AreEqual(1, await FailedJobs.RequeueAsync());

            Assert.AreEqual(1, Messages.GetCount(ImmediateQueue));
            Assert.AreEqual("other-job", (await FailedJobs.PeekAsync()).Single().JobTag);

            var requeued = Messages.Take(ImmediateQueue, 1).Single();
            Assert.AreEqual("newer-job", requeued.TypeTag);
            CollectionAssert.AreEquivalent(new[] { "custom" }, requeued.Headers.Keys.ToArray(), "the failed queue's headers are removed");
        }

        [TestMethod]
        public async Task A_failed_periodic_run_is_requeued_as_an_ordinary_job()
        {
            Build(startWorkers: false);

            var publisher = Services.GetRequiredService<IJobPublisher>();
            await publisher.PublishAsync(new JobInfo
            {
                JobType = typeof(FlakyJob),
                ArgsType = typeof(string),
                Args = "run",
                GroupKey = "flaky-every-minute",
                PeriodicRunInfo = new PeriodicRunInfo { RunTimeUtc = FakeStart.UtcDateTime, Version = "v1", IntervalSeconds = 60 },
                HasErrors = true,
                Retries = Options.MaxRetries + 1
            });

            Assert.AreEqual(1L, await FailedJobs.CountAsync());
            Assert.AreEqual(1, await FailedJobs.RequeueAsync());

            Assert.AreEqual(0, Messages.GetCount(PeriodicQueue));
            Assert.AreEqual(1, Messages.GetCount(ImmediateQueue));

            var job = Services.GetRequiredService<IJobSerializer>().Deserialize(Messages.Take(ImmediateQueue, 1).Single().Body, typeof(FlakyJob), typeof(string));
            Assert.IsNull(job.PeriodicRunInfo);
            Assert.IsNull(job.GroupKey);
            Assert.AreEqual("run", job.Args);
        }

        [TestMethod]
        public void LongRunningThreshold_routes_jobs_by_their_timeout()
        {
            Options.LongRunningThreshold = TimeSpan.FromSeconds(2);
            Build(startWorkers: false);

            FlakyJob.Publish("short", 1999);
            FlakyJob.Publish("long", 2000);

            Assert.AreEqual(1, Messages.GetCount(ImmediateQueue));
            Assert.AreEqual(1, Messages.GetCount(string.Format(Options.LongRunningQueueNameTemplate, 0)));
        }

        // ReSharper disable once ClassNeverInstantiated.Local
        internal class FlakyJob : Job<FlakyJob, string>
        {
            public static volatile bool Succeed;
            public static int Runs;
            public static ConcurrentQueue<string> Succeeded = new ConcurrentQueue<string>();

            public static void Reset()
            {
                Succeed = false;
                Runs = 0;
                Succeeded = new ConcurrentQueue<string>();
            }

            public override void Perform(string label)
            {
                Interlocked.Increment(ref Runs);
                if (!Succeed) throw new InvalidOperationException($"boom {label}");
                Succeeded.Enqueue(label);
            }
        }
    }
}
