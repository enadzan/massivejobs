using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core
{
    public abstract class Worker : BatchProcessor<RawMessage>, IWorker
    {
        private readonly IMessageConsumer _messageConsumer;
        private readonly WorkerType _workerType;
        private readonly int _maxDegreeOfParalelism;

        protected volatile IMessageReceiver MessageReceiver;

        protected readonly string QueueName;
        protected readonly IServiceProvider ServiceProvider;
        protected readonly MassiveJobsSettings Settings;

        protected Worker(WorkerType workerType, int index, IServiceProvider serviceProvider, ILogger logger)
            : base(logger)
        {
            _workerType = workerType;
            ServiceProvider = serviceProvider;

            _messageConsumer = serviceProvider.GetRequiredService<IMessageConsumer>();
            Settings = serviceProvider.GetRequiredService<MassiveJobsSettings>();

            QueueName = GetQueueName(index);
            BatchSize = GetBatchSize();

            if (_workerType == WorkerType.Immedate || _workerType == WorkerType.LongRunning)
            {
                _maxDegreeOfParalelism = Settings.MaxDegreeOfParallelismPerWorker;
            }
            else
            {
                _maxDegreeOfParalelism = 1;
            }
        }

        public override void Dispose()
        {
            base.Dispose();
        }

        protected virtual string GetQueueName(int index)
        {
            string template;
            switch (_workerType)
            {
                case WorkerType.Immedate:
                    template = Settings.ImmediateQueueNameTemplate;
                    break;
                case WorkerType.LongRunning:
                    template = Settings.LongRunningQueueNameTemplate;
                    break;
                case WorkerType.Scheduled:
                    template = Settings.ScheduledQueueNameTemplate;
                    break;
                case WorkerType.Periodic:
                    template = Settings.PeriodicQueueNameTemplate;
                    break;
                case WorkerType.Error:
                    return Settings.ErrorQueueName;
                default:
                    throw new ArgumentOutOfRangeException("workerType");
            }

            return string.Format(template, index);
        }

        protected virtual int GetBatchSize()
        {
            switch (_workerType)
            {
                case WorkerType.Immedate:
                    return Settings.ImmediateWorkersBatchSize;
                case WorkerType.LongRunning:
                    return Settings.LongRunningWorkersBatchSize;
                case WorkerType.Scheduled:
                case WorkerType.Error:
                    return Settings.ScheduledWorkersBatchSize;
                case WorkerType.Periodic:
                    return Settings.PeriodicWorkersBatchSize;
                default:
                    throw new ArgumentOutOfRangeException("workerType");
            }
        }

        protected override void OnStart()
        {
            base.OnStart();
            CreateReceiver();
        }

        protected override void OnResume()
        {
            base.OnResume();
            CreateReceiver();
        }

        protected override void OnStop()
        {
            DisposeReceiver();
            base.OnStop();
        }

        protected override void OnPause()
        {
            DisposeReceiver();
            base.OnPause();
        }

        protected void CreateReceiver()
        {
            if (MessageReceiver != null) return;

            MessageReceiver = _messageConsumer.CreateReceiver(QueueName);
            MessageReceiver.MessageReceived += OnMessageReceived;
            MessageReceiver.Start();
        }

        protected void DisposeReceiver()
        {
            if (MessageReceiver == null) return;

            MessageReceiver.MessageReceived -= OnMessageReceived;
            MessageReceiver.SafeDispose(Logger);
            MessageReceiver = null;

            ClearQueue();
        }

        protected bool TryDeserializeJob(RawMessage rawMessage, IServiceScope scope, out JobInfo job)
        {
            job = null;

            var argsTag = rawMessage.TypeTag;
            if (string.IsNullOrEmpty(argsTag)) return false;

            var serializer = scope.ServiceProvider.GetRequiredService<IJobSerializer>();
            var typeProvider = scope.ServiceProvider.GetRequiredService<IJobTypeProvider>();

            job = serializer.Deserialize(rawMessage.Body, argsTag, typeProvider);

            return job != null;
        }

        /// <summary>
        /// Deserializes a message, catching every failure (unknown or unloadable type tag, corrupt body).
        /// Returns false with <paramref name="error"/> set when the message can't be turned into a job.
        /// </summary>
        private bool TryDeserializeJob(RawMessage rawMessage, IServiceScope scope, out JobInfo job, out string error)
        {
            try
            {
                if (TryDeserializeJob(rawMessage, scope, out job))
                {
                    error = null;
                    return true;
                }

                error = string.IsNullOrEmpty(rawMessage.TypeTag) ? "Message has no type tag" : $"Unknown job type: {rawMessage.TypeTag}";
            }
            catch (Exception ex)
            {
                job = null;
                error = ex.GetSummary();
            }

            return false;
        }

        /// <summary>
        /// Moves a message that can't be deserialized to the failed queue, unchanged, with the reason in the
        /// <see cref="ErrorHeader"/> header. The caller acknowledges the original message afterwards.
        /// If publishing fails, the exception propagates and the message stays unacknowledged for redelivery.
        /// </summary>
        protected void MoveToFailedQueue(RawMessage rawMessage, string error)
        {
            Logger.LogError("Moving undeserializable message (type tag {TypeTag}) from {QueueName} to {FailedQueueName}: {Error}",
                rawMessage.TypeTag, QueueName, Settings.FailedQueueName, error);

            var headers = rawMessage.Headers != null
                ? new Dictionary<string, object>(rawMessage.Headers)
                : new Dictionary<string, object>();

            headers[ErrorHeader] = error;
            headers[OriginalQueueHeader] = QueueName;

            var failedMessage = new RawMessage
            {
                TypeTag = rawMessage.TypeTag,
                Body = rawMessage.Body,
                IsPersistent = true,
                Headers = headers
            };

            var messagePublisher = ServiceProvider.GetRequiredService<IMessagePublisher>();
            messagePublisher.Publish(Settings.FailedQueueName, new[] { failedMessage }, TimeSpan.FromSeconds(5));
        }

        /// <summary>Header set on messages moved to the failed queue because they couldn't be deserialized.</summary>
        public const string ErrorHeader = "massivejobs-error";

        /// <summary>Header with the queue a message was moved from.</summary>
        public const string OriginalQueueHeader = "massivejobs-original-queue";

        /// <summary>
        /// Runs a batch of messages. Each message is isolated: a message that can't be deserialized goes to the
        /// failed queue, and a job whose failure can't be rescheduled doesn't affect the others.
        /// If any message could not be completed, the completed ones are acknowledged individually and an
        /// exception is thrown, so the worker restarts and only the incomplete messages are redelivered.
        /// </summary>
        protected void RunJobs(IReadOnlyList<RawMessage> batch, CancellationToken cancellationToken)
        {
            var parallelOptions = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = _maxDegreeOfParalelism
            };

            var failures = new ConcurrentDictionary<ulong, Exception>();

            try
            {
                Parallel.ForEach(batch, parallelOptions, msg =>
                {
                    try
                    {
                        RunJob(msg, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failures[msg.DeliveryTag] = ex;
                    }
                });
            }
            catch (OperationCanceledException ex)
            {
                // ignore errors caused by stopping this worker
                if (!cancellationToken.IsCancellationRequested) throw;

                Logger.LogDebug(ex, "Cancelled parallel jobs run");
                return;
            }

            if (failures.IsEmpty) return;

            using (var scope = ServiceProvider.CreateScope())
            {
                foreach (var msg in batch)
                {
                    if (!failures.ContainsKey(msg.DeliveryTag))
                    {
                        MessageReceiver.AckMessageProcessed(scope, msg.DeliveryTag);
                    }
                }
            }

            throw new AggregateException(
                $"{failures.Count} of {batch.Count} messages in a batch from {QueueName} could not be completed or rescheduled. They will be redelivered.",
                failures.Values);
        }

        private void RunJob(RawMessage msg, CancellationToken cancellationToken)
        {
            using (var scope = ServiceProvider.CreateScope())
            {
                if (!TryDeserializeJob(msg, scope, out var job, out var error))
                {
                    MoveToFailedQueue(msg, error);
                    MessageReceiver.AckBatchMessageProcessed(scope, msg.DeliveryTag);
                    return;
                }

                var jobRunner = scope.ServiceProvider.GetRequiredService<IJobRunner>();
                var jobPublisher = scope.ServiceProvider.GetRequiredService<IJobPublisher>();

                jobRunner.RunJob(jobPublisher, MessageReceiver, job, msg.DeliveryTag, scope, cancellationToken);
            }
        }

        /// <summary>
        /// Deserializes a message for a scheduled worker. Returns false if the message couldn't be deserialized;
        /// it has then already been moved to the failed queue and must be acknowledged by the caller.
        /// </summary>
        protected bool TryDeserializeOrMoveToFailed(RawMessage rawMessage, IServiceScope scope, out JobInfo job)
        {
            if (TryDeserializeJob(rawMessage, scope, out job, out var error)) return true;

            MoveToFailedQueue(rawMessage, error);
            return false;
        }

        protected void OnBatchProcessed(ulong lastDeliveryTag)
        {
            MessageReceiver.AckBatchProcessed(lastDeliveryTag);
        }

        protected void OnMessageProcessed(IServiceScope scope, ulong deliveryTag)
        {
            MessageReceiver.AckMessageProcessed(scope, deliveryTag);
        }

        private void OnMessageReceived(IMessageReceiver sender, RawMessage message)
        {
            // constructing string is expensive and this is hot path
            if (Logger.IsEnabled(LogLevel.Trace))
            {
                Logger.LogTrace($"Message received on worker {QueueName}");
            }

            AddMessage(message);
        }
    }
}
