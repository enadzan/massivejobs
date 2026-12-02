using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Consumes one queue. Owns its receiver: when the receiver is lost (broker disconnect, channel closed, consumer
    /// cancelled by the broker) or processing fails, the worker disposes it and creates a new one after a backoff.
    /// Other workers are not affected.
    /// </summary>
    internal abstract class Worker
    {
        /// <summary>Header set on messages moved to the failed queue because they couldn't be deserialized.</summary>
        public const string ErrorHeader = "massivejobs-error";

        /// <summary>Header with the queue a message was moved from.</summary>
        public const string OriginalQueueHeader = "massivejobs-original-queue";

        /// <summary>
        /// Header on a message whose job tag a worker didn't know: when that was first seen (Unix milliseconds).
        /// Not <c>x-</c>: <see cref="CopyForRepublish"/> keeps it.
        /// </summary>
        public const string UnknownSinceHeader = "massivejobs-unknown-since";

        private static readonly TimeSpan[] RestartDelays =
        {
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)
        };

        // A receiver that ran this long without failing resets the backoff.
        private static readonly TimeSpan HealthyRunTime = TimeSpan.FromSeconds(60);

        private readonly IMessageConsumer _messageConsumer;
        private readonly object _startStopLock = new object();

        private CancellationTokenSource _stopSource;
        private Task _runTask;

        protected readonly WorkerType WorkerType;
        protected readonly string QueueName;
        protected readonly IServiceProvider ServiceProvider;
        protected readonly MassiveJobsSettings Settings;
        protected readonly IMessagePublisher MessagePublisher;
        protected readonly JobRegistry Jobs;
        protected readonly TimeProvider TimeProvider;
        protected readonly ILogger Logger;

        protected Worker(WorkerType workerType, int index, IServiceProvider serviceProvider, ILogger logger)
        {
            WorkerType = workerType;
            ServiceProvider = serviceProvider;
            Logger = logger;

            _messageConsumer = serviceProvider.GetRequiredService<IMessageConsumer>();
            MessagePublisher = serviceProvider.GetRequiredService<IMessagePublisher>();
            Settings = serviceProvider.GetRequiredService<MassiveJobsSettings>();
            Jobs = serviceProvider.GetRequiredService<JobRegistry>();
            TimeProvider = serviceProvider.GetRequiredService<TimeProvider>();

            QueueName = GetQueueName(Settings, workerType, index);
        }

        protected abstract ReceiverOptions ReceiverOptions { get; }

        /// <summary>
        /// Processes messages until the receiver completes or <paramref name="stoppingToken"/> is cancelled.
        /// Throwing makes the worker dispose the receiver and restart; unacknowledged messages are redelivered.
        /// </summary>
        protected abstract Task ProcessAsync(IMessageReceiver receiver, CancellationToken stoppingToken);

        public void Start()
        {
            lock (_startStopLock)
            {
                if (_runTask != null) return;

                _stopSource = new CancellationTokenSource();
                var token = _stopSource.Token;
                _runTask = Task.Run(() => RunAsync(token), CancellationToken.None);
            }
        }

        public async Task StopAsync()
        {
            Task runTask;
            CancellationTokenSource stopSource;

            lock (_startStopLock)
            {
                runTask = _runTask;
                stopSource = _stopSource;
                _runTask = null;
                _stopSource = null;
            }

            if (runTask == null) return;

            stopSource.Cancel();
            try
            {
                await runTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Worker {QueueName} failed while stopping", QueueName);
            }
            finally
            {
                stopSource.Dispose();
            }
        }

        private async Task RunAsync(CancellationToken stoppingToken)
        {
            var failures = 0;

            while (!stoppingToken.IsCancellationRequested)
            {
                var startedAt = TimeProvider.GetTimestamp();

                try
                {
                    var receiver = await _messageConsumer.CreateReceiverAsync(QueueName, ReceiverOptions, stoppingToken).ConfigureAwait(false);
                    try
                    {
                        await ProcessAsync(receiver, stoppingToken).ConfigureAwait(false);

                        if (!stoppingToken.IsCancellationRequested)
                        {
                            Logger.LogWarning("Receiver for {QueueName} stopped delivering messages", QueueName);
                        }
                    }
                    finally
                    {
                        await DisposeReceiverAsync(receiver).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Worker {QueueName} failed", QueueName);
                }

                if (stoppingToken.IsCancellationRequested) break;

                if (TimeProvider.HasElapsed(startedAt, HealthyRunTime)) failures = 0;

                var delay = RestartDelays[Math.Min(failures++, RestartDelays.Length - 1)];
                Logger.LogInformation("Restarting worker {QueueName} in {Delay}", QueueName, delay);

                try
                {
                    await TimeProvider.DelayAsync(delay, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task DisposeReceiverAsync(IMessageReceiver receiver)
        {
            try
            {
                await receiver.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed disposing the receiver for {QueueName}", QueueName);
            }
        }

        /// <summary>
        /// The message names a job tag, and this app doesn't register it (possibly a job of a newer version of the app).
        /// </summary>
        protected bool HasUnknownTag(RawMessage rawMessage)
        {
            return !string.IsNullOrEmpty(rawMessage.TypeTag) && !Jobs.TryGetByTag(rawMessage.TypeTag, out _);
        }

        /// <summary>
        /// Deserializes a message, catching every failure (missing or unknown job tag, corrupt body).
        /// Returns false with <paramref name="error"/> set when the message can't be turned into a job.
        /// </summary>
        protected bool TryDeserializeJob(RawMessage rawMessage, IServiceScope scope, out JobInfo job, out string error)
        {
            job = null;

            try
            {
                if (string.IsNullOrEmpty(rawMessage.TypeTag))
                {
                    error = "Message has no job tag";
                    return false;
                }

                if (!Jobs.TryGetByTag(rawMessage.TypeTag, out var registration))
                {
                    error = $"Job tag '{rawMessage.TypeTag}' isn't registered";
                    return false;
                }

                var serializer = scope.ServiceProvider.GetRequiredService<IJobSerializer>();

                job = serializer.Deserialize(rawMessage.Body, registration.JobType, registration.ArgsType);
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                job = null;
                error = ex.GetSummary();
            }

            return false;
        }

        /// <summary>
        /// C3: moves a message that can't be deserialized to the failed queue, unchanged, with the reason in the
        /// <see cref="ErrorHeader"/> header, then acknowledges it. If publishing fails, the exception propagates and
        /// the message stays unacknowledged for redelivery.
        /// </summary>
        protected async Task MoveToFailedQueueAsync(IMessageReceiver receiver, RawMessage rawMessage, string error, CancellationToken cancellationToken)
        {
            Logger.LogError("Moving undeserializable message (type tag {TypeTag}) from {QueueName} to {FailedQueueName}: {Error}",
                rawMessage.TypeTag, QueueName, Settings.FailedQueueName, error);

            var failedMessage = CopyForRepublish(rawMessage);
            failedMessage.Headers[ErrorHeader] = error;
            failedMessage.Headers[OriginalQueueHeader] = QueueName;

            await MessagePublisher.PublishAsync(Settings.FailedQueueName, new[] { failedMessage }, cancellationToken).ConfigureAwait(false);
            await receiver.AckAsync(rawMessage.DeliveryTag, false, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// A copy of a received message for publishing again: same type tag and body, persistent, delivered at once,
        /// with the application headers but without the broker's (<c>x-</c>: delivery time, dead-lettering history).
        /// </summary>
        protected static RawMessage CopyForRepublish(RawMessage rawMessage)
        {
            var headers = new Dictionary<string, object>();

            if (rawMessage.Headers != null)
            {
                foreach (var kvp in rawMessage.Headers)
                {
                    if (kvp.Key.StartsWith("x-", StringComparison.Ordinal)) continue;
                    headers[kvp.Key] = kvp.Value;
                }
            }

            return new RawMessage
            {
                TypeTag = rawMessage.TypeTag,
                Body = rawMessage.Body,
                IsPersistent = true,
                Headers = headers
            };
        }

        /// <summary>
        /// Reads messages one at a time until the receiver completes (returns), the receiver is lost (throws), or
        /// <paramref name="token"/> is cancelled (returns).
        /// </summary>
        protected static async Task ReadAllAsync(IMessageReceiver receiver, Func<RawMessage, Task> handler, CancellationToken token)
        {
            var reader = receiver.Messages;

            try
            {
                while (await reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (!token.IsCancellationRequested && reader.TryRead(out var message))
                    {
                        await handler(message).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }

        internal static string GetQueueName(MassiveJobsSettings settings, WorkerType workerType, int index)
        {
            switch (workerType)
            {
                case WorkerType.Immediate:
                    return string.Format(settings.ImmediateQueueNameTemplate, index);
                case WorkerType.LongRunning:
                    return string.Format(settings.LongRunningQueueNameTemplate, index);
                case WorkerType.Periodic:
                    return settings.PeriodicQueueName;
                default:
                    throw new ArgumentOutOfRangeException(nameof(workerType));
            }
        }
    }
}
