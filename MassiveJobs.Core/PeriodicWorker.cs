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
    /// Handles a periodic queue. The periodic queue is the registry of periodic jobs: it holds one live definition per
    /// group key, and this worker (the queue's single active consumer) holds every definition unacknowledged. When a
    /// definition is due, the worker publishes the run as an immediate job and the next definition back to the
    /// periodic queue, then acknowledges the old one.
    /// <para>
    /// De-duplication, unchanged from 0.4x: a definition published by the app (no <c>LastRunTimeUtc</c>) is discarded
    /// if one is already held for its group key, so app restarts don't add duplicates; a definition with
    /// <c>LastRunTimeUtc</c> (the worker's own continuations, and <c>CancelPeriodic</c>) replaces the held one.
    /// </para>
    /// <para>
    /// Holding definitions indefinitely would trip the broker's consumer timeout, so each one is <b>refreshed</b> every
    /// <see cref="MassiveJobsSettings.PeriodicRefreshInterval"/>: the worker publishes an unchanged copy with the
    /// <see cref="RefreshHeader"/> to its own queue and acknowledges the old delivery. A refreshed copy replaces the
    /// held definition like a continuation does.
    /// </para>
    /// </summary>
    internal sealed class PeriodicWorker : Worker
    {
        public const string RefreshHeader = "massivejobs-refresh";

        public PeriodicWorker(int index, IServiceProvider serviceProvider)
            : base(WorkerType.Periodic, index, serviceProvider, serviceProvider.GetRequiredService<ILogger<PeriodicWorker>>())
        {
        }

        // The worker must see every definition to de-duplicate, so it takes them all.
        protected override ReceiverOptions ReceiverOptions { get; } = new ReceiverOptions { PrefetchCount = 0 };

        protected override async Task ProcessAsync(IMessageReceiver receiver, CancellationToken stoppingToken)
        {
            var held = new Dictionary<string, HeldDefinition>();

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

        private async Task OnMessageAsync(IMessageReceiver receiver, RawMessage message, Dictionary<string, HeldDefinition> held, CancellationToken token)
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

            var toAck = new List<ulong>();
            var now = DateTime.UtcNow;
            var isRefresh = message.Headers != null && message.Headers.ContainsKey(RefreshHeader);
            var key = job.GroupKey ?? string.Empty;

            lock (held)
            {
                var accept = true;

                if (job.PeriodicRunInfo == null)
                {
                    // Not a periodic job (shouldn't be in this queue): run it when due, like 0.4x did.
                    held[NonPeriodicKey(message.DeliveryTag)] = new HeldDefinition(message, job, job.RunAtUtc ?? DateTime.MinValue, now);
                    return;
                }

                if (held.TryGetValue(key, out var existing))
                {
                    if (!job.PeriodicRunInfo.LastRunTimeUtc.HasValue && !isRefresh)
                    {
                        // Published again by the app (e.g. on restart) while a definition is live: keep the live one.
                        toAck.Add(message.DeliveryTag);
                        accept = false;
                    }
                    else
                    {
                        held.Remove(key);
                        toAck.Add(existing.Message.DeliveryTag);
                    }
                }

                if (accept)
                {
                    bool hasNextRun;
                    try
                    {
                        hasNextRun = job.PeriodicRunInfo.SetNextRunTime(job.RunAtUtc, now);
                    }
                    catch (Exception ex)
                    {
                        // Cron evaluation can throw. Drop the definition rather than fail the worker.
                        Logger.LogError(ex, "Failed computing the next run of periodic job {GroupKey} (last run {LastRunUtc})",
                            key, job.PeriodicRunInfo.LastRunTimeUtc);
                        hasNextRun = false;
                    }

                    if (hasNextRun)
                    {
                        held[key] = new HeldDefinition(message, job, job.PeriodicRunInfo.NextRunTime, now);
                    }
                    else
                    {
                        // Ended (EndAtUtc passed) or cancelled (CancelPeriodic)
                        toAck.Add(message.DeliveryTag);
                    }
                }
            }

            foreach (var tag in toAck)
            {
                await receiver.AckAsync(tag, CancellationToken.None).ConfigureAwait(false);
            }
        }

        private async Task DispatchLoopAsync(IMessageReceiver receiver, Dictionary<string, HeldDefinition> held, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(ScheduledWorker.CheckInterval, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var now = DateTime.UtcNow;
                List<HeldDefinition> due;
                List<HeldDefinition> toRefresh;

                lock (held)
                {
                    due = held.Values.Where(d => d.DueUtc <= now).ToList();
                    foreach (var d in due) held.Remove(KeyOf(d));

                    toRefresh = held.Values.Where(d => now - d.HeldSinceUtc >= Settings.PeriodicRefreshInterval).ToList();
                    foreach (var d in toRefresh) held.Remove(KeyOf(d));
                }

                if (due.Count > 0)
                {
                    using (var scope = ServiceProvider.CreateScope())
                    {
                        var jobPublisher = scope.ServiceProvider.GetRequiredService<IJobPublisher>();

                        await jobPublisher.PublishAsync(due.Select(d => d.Job.ToImmediateJob()), token).ConfigureAwait(false);

                        var continuations = due.Where(d => d.Job.PeriodicRunInfo != null).Select(d => d.Job).ToList();
                        foreach (var job in continuations) job.PeriodicRunInfo.LastRunTimeUtc = now;

                        await jobPublisher.PublishAsync(continuations, token).ConfigureAwait(false);
                    }

                    foreach (var d in due)
                    {
                        await receiver.AckAsync(d.Message.DeliveryTag, CancellationToken.None).ConfigureAwait(false);
                    }
                }

                if (toRefresh.Count > 0)
                {
                    var copies = toRefresh.Select(d =>
                    {
                        var copy = CopyForRepublish(d.Message);
                        copy.Headers[RefreshHeader] = now.ToString("O");
                        return copy;
                    }).ToList();

                    await MessagePublisher.PublishAsync(QueueName, copies, token).ConfigureAwait(false);

                    foreach (var d in toRefresh)
                    {
                        await receiver.AckAsync(d.Message.DeliveryTag, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
        }

        private static string NonPeriodicKey(ulong deliveryTag) => "\0non-periodic:" + deliveryTag;

        private static string KeyOf(HeldDefinition definition)
            => definition.Job.PeriodicRunInfo == null
                ? NonPeriodicKey(definition.Message.DeliveryTag)
                : definition.Job.GroupKey ?? string.Empty;

        private sealed class HeldDefinition
        {
            public HeldDefinition(RawMessage message, JobInfo job, DateTime dueUtc, DateTime heldSinceUtc)
            {
                Message = message;
                Job = job;
                DueUtc = dueUtc;
                HeldSinceUtc = heldSinceUtc;
            }

            public RawMessage Message { get; }
            public JobInfo Job { get; }
            public DateTime DueUtc { get; }
            public DateTime HeldSinceUtc { get; }
        }
    }
}
