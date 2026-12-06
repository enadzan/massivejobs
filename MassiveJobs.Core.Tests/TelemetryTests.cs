using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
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
    /// Traces and metrics (<see cref="MassiveJobsTelemetry"/>).
    /// </summary>
    [TestClass]
    public class TelemetryTests : InMemoryTestBase
    {
        private const string TestSourceName = "MassiveJobs.Tests";

        private static readonly ActivitySource TestSource = new ActivitySource(TestSourceName);

        private ActivityListener _activityListener;
        private MeterListener _meterListener;
        private ConcurrentQueue<Activity> _runs;
        private ConcurrentQueue<(string Instrument, long Value, Dictionary<string, object> Tags)> _measurements;

        [TestInitialize]
        public void Init()
        {
            // .NET Framework's default is hierarchical ids, which don't propagate; OpenTelemetry's SDK sets W3C like this.
            Activity.DefaultIdFormat = ActivityIdFormat.W3C;
            Activity.ForceDefaultIdFormat = true;

            TracedJob.Reset();
            UseFakeTime();

            _runs = new ConcurrentQueue<Activity>();
            _activityListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == MassiveJobsTelemetry.ActivitySourceName || s.Name == TestSourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a =>
                {
                    if (a.Source.Name == MassiveJobsTelemetry.ActivitySourceName) _runs.Enqueue(a);
                }
            };
            ActivitySource.AddActivityListener(_activityListener);

            _measurements = new ConcurrentQueue<(string, long, Dictionary<string, object>)>();
            _meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == MassiveJobsTelemetry.MeterName) listener.EnableMeasurementEvents(instrument);
                }
            };
            _meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
            _meterListener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Record(instrument, value, tags));
            _meterListener.Start();
        }

        [TestCleanup]
        public void Cleanup()
        {
            TracedJob.Release.TrySetResult(true);
            _activityListener.Dispose();
            _meterListener.Dispose();
        }

        private void Record(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object>> tags)
        {
            var dictionary = new Dictionary<string, object>();
            foreach (var tag in tags) dictionary[tag.Key] = tag.Value;
            _measurements.Enqueue((instrument.Name, value, dictionary));
        }

        private long Sum(string instrument, string outcome = null)
        {
            return _measurements
                .Where(m => m.Instrument == instrument && (outcome == null || Equals(m.Tags["massivejobs.outcome"], outcome)))
                .Sum(m => m.Value);
        }

        [TestMethod]
        public void A_job_runs_in_its_own_trace_linked_to_the_one_that_published_it()
        {
            Build();

            ActivityContext publishedBy;
            using (var request = TestSource.StartActivity("request"))
            {
                publishedBy = request.Context;
                TracedJob.Publish("ok");
            }

            WaitFor(() => _runs.Count == 1, 2000);
            var run = _runs.Single();

            Assert.AreEqual("traced", run.OperationName, "named by the job's tag");
            Assert.AreEqual(ActivityKind.Consumer, run.Kind);
            Assert.AreEqual(default(ActivitySpanId), run.ParentSpanId, "a root");
            Assert.AreNotEqual(publishedBy.TraceId, run.TraceId);
            Assert.AreEqual(publishedBy.TraceId, run.Links.Single().Context.TraceId, "linked to the publisher's trace");
            Assert.AreEqual(publishedBy.SpanId, run.Links.Single().Context.SpanId);

            Assert.AreEqual(run.Id, TracedJob.ActivityIds.Single(), "the job runs inside the activity");
            Assert.AreEqual(ImmediateQueue, run.GetTagItem("messaging.destination.name"));
            Assert.AreEqual(1, run.GetTagItem("massivejobs.attempt"));
            Assert.AreEqual("completed", run.GetTagItem("massivejobs.outcome"));
            Assert.AreEqual(ActivityStatusCode.Unset, run.Status);
        }

        [TestMethod]
        public void A_retry_links_to_the_run_that_failed()
        {
            Options.MaxRetries = 1;
            Build();

            TracedJob.Publish("fail");

            WaitFor(() => _runs.Count == 1 && Messages.GetDelayedCount(ImmediateQueue) == 1, 2000);
            Time.Advance(TimeSpan.FromMinutes(5));
            WaitFor(() => _runs.Count == 2, 2000);

            var runs = _runs.ToArray();
            Assert.AreEqual("retried", runs[0].GetTagItem("massivejobs.outcome"));
            Assert.AreEqual(ActivityStatusCode.Error, runs[0].Status);
            Assert.AreEqual("boom", runs[0].StatusDescription);
            Assert.AreEqual("exception", runs[0].Events.Single().Name);

            Assert.AreEqual("failed", runs[1].GetTagItem("massivejobs.outcome"), "no retries left");
            Assert.AreEqual(2, runs[1].GetTagItem("massivejobs.attempt"));
            Assert.AreEqual(runs[0].SpanId, runs[1].Links.Single().Context.SpanId, "the retry was published inside the failed run");
        }

        [TestMethod]
        public void A_continuation_links_to_the_run_of_its_job()
        {
            Build();

            ActivityContext publishedBy;
            using (var request = TestSource.StartActivity("request"))
            {
                publishedBy = request.Context;

                var job = JobInfo.For<TracedJob, string>("ok");
                job.ContinueWith(JobInfo.For<TracedJob, string>("ok"));
                Services.GetRequiredService<IJobPublisher>().Publish(job);
            }

            WaitFor(() => _runs.Count == 2, 2000);
            var runs = _runs.ToArray();

            Assert.AreEqual(publishedBy.SpanId, runs[0].Links.Single().Context.SpanId, "the job links to the request that published it");
            Assert.AreEqual(default(ActivitySpanId), runs[1].ParentSpanId, "the continuation's run is a root");
            Assert.AreEqual(runs[0].TraceId, runs[1].Links.Single().Context.TraceId, "linked to the job's run");
            Assert.AreEqual(runs[0].SpanId, runs[1].Links.Single().Context.SpanId, "published inside the job's run");
        }

        [TestMethod]
        public void Metrics_count_runs_by_outcome_and_publishes()
        {
            Options.MaxRetries = 0;
            Build();

            TracedJob.Publish("ok");
            TracedJob.Publish("ok");
            TracedJob.Publish("fail");

            WaitFor(() => Sum("massivejobs.job.attempts") == 3, 2000);

            Assert.AreEqual(2, Sum("massivejobs.job.attempts", "completed"));
            Assert.AreEqual(1, Sum("massivejobs.job.attempts", "failed"));
            Assert.AreEqual(4, Sum("massivejobs.job.published"), "three jobs, and the failed one to the failed queue");
            Assert.AreEqual(1, _measurements.Count(m => m.Instrument == "massivejobs.job.published" && Equals(m.Tags["massivejobs.queue"], Options.FailedQueueName)));

            var attempt = _measurements.First(m => m.Instrument == "massivejobs.job.attempts");
            Assert.AreEqual("traced", attempt.Tags["massivejobs.job.tag"]);
            Assert.AreEqual(ImmediateQueue, attempt.Tags["massivejobs.queue"]);
        }

        [TestMethod]
        public void Running_jobs_are_observed_per_queue()
        {
            Build();

            TracedJob.Publish("block");
            WaitFor(() => TracedJob.Started == 1, 2000);

            _meterListener.RecordObservableInstruments();
            var running = _measurements.Where(m => m.Instrument == "massivejobs.job.running").ToList();
            Assert.AreEqual(1, running.Single(m => Equals(m.Tags["massivejobs.queue"], ImmediateQueue)).Value);

            TracedJob.Release.TrySetResult(true);
            WaitFor(() => Sum("massivejobs.job.attempts") == 1, 2000);
        }

        [TestMethod]
        public async Task A_job_cancelled_by_the_shutdown_is_interrupted()
        {
            Build();

            TracedJob.Publish("block");
            WaitFor(() => TracedJob.Started == 1, 2000);

            await Services.GetRequiredService<IWorkerCoordinator>().StopAsync(new CancellationToken(canceled: true));

            Assert.AreEqual(1, Sum("massivejobs.job.attempts", "interrupted"));
            Assert.AreEqual("interrupted", _runs.Single().GetTagItem("massivejobs.outcome"));
        }

        [TestMethod]
        public async Task Unknown_tags_and_unreadable_messages_are_counted()
        {
            Build();

            var publisher = Services.GetRequiredService<IMessagePublisher>();
            await publisher.PublishAsync(ImmediateQueue, new[]
            {
                new RawMessage { TypeTag = "no-such-job", Body = Encoding.UTF8.GetBytes("{}"), IsPersistent = true },
                new RawMessage { TypeTag = "traced", Body = Encoding.UTF8.GetBytes("not json"), IsPersistent = true }
            });

            WaitFor(() => Sum("massivejobs.message.unknown_tag", "delayed") == 1 && Sum("massivejobs.message.unreadable") == 1, 2000);

            Assert.AreEqual(1, Sum("massivejobs.message.unknown_tag", "delayed"));
            Assert.AreEqual(1, Sum("massivejobs.message.unreadable"));
        }

        [TestMethod]
        public void Nothing_is_recorded_without_listeners()
        {
            _activityListener.Dispose();
            Build();

            TracedJob.Publish("ok");
            WaitFor(() => TracedJob.ActivityIds.Count == 1, 2000);

            Assert.IsNull(TracedJob.ActivityIds.Single(), "no activity");
            Assert.AreEqual(0, _runs.Count);
        }

        // ReSharper disable once ClassNeverInstantiated.Local
        [JobTag("traced")]
        internal class TracedJob : JobAsync<TracedJob, string>
        {
            public static ConcurrentQueue<string> ActivityIds = new ConcurrentQueue<string>();
            public static int Started;
            public static TaskCompletionSource<bool> Release = new TaskCompletionSource<bool>();

            public static void Reset()
            {
                ActivityIds = new ConcurrentQueue<string>();
                Started = 0;
                Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public override async Task PerformAsync(string mode, CancellationToken cancellationToken)
            {
                ActivityIds.Enqueue(Activity.Current?.Id);
                Interlocked.Increment(ref Started);

                if (mode == "fail") throw new InvalidOperationException("boom");

                if (mode == "block")
                {
                    var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
                    {
                        await Task.WhenAny(Release.Task, cancelled.Task);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
            }
        }
    }
}
