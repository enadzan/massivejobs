using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
