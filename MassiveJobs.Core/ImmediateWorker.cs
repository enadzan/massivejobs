using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Runs jobs from an immediate or long-running queue, <see cref="MassiveJobsSettings.MaxDegreeOfParallelismPerWorker"/>
    /// at a time. Each message is acknowledged on its own once its job succeeded or was rescheduled.
    /// </summary>
    internal sealed class ImmediateWorker : Worker
    {
        public ImmediateWorker(WorkerType workerType, int index, IServiceProvider serviceProvider)
            : base(workerType, index, serviceProvider, serviceProvider.GetRequiredService<ILogger<ImmediateWorker>>())
        {
        }

        protected override ReceiverOptions ReceiverOptions { get; } = new ReceiverOptions();

        protected override async Task ProcessAsync(IMessageReceiver receiver, CancellationToken stoppingToken)
        {
            // Cancelled when a consumer loop fails, so the others stop taking new messages. Jobs that are already
            // running keep stoppingToken and finish (and are acknowledged) before the receiver is disposed.
            using (var processingSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                var parallelism = Math.Max(1, Settings.MaxDegreeOfParallelismPerWorker);

                var loops = Enumerable.Range(0, parallelism)
                    .Select(_ => Task.Run(() => ConsumeAsync(receiver, processingSource, stoppingToken), CancellationToken.None))
                    .ToList();

                await Task.WhenAll(loops).ConfigureAwait(false);
            }
        }

        private async Task ConsumeAsync(IMessageReceiver receiver, CancellationTokenSource processingSource, CancellationToken stoppingToken)
        {
            try
            {
                await ReadAllAsync(receiver, msg => HandleAsync(receiver, msg, stoppingToken), processingSource.Token).ConfigureAwait(false);
            }
            catch
            {
                processingSource.Cancel();
                throw;
            }
        }

        private async Task HandleAsync(IMessageReceiver receiver, RawMessage message, CancellationToken stoppingToken)
        {
            using (var scope = ServiceProvider.CreateScope())
            {
                if (!TryDeserializeJob(message, scope, out var job, out var error))
                {
                    await MoveToFailedQueueAsync(receiver, message, error, stoppingToken).ConfigureAwait(false);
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

                        throw new InvalidOperationException(
                            $"Failed rescheduling job {job.JobType} after it failed. The message was requeued.", rescheduleEx);
                    }
                }

                await receiver.AckAsync(message.DeliveryTag, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
