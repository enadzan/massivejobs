using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;

namespace MassiveJobs.Core
{
    /// <summary>
    /// The names to collect MassiveJobs' traces and metrics by, e.g. with OpenTelemetry:
    /// <c>.WithTracing(t => t.AddSource(MassiveJobsTelemetry.ActivitySourceName))</c> and
    /// <c>.WithMetrics(m => m.AddMeter(MassiveJobsTelemetry.MeterName))</c>. Nothing is recorded while nothing listens.
    /// <para>
    /// Traces: an activity (span) for each run of a job, named by the job's tag, linked to the trace that published it (the
    /// W3C <c>traceparent</c> travels in a message header). The job's own activities (HttpClient's, EF's) are inside it.
    /// The link needs W3C activity ids: the default on .NET, and what OpenTelemetry's SDK sets. On .NET Framework without
    /// OpenTelemetry, set <c>Activity.DefaultIdFormat = ActivityIdFormat.W3C</c> and <c>Activity.ForceDefaultIdFormat = true</c>
    /// at startup; with hierarchical ids, runs aren't linked to their publishers.
    /// </para>
    /// <para>
    /// Metrics: <c>massivejobs.job.attempts</c> (by outcome: completed, retried, failed, interrupted),
    /// <c>massivejobs.job.duration</c>, <c>massivejobs.job.running</c>, <c>massivejobs.job.published</c>,
    /// <c>massivejobs.message.unknown_tag</c>, <c>massivejobs.message.unreadable</c> and <c>massivejobs.periodic.runs</c>.
    /// </para>
    /// </summary>
    public static class MassiveJobsTelemetry
    {
        public const string ActivitySourceName = "MassiveJobs";

        public const string MeterName = "MassiveJobs";
    }

    /// <summary>
    /// The activity source and the meter, and what the library records on them.
    /// </summary>
    internal static class MassiveJobsDiagnostics
    {
        /// <summary>The W3C trace context header, as OpenTelemetry's messaging conventions name it.</summary>
        public const string TraceParentHeader = "traceparent";

        // Outcomes of a job's run
        public const string Completed = "completed";
        public const string Retried = "retried";
        public const string Failed = "failed";
        public const string Interrupted = "interrupted";

        // What happened to a message with an unknown tag
        public const string Delayed = "delayed";

        // What the periodic worker did with a run
        public const string Started = "started";
        public const string Copy = "copy";
        public const string Undefined = "undefined";
        public const string OtherVersion = "other_version";
        public const string Skipped = "skipped";

        private const string QueueTag = "massivejobs.queue";
        private const string JobTagTag = "massivejobs.job.tag";
        private const string OutcomeTag = "massivejobs.outcome";
        private const string PeriodicJobIdTag = "massivejobs.periodic_job.id";

        private static readonly string? Version = typeof(MassiveJobsDiagnostics).Assembly.GetName().Version?.ToString(3);

        public static readonly ActivitySource Source = new ActivitySource(MassiveJobsTelemetry.ActivitySourceName, Version);

        private static readonly Meter Meter = new Meter(MassiveJobsTelemetry.MeterName, Version);

        private static readonly Counter<long> Attempts = Meter.CreateCounter<long>("massivejobs.job.attempts", "{attempt}",
            "Runs of jobs that ended, by outcome: completed, retried (failed, and published again for a retry), failed (failed " +
            "with no retries left: moved to the failed queue), interrupted (stopped by the shutdown, or not rescheduled: it runs again)");

        private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("massivejobs.job.duration", "s",
            "How long a job's run took");

        private static readonly Counter<long> Published = Meter.CreateCounter<long>("massivejobs.job.published", "{job}",
            "Jobs published to the broker (scheduled jobs, retries and periodic runs included)");

        private static readonly Counter<long> UnknownTag = Meter.CreateCounter<long>("massivejobs.message.unknown_tag", "{message}",
            "Messages whose job tag this app doesn't register: delayed for an app that knows it, or failed after UnknownJobTimeout");

        private static readonly Counter<long> Unreadable = Meter.CreateCounter<long>("massivejobs.message.unreadable", "{message}",
            "Messages that couldn't be read as a job, moved to the failed queue");

        private static readonly Counter<long> PeriodicRuns = Meter.CreateCounter<long>("massivejobs.periodic.runs", "{run}",
            "Runs of periodic jobs the periodic worker received, by outcome: started (the job was published), copy (a run already " +
            "handled), undefined (a job this app doesn't define), other_version (another definition of the job)");

        private static readonly Counter<long> ContinuationsSkipped = Meter.CreateCounter<long>("massivejobs.continuation.skipped", "{job}",
            "Continuations that weren't published because the job's outcome didn't meet their condition");

        // The started workers, for the jobs they run.
        private static readonly ConcurrentDictionary<Worker, byte> Workers = new ConcurrentDictionary<Worker, byte>();

        static MassiveJobsDiagnostics()
        {
            Meter.CreateObservableUpDownCounter("massivejobs.job.running", ObserveRunningJobs, "{job}", "Jobs running now");
        }

        public static void Register(Worker worker) => Workers.TryAdd(worker, 0);

        public static void Unregister(Worker worker) => Workers.TryRemove(worker, out _);

        /// <summary>
        /// The trace context to send with a published job, so that its runs link to this trace. Null without an activity,
        /// or with one whose id isn't in the W3C format.
        /// </summary>
        public static string? GetCurrentTraceParent()
        {
            var current = Activity.Current;
            return current?.IdFormat == ActivityIdFormat.W3C ? current.Id : null;
        }

        /// <summary>
        /// Starts the activity of a job's run: a root (the job can run long after it was published), linked to the trace that
        /// published it. Null if nothing listens, or it isn't sampled.
        /// </summary>
        public static Activity? StartRun(RawMessage message, JobInfo job, string queueName)
        {
            if (!Source.HasListeners()) return null;

            // Changes Activity.Current only for the caller's async flow (the run).
            Activity.Current = null;

            List<ActivityLink>? links = null;
            var traceParent = message.GetHeaderString(TraceParentHeader);
            if (traceParent != null && ActivityContext.TryParse(traceParent, null, out var publishedBy))
            {
                links = new List<ActivityLink> { new ActivityLink(publishedBy) };
            }

            var activity = Source.StartActivity(message.TypeTag ?? "job", ActivityKind.Consumer, default(ActivityContext), links: links);

            if (activity != null && activity.IsAllDataRequested)
            {
                // OpenTelemetry's messaging conventions, the closest there are to a job system's, and MassiveJobs' own.
                activity.SetTag("messaging.system", "massivejobs");
                activity.SetTag("messaging.operation.type", "process");
                activity.SetTag("messaging.destination.name", queueName);
                activity.SetTag(QueueTag, queueName);
                activity.SetTag(JobTagTag, message.TypeTag);
                activity.SetTag("massivejobs.attempt", (job.Retries ?? 0) + 1);
            }

            return activity;
        }

        /// <summary>The run's outcome, and its exception: retried and failed are errors.</summary>
        public static void SetOutcome(Activity? activity, string outcome, Exception? exception)
        {
            if (activity == null || !activity.IsAllDataRequested) return;

            activity.SetTag(OutcomeTag, outcome);

            if (exception != null)
            {
                activity.SetStatus(ActivityStatusCode.Error, exception.Message);

                // OpenTelemetry's exception event (Activity.AddException is .NET 9 and later).
                activity.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection
                {
                    { "exception.type", exception.GetType().FullName },
                    { "exception.message", exception.Message },
                    { "exception.stacktrace", exception.ToString() }
                }));
            }
        }

        public static void RecordRun(string queueName, string? jobTag, string outcome, TimeSpan duration)
        {
            if (!Attempts.Enabled && !Duration.Enabled) return;

            var tags = new TagList { { QueueTag, queueName }, { JobTagTag, jobTag }, { OutcomeTag, outcome } };

            Attempts.Add(1, tags);
            Duration.Record(duration.TotalSeconds, tags);
        }

        public static bool PublishedEnabled => Published.Enabled;

        public static void RecordPublished(string queueName, string? jobTag, int count)
        {
            Published.Add(count, new TagList { { QueueTag, queueName }, { JobTagTag, jobTag } });
        }

        public static void RecordUnknownTag(string queueName, string jobTag, string outcome)
        {
            UnknownTag.Add(1, new TagList { { QueueTag, queueName }, { JobTagTag, jobTag }, { OutcomeTag, outcome } });
        }

        /// <param name="jobTag">The continuation's tag if this app registers it, else null.</param>
        public static void RecordContinuationSkipped(string? jobTag)
        {
            ContinuationsSkipped.Add(1, new KeyValuePair<string, object?>(JobTagTag, jobTag));
        }

        public static void RecordUnreadable(string queueName)
        {
            Unreadable.Add(1, new KeyValuePair<string, object?>(QueueTag, queueName));
        }

        public static void RecordPeriodicRun(string periodicJobId, string outcome)
        {
            PeriodicRuns.Add(1, new KeyValuePair<string, object?>(PeriodicJobIdTag, periodicJobId), new KeyValuePair<string, object?>(OutcomeTag, outcome));
        }

        // One measurement per queue: an observable instrument mustn't report the same tags twice (several apps in a process).
        private static IEnumerable<Measurement<int>> ObserveRunningJobs()
        {
            return Workers.Keys
                .GroupBy(w => w.QueueName)
                .Select(g => new Measurement<int>(g.Sum(w => w.RunningJobs), new KeyValuePair<string, object?>(QueueTag, g.Key)));
        }
    }
}
