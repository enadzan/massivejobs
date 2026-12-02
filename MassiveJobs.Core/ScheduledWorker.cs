using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Handles the scheduled queues and the error (retry) queue. A job due within
    /// <see cref="MassiveJobsSettings.SchedulingHorizon"/> is held, unacknowledged, until it's due, then published as an
    /// immediate job and acknowledged. A job due later is published to the broker's delay queues, which bring it back
    /// to this queue closer to its time, and acknowledged at once (C1/C2). Nothing is held for long, so the broker's
    /// consumer timeout and the prefetch limit no longer matter.
    /// </summary>
    internal sealed class ScheduledWorker : Worker
    {
        internal static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(250);

        public ScheduledWorker(WorkerType workerType, int index, IServiceProvider serviceProvider)
            : base(workerType, index, serviceProvider, serviceProvider.GetRequiredService<ILogger<ScheduledWorker>>())
        {
        }

        protected override ReceiverOptions ReceiverOptions { get; } = new ReceiverOptions();

        protected override async Task ProcessAsync(IMessageReceiver receiver, CancellationToken stoppingToken)
        {
            var held = new List<HeldJob>();

            using (var processingSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                var token = processingSource.Token;

                var readTask = Task.Run(async () =>
                {
                    try
                    {
                        await ReadAllAsync(receiver, msg => OnMessageAsync(receiver, msg, held, token), token).ConfigureAwait(false);
                    }
                    finally
                    {
                        // Receiver completed or failed: stop the dispatcher too.
                        processingSource.Cancel();
                    }
                }, CancellationToken.None);

                var dispatchTask = Task.Run(async () =>
                {
                    try
                    {
                        await DispatchLoopAsync(receiver, held, token).ConfigureAwait(false);
                    }
                    catch
                    {
                        processingSource.Cancel();
                        throw;
                    }
                }, CancellationToken.None);

                await Task.WhenAll(readTask, dispatchTask).ConfigureAwait(false);
            }
        }

        private async Task OnMessageAsync(IMessageReceiver receiver, RawMessage message, List<HeldJob> held, CancellationToken token)
        {
            JobInfo job;
            string error;

            using (var scope = ServiceProvider.CreateScope())
            {
                if (!TryDeserializeJob(message, scope, out job, out error))
                {
                    await MoveToFailedQueueAsync(receiver, message, error, token).ConfigureAwait(false);
                    return;
                }
            }

            var dueUtc = job.RunAtUtc ?? DateTime.MinValue;
            var remaining = dueUtc - DateTime.UtcNow;

            if (remaining > Settings.SchedulingHorizon)
            {
                await MessagePublisher.PublishDelayedAsync(QueueName, new[] { CopyForRepublish(message) }, remaining, token).ConfigureAwait(false);
                await receiver.AckAsync(message.DeliveryTag, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            lock (held)
            {
                held.Add(new HeldJob(message.DeliveryTag, job, dueUtc));
            }
        }

        private async Task DispatchLoopAsync(IMessageReceiver receiver, List<HeldJob> held, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(CheckInterval, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                List<HeldJob> due;
                var now = DateTime.UtcNow;

                lock (held)
                {
                    due = held.Where(h => h.DueUtc <= now).ToList();
                    if (due.Count == 0) continue;

                    held.RemoveAll(h => h.DueUtc <= now);
                }

                using (var scope = ServiceProvider.CreateScope())
                {
                    var jobPublisher = scope.ServiceProvider.GetRequiredService<IJobPublisher>();
                    await jobPublisher.PublishAsync(due.Select(h => h.Job.ToImmediateJob()), token).ConfigureAwait(false);
                }

                foreach (var job in due)
                {
                    await receiver.AckAsync(job.DeliveryTag, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        private sealed class HeldJob
        {
            public HeldJob(ulong deliveryTag, JobInfo job, DateTime dueUtc)
            {
                DeliveryTag = deliveryTag;
                Job = job;
                DueUtc = dueUtc;
            }

            public ulong DeliveryTag { get; }
            public JobInfo Job { get; }
            public DateTime DueUtc { get; }
        }
    }
}
