using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using MassiveJobs.Core.Serialization;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Runs jobs from an immediate or long-running queue: it holds up to a batch of jobs
    /// (<see cref="MassiveJobsOptions.BatchSize"/>, the prefetch count) and runs <see cref="MassiveJobsOptions.MaxDegreeOfParallelismPerWorker"/> of them at once.
    /// There's no barrier between batches: a slot takes the next job as soon as its job is done. Finished jobs are
    /// acknowledged together (<see cref="AckBatcher"/>).
    /// </summary>
    internal sealed class ImmediateWorker : Worker
    {
        // Delays of a message with an unknown job tag grow with the time the tag has been unknown, within these bounds.
        internal static readonly TimeSpan UnknownTagMinDelay = TimeSpan.FromSeconds(5);
        internal static readonly TimeSpan UnknownTagMaxDelay = TimeSpan.FromMinutes(1);

        private static readonly TimeSpan UnknownTagLogInterval = TimeSpan.FromMinutes(1);

        // When an unknown tag was last logged, so a backlog of them logs one warning per tag per interval.
        private readonly ConcurrentDictionary<string, DateTime> _unknownTagLoggedAt = new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

        // Round robin of the continuations over the queues of a kind.
        private int _nextContinuationQueue;

        public ImmediateWorker(WorkerType workerType, int index, IServiceProvider serviceProvider)
            : base(workerType, index, serviceProvider, serviceProvider.GetRequiredService<ILogger<ImmediateWorker>>())
        {
            var batchSize = Options.GetBatchSize(workerType == WorkerType.LongRunning);
            ReceiverOptions = new ReceiverOptions { PrefetchCount = (ushort)batchSize };
            AckThreshold = Math.Max(1, batchSize / 2);
        }

        protected override ReceiverOptions ReceiverOptions { get; }

        private int AckThreshold { get; }

        protected override async Task ProcessAsync(IMessageReceiver receiver, CancellationToken stoppingToken, CancellationToken jobsToken)
        {
            var batcher = new AckBatcher(receiver, AckThreshold, TimeProvider);

            // Cancelled when the worker stops or a consumer loop fails: the loops stop taking new messages. Jobs that are
            // already running keep jobsToken and finish (and are acknowledged) before the receiver is disposed; messages
            // received but not started are redelivered.
            using (var processingSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                var parallelism = Math.Max(1, Options.MaxDegreeOfParallelismPerWorker);

                var loops = Enumerable.Range(0, parallelism)
                    .Select(_ => Task.Run(() => ConsumeAsync(receiver, batcher, processingSource, jobsToken), CancellationToken.None))
                    .ToList();

                try
                {
                    await Task.WhenAll(loops).ConfigureAwait(false);
                }
                finally
                {
                    // Finished jobs must not be redelivered after a stop or a failure of another job's processing.
                    try
                    {
                        await batcher.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.AckFailed(Logger, ex, QueueName);
                    }
                }
            }
        }

        private async Task ConsumeAsync(IMessageReceiver receiver, AckBatcher batcher, CancellationTokenSource processingSource, CancellationToken jobsToken)
        {
            var reader = receiver.Messages;
            var token = processingSource.Token;

            try
            {
                while (await reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (!token.IsCancellationRequested && batcher.TryTake(reader, out var message))
                    {
                        await HandleAsync(receiver, batcher, message, jobsToken).ConfigureAwait(false);
                    }

                    // Nothing to run right now: acknowledge what's finished, so it isn't held while the queue is idle.
                    await batcher.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch
            {
                await processingSource.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        private async Task HandleAsync(IMessageReceiver receiver, AckBatcher batcher, RawMessage message, CancellationToken jobsToken)
        {
            if (HasUnknownTag(message))
            {
                await HandleUnknownTagAsync(receiver, batcher, message, jobsToken).ConfigureAwait(false);
                return;
            }

            var scope = ServiceProvider.CreateScope();

            // Set when the job is abandoned: its task still uses the scope's services, so the scope is disposed after it.
            Task? scopeInUseUntil = null;
            try
            {
                // The job of a periodic job with DisableConcurrentExecution: it reports back once it has finished, and
                // its retries carry the id on.
                var periodicJobId = message.GetHeaderString(PeriodicJobIdHeader);

                if (!TryDeserializeJob(message, scope, out var job, out var error))
                {
                    // Failed: its continuations can still be read (they don't need the arguments' types).
                    await PublishContinuationsOrRequeueAsync(receiver, batcher, message, TryReadContinuations(message), false).ConfigureAwait(false);
                    await MoveToFailedQueueAsync(receiver, message, error, jobsToken).ConfigureAwait(false);
                    batcher.Settled(message.DeliveryTag);
                    MassiveJobsDiagnostics.RecordUnreadable(QueueName);
                    if (periodicJobId != null) await ReportPeriodicDoneAsync(periodicJobId).ConfigureAwait(false);
                    return;
                }

                job.PeriodicJobId = periodicJobId;

                var startedAt = TimeProvider.GetTimestamp();
                var outcome = MassiveJobsDiagnostics.Completed;
                Exception? failure = null;

                // The job's own activities (HttpClient's, EF's) are inside this one, and so is the publish of its retry, which
                // links the retry to this run.
                using (var activity = MassiveJobsDiagnostics.StartRun(message, job, QueueName))
                {
                    try
                    {
                        try
                        {
                            var jobRunner = scope.ServiceProvider.GetRequiredService<IJobRunner>();
                            try
                            {
                                await RunJobAsync(jobRunner, job, scope, jobsToken).ConfigureAwait(false);
                            }
                            catch (JobAbandonedException abandoned)
                            {
                                scopeInUseUntil = abandoned.Ended;
                                throw;
                            }
                        }
                        catch (Exception ex) when (jobsToken.IsCancellationRequested)
                        {
                            // Cancelled by the shutdown. Whatever it threw (a cancelled database command, say, throws the
                            // provider's own exception), it's not a failure: no retry is counted. The message isn't acknowledged,
                            // so the job runs again.
                            Log.JobCancelledByShutdown(Logger, job.JobType, ex.GetSummary());
                            outcome = MassiveJobsDiagnostics.Interrupted;
                            return;
                        }
                        catch (Exception ex)
                        {
                            Log.JobFailed(Logger, ex, job.JobType, job.Retries ?? 0);
                            failure = ex;

                            try
                            {
                                var jobPublisher = scope.ServiceProvider.GetRequiredService<IJobPublisher>();
                                await jobPublisher.RescheduleJobAsync(job, ex, CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (Exception rescheduleEx)
                            {
                                // H1: only this message goes back to the queue. The broker is evidently failing, so the
                                // worker restarts with backoff instead of retrying the message in a tight loop.
                                outcome = MassiveJobsDiagnostics.Interrupted;

                                await receiver.RejectAsync(message.DeliveryTag, true, CancellationToken.None).ConfigureAwait(false);
                                batcher.Settled(message.DeliveryTag);

                                throw new InvalidOperationException(
                                    $"Failed rescheduling job {job.JobType} after it failed. The message was requeued.", rescheduleEx);
                            }

                            // Retries counts the failures, this one included.
                            outcome = job.Retries > Jobs.GetRegistration(job).GetMaxRetries(Options) ? MassiveJobsDiagnostics.Failed : MassiveJobsDiagnostics.Retried;
                        }
                    }
                    finally
                    {
                        MassiveJobsDiagnostics.SetOutcome(activity, outcome, failure);
                        MassiveJobsDiagnostics.RecordRun(QueueName, message.TypeTag, outcome, TimeProvider.GetElapsedTime(startedAt));
                    }

                    // Finished: it succeeded, or it failed and went to the failed queue. Inside the run's activity, so the
                    // continuations' runs link to it.
                    if (outcome != MassiveJobsDiagnostics.Retried)
                    {
                        await PublishContinuationsOrRequeueAsync(receiver, batcher, message, job.Continuations, outcome == MassiveJobsDiagnostics.Completed)
                            .ConfigureAwait(false);
                    }
                }

                // Finished: it succeeded, or it failed and went to the failed queue. Not while it waits for a retry.
                if (periodicJobId != null && outcome != MassiveJobsDiagnostics.Retried)
                {
                    await ReportPeriodicDoneAsync(periodicJobId).ConfigureAwait(false);
                }

                await batcher.FinishedAsync(message.DeliveryTag, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                if (scopeInUseUntil == null) scope.Dispose();
                else DisposeAfter(scope, scopeInUseUntil);
            }
        }

        /// <summary>
        /// Tells the periodic worker that the job of a periodic job with DisableConcurrentExecution has finished, so its
        /// next run publishes it again. If that fails, the job still counts as finished (the message is acknowledged): the
        /// periodic worker skips its runs until the time it allowed for all of the job's attempts is over.
        /// </summary>
        private async Task ReportPeriodicDoneAsync(string periodicJobId)
        {
            try
            {
                await MessagePublisher.PublishAsync(Options.Names.Periodic, new[] { PeriodicDone.Create(periodicJobId) }, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.PeriodicDoneFailed(Logger, ex, periodicJobId);
            }
        }

        /// <summary>
        /// Publishes the continuations of a job that has finished, before its message is acknowledged. If that fails, the
        /// message goes back to the queue and the worker restarts (like a failed reschedule, H1): the job runs again.
        /// </summary>
        private async Task PublishContinuationsOrRequeueAsync(IMessageReceiver receiver, AckBatcher batcher, RawMessage message,
            List<JobContinuationEntry>? continuations, bool succeeded)
        {
            if (continuations == null) return;

            try
            {
                await PublishContinuationsAsync(message, continuations, succeeded).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await receiver.RejectAsync(message.DeliveryTag, true, CancellationToken.None).ConfigureAwait(false);
                batcher.Settled(message.DeliveryTag);

                throw new InvalidOperationException($"Failed publishing the continuations of job '{message.TypeTag}'. The message was requeued.", ex);
            }
        }

        /// <summary>
        /// The continuations whose condition the job's outcome meets go to the immediate or long-running queues (by their
        /// timeout), as they are: not deserialized, so a continuation this app doesn't register doesn't fail the job (where
        /// it runs, the unknown-tag rules apply as to any job). A continuation that's skipped counts as failed,
        /// so its own continuations are decided here too.
        /// </summary>
        private async Task PublishContinuationsAsync(RawMessage message, List<JobContinuationEntry> continuations, bool succeeded)
        {
            var traceParent = MassiveJobsDiagnostics.GetCurrentTraceParent() ?? message.GetHeaderString(MassiveJobsDiagnostics.TraceParentHeader);
            var perQueue = new Dictionary<string, List<RawMessage>>();

            CollectContinuations(message.TypeTag, continuations, succeeded, traceParent, TimeProvider.UtcNow(), perQueue);

            foreach (var kvp in perQueue)
            {
                await MessagePublisher.PublishAsync(kvp.Key, kvp.Value, CancellationToken.None).ConfigureAwait(false);

                if (!MassiveJobsDiagnostics.PublishedEnabled) continue;

                foreach (var published in kvp.Value)
                {
                    // Only registered tags are metric tags.
                    MassiveJobsDiagnostics.RecordPublished(kvp.Key, Jobs.TryGetByTag(published.TypeTag!, out _) ? published.TypeTag : null, 1);
                }
            }
        }

        private void CollectContinuations(string? jobTag, List<JobContinuationEntry> continuations, bool succeeded, string? traceParent,
            DateTime now, Dictionary<string, List<RawMessage>> perQueue)
        {
            foreach (var continuation in continuations)
            {
                var runs = continuation.When == JobContinuation.OnFinish || (continuation.When == JobContinuation.OnSuccess) == succeeded;

                int? timeoutMs;
                List<JobContinuationEntry>? nested;
                try
                {
                    (timeoutMs, nested) = DefaultSerializer.ReadEnvelope(continuation.Body!);
                }
                catch (Exception ex) when (IsUnreadable(ex))
                {
                    // Bad data, not a broker failure: the job is done. The continuation, whatever its condition (its own
                    // continuations can't be decided), goes to the failed queue as it is.
                    var error = $"A continuation of job '{jobTag}' that can't be read: {ex.GetSummary()}";
                    Log.ContinuationUnreadable(Logger, continuation.Tag, jobTag, Options.FailedQueueName, ex.GetSummary());
                    MassiveJobsDiagnostics.RecordUnreadable(QueueName);

                    AddMessage(perQueue, Options.FailedQueueName, new RawMessage
                    {
                        TypeTag = continuation.Tag,
                        Body = continuation.Body!,
                        IsPersistent = true,
                        Headers = new Dictionary<string, object?> { [ErrorHeader] = error }
                    });
                    continue;
                }

                if (!runs)
                {
                    Log.ContinuationSkipped(Logger, continuation.Tag, jobTag, continuation.When, succeeded ? "succeeded" : "failed");
                    MassiveJobsDiagnostics.RecordContinuationSkipped(Jobs.TryGetByTag(continuation.Tag!, out _) ? continuation.Tag : null);

                    if (nested != null) CollectContinuations(continuation.Tag, nested, false, traceParent, now, perQueue);
                    continue;
                }

                AddMessage(perQueue, GetContinuationQueue(timeoutMs), new RawMessage
                {
                    TypeTag = continuation.Tag,
                    Body = continuation.Body!,
                    IsPersistent = true,
                    DeliverAtUtc = GetDeliveryTime(now, continuation.Delay),
                    Headers = traceParent == null ? null : new Dictionary<string, object?> { [MassiveJobsDiagnostics.TraceParentHeader] = traceParent }
                });
            }
        }

        private static void AddMessage(Dictionary<string, List<RawMessage>> perQueue, string queue, RawMessage message)
        {
            if (!perQueue.TryGetValue(queue, out var messages))
            {
                messages = new List<RawMessage>();
                perQueue.Add(queue, messages);
            }

            messages.Add(message);
        }

        // What reading an envelope throws for bad data (Utf8JsonReader's errors, a value of the wrong type or range).
        private static bool IsUnreadable(Exception ex) => ex is System.Text.Json.JsonException || ex is InvalidOperationException || ex is FormatException;

        // A delay counts from the job's finish. Never past DateTime's range, whatever a message says.
        private static DateTime? GetDeliveryTime(DateTime now, TimeSpan? delay)
        {
            if (!(delay is TimeSpan d) || d <= TimeSpan.Zero) return null;
            return d < DateTime.MaxValue - now ? now + d : DateTime.MaxValue;
        }

        // Like DefaultJobPublisher's routing of a job that runs now.
        private string GetContinuationQueue(int? timeoutMs)
        {
            var longRunning = timeoutMs.HasValue && TimeSpan.FromMilliseconds(timeoutMs.Value) >= Options.LongRunningThreshold;
            var queues = longRunning ? Options.Names.LongRunning : Options.Names.Immediate;

            if (queues.Length == 0)
            {
                throw new InvalidOperationException($"Cannot publish a continuation to the {(longRunning ? "long-running" : "immediate")} queues: their count is 0");
            }

            return queues[(Interlocked.Increment(ref _nextContinuationQueue) & int.MaxValue) % queues.Length];
        }

        /// <summary>The continuations of a message whose job can't be read; none if its body isn't an envelope either.</summary>
        private static List<JobContinuationEntry>? TryReadContinuations(RawMessage message)
        {
            try
            {
                return DefaultSerializer.ReadEnvelope(message.Body).Continuations;
            }
            catch (Exception ex) when (IsUnreadable(ex))
            {
                return null;
            }
        }

        private void DisposeAfter(IServiceScope scope, Task ended)
        {
            _ = ended.ContinueWith(_ => scope.SafeDispose(Logger), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// <summary>
        /// A job this app doesn't register: during a rolling deploy, probably one that only the new version knows. The
        /// message goes back to this queue, unchanged and delayed, so that an app that knows the job can get it. Once the
        /// tag has been unknown for <see cref="MassiveJobsOptions.UnknownJobTimeout"/>, it goes to the failed queue.
        /// Republished rather than rejected: a requeue would come straight back, and count toward the delivery limit.
        /// </summary>
        private async Task HandleUnknownTagAsync(IMessageReceiver receiver, AckBatcher batcher, RawMessage message, CancellationToken jobsToken)
        {
            var tag = message.TypeTag!; // HasUnknownTag: not empty
            var now = TimeProvider.UtcNow();
            var since = GetUnknownSince(message) ?? now;
            var unknownFor = now - since;
            var timeout = Options.UnknownJobTimeout;

            if (unknownFor >= timeout)
            {
                await PublishContinuationsOrRequeueAsync(receiver, batcher, message, TryReadContinuations(message), false).ConfigureAwait(false);
                await MoveToFailedQueueAsync(receiver, message,
                    $"Job tag '{tag}' isn't registered (unknown for {unknownFor})", jobsToken).ConfigureAwait(false);
                batcher.Settled(message.DeliveryTag);
                MassiveJobsDiagnostics.RecordUnknownTag(QueueName, tag, MassiveJobsDiagnostics.Failed);

                var periodicJobId = message.GetHeaderString(PeriodicJobIdHeader);
                if (periodicJobId != null) await ReportPeriodicDoneAsync(periodicJobId).ConfigureAwait(false);
                return;
            }

            // Grows with the time the tag has been unknown (5 s, 5 s, 10 s, 20 s, 40 s, 1 min, ...), but never past the timeout.
            var delay = unknownFor < UnknownTagMinDelay ? UnknownTagMinDelay : unknownFor > UnknownTagMaxDelay ? UnknownTagMaxDelay : unknownFor;
            if (delay > timeout - unknownFor) delay = timeout - unknownFor;

            LogUnknownTag(tag, now);

            var delayed = CopyForRepublish(message);
            delayed.Headers![UnknownSinceHeader] = new DateTimeOffset(since).ToUnixTimeMilliseconds();
            delayed.DeliverAtUtc = now + delay;

            try
            {
                await MessagePublisher.PublishAsync(QueueName, new[] { delayed }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Like a failed reschedule (H1): this message goes back to the queue, the worker restarts with backoff.
                await receiver.RejectAsync(message.DeliveryTag, true, CancellationToken.None).ConfigureAwait(false);
                batcher.Settled(message.DeliveryTag);

                throw new InvalidOperationException($"Failed delaying a message with unknown job tag '{message.TypeTag}'. The message was requeued.", ex);
            }

            await batcher.FinishedAsync(message.DeliveryTag, CancellationToken.None).ConfigureAwait(false);
            MassiveJobsDiagnostics.RecordUnknownTag(QueueName, tag, MassiveJobsDiagnostics.Delayed);
        }

        private void LogUnknownTag(string tag, DateTime now)
        {
            var due = true;
            _unknownTagLoggedAt.AddOrUpdate(tag, now, (_, last) =>
            {
                if (now - last < UnknownTagLogInterval)
                {
                    due = false;
                    return last;
                }

                return now;
            });

            if (due)
            {
                Log.UnknownJobTag(Logger, tag, QueueName, Options.UnknownJobTimeout, Options.FailedQueueName);
            }
        }

        private static DateTime? GetUnknownSince(RawMessage message)
        {
            if (message.Headers == null || !message.Headers.TryGetValue(UnknownSinceHeader, out var value) || value == null) return null;

            long unixMs;
            switch (value)
            {
                case long l:
                    unixMs = l;
                    break;
                case int i:
                    unixMs = i;
                    break;
                case byte[] bytes when long.TryParse(System.Text.Encoding.UTF8.GetString(bytes), out var parsed):
                    unixMs = parsed;
                    break;
                case string s when long.TryParse(s, out var parsed):
                    unixMs = parsed;
                    break;
                default:
                    return null;
            }

            return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime;
        }
    }
}
