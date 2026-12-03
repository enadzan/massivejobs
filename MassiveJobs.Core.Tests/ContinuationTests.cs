using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Memory;
using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// Continuations (<see cref="JobInfo.ContinueWith"/>): they travel in the job's message and its retries, and the worker
    /// publishes the ones whose condition the outcome meets once the job has finished.
    /// </summary>
    [TestClass]
    public class ContinuationTests : InMemoryTestBase
    {
        private readonly Journal _journal = new Journal();
        private FailingRoutePublisher _publisher;

        private IJobPublisher Publisher => Services.GetRequiredService<IJobPublisher>();

        private string FailedQueue => Options.FailedQueueName;

        private string TagOf<TJob>()
        {
            Assert.IsTrue(Services.GetRequiredService<JobRegistry>().TryGetByType(typeof(TJob), out var registration));
            return registration.Tag;
        }

        private void BuildApp(string failingQueue = null)
        {
            UseFakeTime();
            Build(services =>
            {
                services.AddSingleton(_journal);

                if (failingQueue != null)
                {
                    services.AddSingleton<InMemoryMessagePublisher>();
                    services.AddSingleton<IMessagePublisher>(sp => _publisher = new FailingRoutePublisher(
                        sp.GetRequiredService<InMemoryMessagePublisher>(), failingQueue, timeProvider: sp.GetRequiredService<TimeProvider>())
                    {
                        FailuresLeft = 0
                    });
                }
            });
        }

        /// <summary>Every message due has been handled: what's left waits for its time.</summary>
        private bool IsSettled() => Messages.GetCount(ImmediateQueue) == Messages.GetDelayedCount(ImmediateQueue);

        private static JobInfo Record(string name) => JobInfo.For<RecordJob, string>(name);

        private static JobInfo Fail(string name) => JobInfo.For<FailJob, string>(name);

        [TestMethod]
        public void A_chain_runs_in_order()
        {
            BuildApp();

            var import = Record("import");
            import.ContinueWith(Record("rebuild"))
                .ContinueWith(Record("mail"));

            Publisher.Publish(import);

            WaitFor(() => _journal.Count == 3 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "import", "rebuild", "mail" }, _journal.ToArray());
        }

        [TestMethod]
        public void A_scheduled_job_keeps_its_continuations_until_it_runs()
        {
            BuildApp();

            var import = JobInfo.For<RecordJob, string>("import", Time.GetUtcNow().UtcDateTime.AddHours(2));
            import.ContinueWith(Record("rebuild"));

            Publisher.Publish(import);
            WaitFor(() => Messages.GetDelayedCount(ImmediateQueue) == 1, 2000);

            Time.Advance(TimeSpan.FromHours(2) - TimeSpan.FromSeconds(1));
            WaitFor(IsSettled, 2000);
            Assert.AreEqual(0, _journal.Count, "nothing before the job's time");
            Assert.AreEqual(1, Messages.GetDelayedCount(ImmediateQueue), "the job, with its continuations, waits in the queue");

            Time.Advance(TimeSpan.FromSeconds(1));
            WaitFor(() => _journal.Count == 2 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "import", "rebuild" }, _journal.ToArray());
        }

        [TestMethod]
        public void A_delayed_continuation_runs_its_delay_after_the_job()
        {
            BuildApp();

            var job = Record("job");
            job.ContinueWith(Record("later"), delay: TimeSpan.FromHours(1));

            Publisher.Publish(job);
            WaitFor(() => _journal.Count == 1 && Messages.GetDelayedCount(ImmediateQueue) == 1 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "job" }, _journal.ToArray());

            Time.Advance(TimeSpan.FromHours(1) - TimeSpan.FromSeconds(1));
            WaitFor(IsSettled, 2000);
            Assert.AreEqual(1, _journal.Count, "not before the delay is up");

            Time.Advance(TimeSpan.FromSeconds(1));
            WaitFor(() => _journal.Count == 2 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "job", "later" }, _journal.ToArray());
        }

        [TestMethod]
        public void A_delay_counts_from_the_jobs_finish_not_from_its_publish()
        {
            BuildApp();

            // The job fails at once and succeeds on its retry 5 s later ([JobRetry(1, new[] { 5 })]).
            var job = JobInfo.For<FlakyJob>();
            job.ContinueWith(Record("later"), delay: TimeSpan.FromSeconds(10));

            Publisher.Publish(job);
            WaitFor(() => Counter.Value == 1 && Messages.GetDelayedCount(ImmediateQueue) == 1 && IsSettled(), 2000);

            Time.Advance(TimeSpan.FromSeconds(5));
            WaitFor(() => Counter.Value == 2 && Messages.GetDelayedCount(ImmediateQueue) == 1 && IsSettled(), 2000);

            // 10 s after the publish, 5 s after the finish: not yet.
            Time.Advance(TimeSpan.FromSeconds(5));
            WaitFor(IsSettled, 2000);
            Assert.AreEqual(0, _journal.Count, "the delay counts from the finish");

            Time.Advance(TimeSpan.FromSeconds(5));
            WaitFor(() => _journal.Count == 1 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "later" }, _journal.ToArray());
        }

        [TestMethod]
        public void Each_link_of_a_chain_waits_its_own_delay()
        {
            BuildApp();

            var import = Record("import");
            import.ContinueWith(Record("report"), delay: TimeSpan.FromHours(1))
                .ContinueWith(Record("mail"), delay: TimeSpan.FromMinutes(10));

            Publisher.Publish(import);
            WaitFor(() => _journal.Count == 1 && Messages.GetDelayedCount(ImmediateQueue) == 1 && IsSettled(), 2000);

            Time.Advance(TimeSpan.FromHours(1));
            WaitFor(() => _journal.Count == 2 && Messages.GetDelayedCount(ImmediateQueue) == 1 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "import", "report" }, _journal.ToArray());

            Time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
            WaitFor(IsSettled, 2000);
            Assert.AreEqual(2, _journal.Count, "the mail waits 10 minutes after the report, not after the import");

            Time.Advance(TimeSpan.FromSeconds(1));
            WaitFor(() => _journal.Count == 3 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "import", "report", "mail" }, _journal.ToArray());
        }

        [TestMethod]
        public void A_delayed_OnFailure_continuation_runs_its_delay_after_the_job_failed()
        {
            BuildApp();

            var job = Fail("job");
            job.ContinueWith(Record("alert"), JobContinuation.OnFailure, TimeSpan.FromMinutes(5));

            Publisher.Publish(job);
            WaitFor(() => Messages.GetCount(FailedQueue) == 1 && Messages.GetDelayedCount(ImmediateQueue) == 1 && IsSettled(), 2000);

            Time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
            WaitFor(IsSettled, 2000);
            CollectionAssert.AreEqual(new[] { "fail:job" }, _journal.ToArray());

            Time.Advance(TimeSpan.FromSeconds(1));
            WaitFor(() => _journal.Count == 2 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "fail:job", "alert" }, _journal.ToArray());
        }

        [TestMethod]
        public void A_negative_or_too_long_delay_is_refused()
        {
            var job = Record("job");

            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => job.ContinueWith(Record("next"), delay: TimeSpan.FromSeconds(-1)));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => job.ContinueWith(Record("next"), delay: TimeSpan.FromDays(3651)));
            Assert.IsNull(job.Continuations, "nothing added");

            job.ContinueWith(Record("now"), delay: TimeSpan.Zero);
            Assert.IsNull(job.Continuations.Single().Delay, "zero: at once");
        }

        [TestMethod]
        public void After_success_the_OnSuccess_and_OnFinish_continuations_run()
        {
            BuildApp();

            var job = Record("job");
            job.ContinueWith(Record("on-success"));
            job.ContinueWith(Record("on-failure"), JobContinuation.OnFailure);
            job.ContinueWith(Record("on-finish"), JobContinuation.OnFinish);

            Publisher.Publish(job);

            // The continuations are published together, so a wrong one would run with the others.
            WaitFor(() => _journal.Count == 3 && IsSettled(), 2000);
            Assert.AreEqual("job", _journal.ToArray()[0]);
            CollectionAssert.AreEquivalent(new[] { "job", "on-success", "on-finish" }, _journal.ToArray());
        }

        [TestMethod]
        public void After_a_failure_the_OnFailure_and_OnFinish_continuations_run()
        {
            BuildApp();

            var job = Fail("job");
            job.ContinueWith(Record("on-success"));
            job.ContinueWith(Record("on-failure"), JobContinuation.OnFailure);
            job.ContinueWith(Record("on-finish"), JobContinuation.OnFinish);

            Publisher.Publish(job);

            WaitFor(() => _journal.Count == 3 && IsSettled() && Messages.GetCount(FailedQueue) == 1, 2000);
            CollectionAssert.AreEquivalent(new[] { "fail:job", "on-failure", "on-finish" }, _journal.ToArray());
            Assert.AreEqual(1, Messages.GetCount(FailedQueue), "the job, out of retries");
        }

        [TestMethod]
        public void A_skipped_continuation_counts_as_failed_for_its_own()
        {
            BuildApp();

            var job = Fail("job");
            var next = job.ContinueWith(Record("next"));
            next.ContinueWith(Record("after-next"));
            next.ContinueWith(Record("next-skipped"), JobContinuation.OnFailure)
                .ContinueWith(Record("after-alert"));

            Publisher.Publish(job);

            WaitFor(() => _journal.Count == 3 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "fail:job", "next-skipped", "after-alert" }, _journal.ToArray());
        }

        [TestMethod]
        public void Retries_carry_the_continuations_and_they_run_once_the_job_succeeds()
        {
            BuildApp();

            var job = JobInfo.For<FlakyJob>();
            job.ContinueWith(Record("after"));
            job.ContinueWith(Record("on-finish"), JobContinuation.OnFinish);

            Publisher.Publish(job);

            // The first attempt fails: the retry waits 5 s ([JobRetry(1, new[] { 5 })]), and nothing continues yet.
            WaitFor(() => Counter.Value == 1 && Messages.GetDelayedCount(ImmediateQueue) == 1 && IsSettled(), 2000);
            Assert.AreEqual(0, _journal.Count, "not after a failed attempt that will be retried");

            Time.Advance(TimeSpan.FromSeconds(5));

            WaitFor(() => Counter.Value == 2 && _journal.Count == 2 && IsSettled(), 2000);
            CollectionAssert.AreEquivalent(new[] { "after", "on-finish" }, _journal.ToArray());
        }

        [TestMethod]
        public void A_failed_publish_of_the_continuations_returns_the_job_to_the_queue()
        {
            BuildApp(failingQueue: string.Format(Options.ImmediateQueueNameTemplate, 0));
            _publisher.FailingTypeTag = TagOf<RecordJob>();
            _publisher.FailuresLeft = 1;

            var job = JobInfo.For<CountJob>();
            job.ContinueWith(Record("after"));

            Publisher.Publish(job);

            WaitFor(() => Counter.Value == 1 && _publisher.FailuresLeft == 0, 2000);
            Assert.AreEqual(0, _journal.Count, "the continuation's publish failed");

            // The worker restarts after its backoff (1 s at first), and the job runs again: at least once. The backoff's
            // timer starts after the failure, at a moment the test can't see, so the clock moves on until the job has run.
            WaitFor(() =>
            {
                if (Counter.Value < 2) Time.Advance(TimeSpan.FromSeconds(1));
                return Counter.Value == 2 && _journal.Count == 1 && IsSettled();
            }, 2000);

            Assert.AreEqual(2, Counter.Value);
            CollectionAssert.AreEqual(new[] { "after" }, _journal.ToArray());
        }

        [TestMethod]
        public async Task A_job_requeued_from_the_failed_queue_starts_over_without_its_continuations()
        {
            BuildApp();

            var job = Fail("job");
            job.ContinueWith(Record("on-failure"), JobContinuation.OnFailure);

            Publisher.Publish(job);
            WaitFor(() => _journal.Count == 2 && Messages.GetCount(FailedQueue) == 1 && IsSettled(), 2000);

            Assert.AreEqual(1, await Services.GetRequiredService<IFailedJobs>().RequeueAsync());

            WaitFor(() => _journal.Count == 3 && Messages.GetCount(FailedQueue) == 1 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "fail:job", "on-failure", "fail:job" }, _journal.ToArray(), "no continuation the second time");
        }

        [TestMethod]
        public void A_continuation_this_app_does_not_register_is_still_published()
        {
            BuildApp();

            // A message from an app that knows the continuation's job: this one doesn't.
            var body = "{\"A\":\"job\",\"C\":[{\"W\":0,\"J\":\"other-app.job\",\"B\":{\"A\":42}}]}";
            Messages.EnqueueMessage(ImmediateQueue, new RawMessage { TypeTag = TagOf<RecordJob>(), Body = Encoding.UTF8.GetBytes(body), IsPersistent = true }, 0);

            // It runs the job, then publishes the continuation as it is; as a tag it doesn't know, it delays it for an app that does.
            WaitFor(() => _journal.Count == 1 && Messages.GetDelayedCount(ImmediateQueue) == 1 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "job" }, _journal.ToArray());
            Assert.AreEqual(1, Messages.GetDelayedCount(ImmediateQueue), "the continuation, waiting for an app that knows it");
        }

        [TestMethod]
        public void An_unreadable_job_still_runs_its_OnFailure_continuations()
        {
            BuildApp();

            // A number where the job takes a string: the job can't be read, its continuations can.
            var body = "{\"A\":123,\"C\":[{\"W\":1,\"J\":\"" + TagOf<RecordJob>() + "\",\"B\":{\"A\":\"on-failure\"}},"
                       + "{\"W\":0,\"J\":\"" + TagOf<RecordJob>() + "\",\"B\":{\"A\":\"on-success\"}}]}";
            Messages.EnqueueMessage(ImmediateQueue, new RawMessage { TypeTag = TagOf<RecordJob>(), Body = Encoding.UTF8.GetBytes(body), IsPersistent = true }, 0);

            WaitFor(() => _journal.Count == 1 && Messages.GetCount(FailedQueue) == 1 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "on-failure" }, _journal.ToArray());
        }

        [TestMethod]
        public void A_continuation_delay_out_of_range_makes_the_message_unreadable_without_stalling_the_worker()
        {
            BuildApp();

            // Past what TimeSpan holds: written by no MassiveJobs version, so a corrupt message.
            var body = "{\"A\":\"job\",\"C\":[{\"W\":0,\"J\":\"x\",\"D\":99999999999999999,\"B\":{}}]}";
            Messages.EnqueueMessage(ImmediateQueue, new RawMessage { TypeTag = TagOf<RecordJob>(), Body = Encoding.UTF8.GetBytes(body), IsPersistent = true }, 0);

            WaitFor(() => Messages.GetCount(FailedQueue) == 1 && IsSettled(), 2000);
            Assert.AreEqual(1, Messages.GetCount(FailedQueue), "unreadable: the failed queue");
            Assert.AreEqual(0, _journal.Count);

            // The worker goes on.
            Publisher.Publish(Record("next"));
            WaitFor(() => _journal.Count == 1, 2000);
            CollectionAssert.AreEqual(new[] { "next" }, _journal.ToArray());
        }

        [TestMethod]
        [DataRow("{\"T\":\"abc\"}", DisplayName = "a timeout that isn't a number")]
        [DataRow("{\"C\":[{\"W\":0,\"J\":\"x\",\"D\":99999999999999999,\"B\":{}}]}", DisplayName = "a nested delay out of range")]
        public async Task An_unreadable_continuation_goes_to_the_failed_queue_and_its_job_is_done(string continuationBody)
        {
            BuildApp();

            var body = "{\"A\":\"job\",\"C\":[{\"W\":0,\"J\":\"" + TagOf<RecordJob>() + "\",\"B\":" + continuationBody + "}]}";
            Messages.EnqueueMessage(ImmediateQueue, new RawMessage { TypeTag = TagOf<RecordJob>(), Body = Encoding.UTF8.GetBytes(body), IsPersistent = true }, 0);

            WaitFor(() => _journal.Count == 1 && Messages.GetCount(FailedQueue) == 1 && IsSettled(), 2000);
            CollectionAssert.AreEqual(new[] { "job" }, _journal.ToArray(), "the job ran once");
            Assert.AreEqual(0, Messages.GetCount(ImmediateQueue), "acknowledged, not back in the queue");

            var failed = (await Services.GetRequiredService<IFailedJobs>().PeekAsync()).Single();
            Assert.AreEqual(TagOf<RecordJob>(), failed.JobTag);
            StringAssert.Contains(failed.Error, "continuation");
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(continuationBody), failed.Body, "the continuation, as it was");
        }

        [TestMethod]
        public void A_delay_is_rounded_to_whole_milliseconds()
        {
            var job = Record("job");

            job.ContinueWith(Record("half-ms"), delay: TimeSpan.FromTicks(5000));
            job.ContinueWith(Record("1.9-ms"), delay: TimeSpan.FromTicks(19000));

            Assert.IsNull(job.Continuations[0].Delay, "0.5 ms rounds to none: no \"D\":0 on the wire");
            Assert.AreEqual(TimeSpan.FromMilliseconds(2), job.Continuations[1].Delay);
        }

        [TestMethod]
        public void Invalid_continuations_are_refused_when_publishing()
        {
            BuildApp();

            var scheduled = Record("job");
            scheduled.ContinueWith(JobInfo.For<RecordJob, string>("later", DateTime.UtcNow.AddHours(1)));
            Assert.ThrowsExactly<ArgumentException>(() => Publisher.Publish(scheduled), "a continuation with a run time");

            var first = Record("first");
            first.ContinueWith(Record("second")).ContinueWith(first);
            StringAssert.Contains(Assert.ThrowsExactly<ArgumentException>(() => Publisher.Publish(first)).Message, "cycle");

            Assert.ThrowsExactly<ArgumentException>(() => first.ContinueWith(first), "a job continuing itself");

            Assert.AreEqual(0, Messages.GetCount(ImmediateQueue), "nothing published");
        }

        internal class Journal
        {
            private readonly ConcurrentQueue<string> _entries = new ConcurrentQueue<string>();

            public void Add(string entry) => _entries.Enqueue(entry);

            public int Count => _entries.Count;

            public string[] ToArray() => _entries.ToArray();
        }

        // ReSharper disable ClassNeverInstantiated.Global
        internal class RecordJob : Job<RecordJob, string>
        {
            private readonly Journal _journal;

            public RecordJob(Journal journal)
            {
                _journal = journal;
            }

            public override void Perform(string name) => _journal.Add(name);
        }

        [JobRetry(0)]
        internal class FailJob : Job<FailJob, string>
        {
            private readonly Journal _journal;

            public FailJob(Journal journal)
            {
                _journal = journal;
            }

            public override void Perform(string name)
            {
                _journal.Add("fail:" + name);
                throw new InvalidOperationException("fails");
            }
        }

        [JobRetry(1, new[] { 5 })]
        internal class FlakyJob : Job<FlakyJob>
        {
            private readonly Counter _counter;

            public FlakyJob(Counter counter)
            {
                _counter = counter;
            }

            public override void Perform()
            {
                if (Interlocked.Increment(ref _counter.Value) == 1) throw new InvalidOperationException("fails once");
            }
        }

        internal class CountJob : Job<CountJob>
        {
            private readonly Counter _counter;

            public CountJob(Counter counter)
            {
                _counter = counter;
            }

            public override void Perform() => Interlocked.Increment(ref _counter.Value);
        }
        // ReSharper restore ClassNeverInstantiated.Global
    }
}
