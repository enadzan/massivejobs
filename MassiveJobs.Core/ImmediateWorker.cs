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
    /// (<see cref="MassiveJobsSettings.BatchSize"/>, the prefetch count) and runs <see cref="MassiveJobsSettings.MaxDegreeOfParallelismPerWorker"/> of them at once.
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
            var batchSize = Settings.GetBatchSize(workerType == WorkerType.LongRunning);
            ReceiverOptions = new ReceiverOptions { PrefetchCount = (ushort)batchSize };
            AckThreshold = Math.Max(1, batchSize / 2);
        }

        protected override ReceiverOptions ReceiverOptions { get; }

        private int AckThreshold { get; }

        protected override async Task ProcessAsync(IMessageReceiver receiver, CancellationToken stoppingToken)
        {
            var batcher = new AckBatcher(receiver, AckThreshold, TimeProvider);

            // Cancelled when a consumer loop fails, so the others stop taking new messages. Jobs that are already
            // running keep stoppingToken and finish (and are acknowledged) before the receiver is disposed.
            using (var processingSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                var parallelism = Math.Max(1, Settings.MaxDegreeOfParallelismPerWorker);

                var loops = Enumerable.Range(0, parallelism)
                    .Select(_ => Task.Run(() => ConsumeAsync(receiver, batcher, processingSource, stoppingToken), CancellationToken.None))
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
                        Logger.LogWarning(ex, "Failed acknowledging finished jobs of {QueueName}; they will run again", QueueName);
                    }
                }
            }
        }

        private async Task ConsumeAsync(IMessageReceiver receiver, AckBatcher batcher, CancellationTokenSource processingSource, CancellationToken stoppingToken)
        {
            var reader = receiver.Messages;
            var token = processingSource.Token;

            try
            {
                while (await reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (!token.IsCancellationRequested && batcher.TryTake(reader, out var message))
                    {
                        await HandleAsync(receiver, batcher, message, stoppingToken).ConfigureAwait(false);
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
                processingSource.Cancel();
                throw;
            }
        }

        private async Task HandleAsync(IMessageReceiver receiver, AckBatcher batcher, RawMessage message, CancellationToken stoppingToken)
        {
            if (HasUnknownTag(message))
            {
                await HandleUnknownTagAsync(receiver, batcher, message, stoppingToken).ConfigureAwait(false);
                return;
            }

            using (var scope = ServiceProvider.CreateScope())
            {
                if (!TryDeserializeJob(message, scope, out var job, out var error))
                {
                    await MoveToFailedQueueAsync(receiver, message, error, stoppingToken).ConfigureAwait(false);
                    batcher.Settled(message.DeliveryTag);
                    return;
                }

                try
                {
                    var jobRunner = scope.ServiceProvider.GetRequiredService<IJobRunner>();
                    await jobRunner.RunJobAsync(job, scope, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // The worker is stopping. The message isn't acknowledged, so the job is redelivered.
                    return;
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Job {JobType} failed (previous retries: {Retries})", job.JobType, job.Retries ?? 0);

                    try
                    {
                        var jobPublisher = scope.ServiceProvider.GetRequiredService<IJobPublisher>();
                        await jobPublisher.RescheduleJobAsync(job, ex, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception rescheduleEx)
                    {
                        // H1: only this message goes back to the queue. The broker is evidently failing, so the
                        // worker restarts with backoff instead of retrying the message in a tight loop.
                        await receiver.RejectAsync(message.DeliveryTag, true, CancellationToken.None).ConfigureAwait(false);
                        batcher.Settled(message.DeliveryTag);

                        throw new InvalidOperationException(
                            $"Failed rescheduling job {job.JobType} after it failed. The message was requeued.", rescheduleEx);
                    }
                }

                await batcher.FinishedAsync(message.DeliveryTag, CancellationToken.None).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A job this app doesn't register: during a rolling deploy, probably one that only the new version knows. The
        /// message goes back to this queue, unchanged and delayed, so that an app that knows the job can get it. Once the
        /// tag has been unknown for <see cref="MassiveJobsSettings.UnknownJobTimeout"/>, it goes to the failed queue.
        /// Republished rather than rejected: a requeue would come straight back, and count toward the delivery limit.
        /// </summary>
        private async Task HandleUnknownTagAsync(IMessageReceiver receiver, AckBatcher batcher, RawMessage message, CancellationToken stoppingToken)
        {
            var now = TimeProvider.UtcNow();
            var since = GetUnknownSince(message) ?? now;
            var unknownFor = now - since;
            var timeout = Settings.UnknownJobTimeout;

            if (unknownFor >= timeout)
            {
                await MoveToFailedQueueAsync(receiver, message,
                    $"Job tag '{message.TypeTag}' isn't registered (unknown for {unknownFor})", stoppingToken).ConfigureAwait(false);
                batcher.Settled(message.DeliveryTag);
                return;
            }

            // Grows with the time the tag has been unknown (5 s, 5 s, 10 s, 20 s, 40 s, 1 min, ...), but never past the timeout.
            var delay = unknownFor < UnknownTagMinDelay ? UnknownTagMinDelay : unknownFor > UnknownTagMaxDelay ? UnknownTagMaxDelay : unknownFor;
            if (delay > timeout - unknownFor) delay = timeout - unknownFor;

            LogUnknownTag(message.TypeTag, now);

            var delayed = CopyForRepublish(message);
            delayed.Headers[UnknownSinceHeader] = new DateTimeOffset(since).ToUnixTimeMilliseconds();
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
                Logger.LogWarning("Job tag {JobTag} in {QueueName} isn't registered in this app; delaying its messages for an app that knows it " +
                    "(after {UnknownJobTimeout} they go to {FailedQueueName})", tag, QueueName, Settings.UnknownJobTimeout, Settings.FailedQueueName);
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
