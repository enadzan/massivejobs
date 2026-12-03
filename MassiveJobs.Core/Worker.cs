using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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

        /// <summary>
        /// On the job of a periodic job with <see cref="PeriodicJobAttribute.DisableConcurrentExecution"/>: the periodic job's
        /// id, to report back with when the job has finished (<see cref="PeriodicDone"/>).
        /// </summary>
        public const string PeriodicJobIdHeader = "massivejobs-periodic-job-id";

        private static readonly TimeSpan[] RestartDelays =
        {
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)
        };

        // A receiver that ran this long without failing resets the backoff.
        private static readonly TimeSpan HealthyRunTime = TimeSpan.FromSeconds(60);

        private readonly IMessageConsumer _messageConsumer;
        private readonly object _startStopLock = new object();

        /// <summary>
        /// How long a stopping worker waits for its running jobs once it has cancelled them; jobs that ignore cancellation
        /// are left behind after that.
        /// </summary>
        internal static readonly TimeSpan JobCancellationTimeout = TimeSpan.FromSeconds(5);

        // Cancelled when the worker stops: it takes no new messages.
        private CancellationTokenSource? _stopSource;

        // The jobs' token: cancelled when the worker stops without waiting (any more) for its running jobs.
        private CancellationTokenSource? _jobsSource;
        private Task? _runTask;

        // Jobs running now, for the shutdown log and the metrics.
        private int _runningJobs;

        // When the worker last stopped receiving (TimeProvider timestamp), or ReceivingNow while it has a receiver.
        private const long ReceivingNow = -1;
        private long _notReceivingSince;

        protected readonly WorkerType WorkerType;
        protected internal readonly string QueueName;
        protected readonly IServiceProvider ServiceProvider;
        protected readonly MassiveJobsOptions Options;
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
            Options = serviceProvider.GetRequiredService<MassiveJobsOptions>();
            Jobs = serviceProvider.GetRequiredService<JobRegistry>();
            TimeProvider = serviceProvider.GetRequiredService<TimeProvider>();

            QueueName = GetQueueName(Options, workerType, index);
            _notReceivingSince = TimeProvider.GetTimestamp();
        }

        protected abstract ReceiverOptions ReceiverOptions { get; }

        /// <summary>
        /// Processes messages until the receiver completes or <paramref name="stoppingToken"/> is cancelled. After that it
        /// takes no new messages, lets the running jobs finish (they get <paramref name="jobsToken"/>, cancelled when the
        /// worker stops waiting for them), acknowledges them, and returns.
        /// Throwing makes the worker dispose the receiver and restart; unacknowledged messages are redelivered.
        /// </summary>
        protected abstract Task ProcessAsync(IMessageReceiver receiver, CancellationToken stoppingToken, CancellationToken jobsToken);

        public void Start()
        {
            lock (_startStopLock)
            {
                if (_runTask != null) return;

                _stopSource = new CancellationTokenSource();
                _jobsSource = new CancellationTokenSource();
                Volatile.Write(ref _notReceivingSince, TimeProvider.GetTimestamp());

                var stoppingToken = _stopSource.Token;
                var jobsToken = _jobsSource.Token;
                _runTask = Task.Run(() => RunAsync(stoppingToken, jobsToken), CancellationToken.None);
                MassiveJobsDiagnostics.Register(this);
            }
        }

        /// <summary>
        /// Stops taking new messages and waits for the running jobs to finish. When <paramref name="abortToken"/> is
        /// cancelled, cancels the jobs that are still running and waits at most <see cref="JobCancellationTimeout"/> more.
        /// Messages of jobs that didn't finish aren't acknowledged, so they're redelivered.
        /// </summary>
        public async Task StopAsync(CancellationToken abortToken)
        {
            Task? runTask;
            CancellationTokenSource? stopSource;
            CancellationTokenSource? jobsSource;

            lock (_startStopLock)
            {
                runTask = _runTask;
                stopSource = _stopSource;
                jobsSource = _jobsSource;
                _runTask = null;
                _stopSource = null;
                _jobsSource = null;
            }

            // Set together by Start.
            if (runTask == null || stopSource == null || jobsSource == null) return;

            MassiveJobsDiagnostics.Unregister(this);
            // Synchronous on purpose: StopAsync must not yield before the abort callback below is registered, or the wait for
            // cancelled jobs (JobCancellationTimeout) would start late, after the shutdown timeout fired.
#pragma warning disable VSTHRD103
            stopSource.Cancel();
#pragma warning restore VSTHRD103

            var gaveUp = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ITimer? giveUpTimer = null;

            // Runs synchronously when the token is cancelled (or right here if it already is), so the wait for the
            // cancelled jobs starts at that moment.
            var abortRegistration = abortToken.Register(() =>
            {
                var running = Volatile.Read(ref _runningJobs);
                if (running > 0)
                {
                    Log.CancellingRunningJobs(Logger, running, QueueName);
                }

                jobsSource.Cancel();
                giveUpTimer = TimeProvider.CreateTimer(_ => gaveUp.TrySetResult(true), null, JobCancellationTimeout, Timeout.InfiniteTimeSpan);
            });

            try
            {
                var completed = await Task.WhenAny(runTask, gaveUp.Task).ConfigureAwait(false);

                if (completed == runTask)
                {
                    await runTask.ConfigureAwait(false);
                }
                else
                {
                    Log.JobsIgnoreCancellation(Logger, QueueName, JobCancellationTimeout);
                }
            }
            catch (Exception ex)
            {
                Log.WorkerStopFailed(Logger, ex, QueueName);
            }
            finally
            {
                await abortRegistration.DisposeAsync().ConfigureAwait(false);
                giveUpTimer?.Dispose();

                // Not disposed while a job that ignores cancellation may still use its token.
                _ = runTask.ContinueWith(t =>
                {
                    _ = t.Exception;
                    stopSource.Dispose();
                    jobsSource.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        private async Task RunAsync(CancellationToken stoppingToken, CancellationToken jobsToken)
        {
            var failures = 0;

            while (!stoppingToken.IsCancellationRequested)
            {
                var startedAt = TimeProvider.GetTimestamp();

                try
                {
                    var receiver = await _messageConsumer.CreateReceiverAsync(QueueName, ReceiverOptions, stoppingToken).ConfigureAwait(false);
                    Volatile.Write(ref _notReceivingSince, ReceivingNow);
                    try
                    {
                        await ProcessAsync(receiver, stoppingToken, jobsToken).ConfigureAwait(false);

                        if (!stoppingToken.IsCancellationRequested)
                        {
                            Log.ReceiverStopped(Logger, QueueName);
                        }
                    }
                    finally
                    {
                        Volatile.Write(ref _notReceivingSince, TimeProvider.GetTimestamp());
                        await DisposeReceiverAsync(receiver).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.WorkerFailed(Logger, ex, QueueName);
                }

                if (stoppingToken.IsCancellationRequested) break;

                if (TimeProvider.HasElapsed(startedAt, HealthyRunTime)) failures = 0;

                var delay = RestartDelays[Math.Min(failures++, RestartDelays.Length - 1)];
                Log.WorkerRestarting(Logger, QueueName, delay);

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

        internal int RunningJobs => Volatile.Read(ref _runningJobs);

        /// <summary>
        /// Null while the worker has a receiver; otherwise how long it has been without one (connecting, or waiting to
        /// reconnect).
        /// </summary>
        internal TimeSpan? NotReceivingFor
        {
            get
            {
                var since = Volatile.Read(ref _notReceivingSince);
                return since == ReceivingNow ? (TimeSpan?)null : TimeProvider.GetElapsedTime(since);
            }
        }

        /// <summary>Runs a job, counted as running meanwhile.</summary>
        protected async Task RunJobAsync(IJobRunner jobRunner, JobInfo job, IServiceScope scope, CancellationToken jobsToken)
        {
            Interlocked.Increment(ref _runningJobs);
            try
            {
                await jobRunner.RunJobAsync(job, scope, jobsToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _runningJobs);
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
                Log.ReceiverDisposeFailed(Logger, ex, QueueName);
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
        protected bool TryDeserializeJob(RawMessage rawMessage, IServiceScope scope, [NotNullWhen(true)] out JobInfo? job, [NotNullWhen(false)] out string? error)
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
            Log.MovingUnreadableMessage(Logger, rawMessage.TypeTag, QueueName, Options.FailedQueueName, error);

            var failedMessage = CopyForRepublish(rawMessage);
            failedMessage.Headers![ErrorHeader] = error;
            failedMessage.Headers[OriginalQueueHeader] = QueueName;

            await MessagePublisher.PublishAsync(Options.FailedQueueName, new[] { failedMessage }, cancellationToken).ConfigureAwait(false);
            await receiver.AckAsync(rawMessage.DeliveryTag, false, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// A copy of a received message for publishing again: same type tag and body, persistent, delivered at once,
        /// with the application headers but without the broker's (<c>x-</c>: delivery time, dead-lettering history).
        /// </summary>
        internal static RawMessage CopyForRepublish(RawMessage rawMessage)
        {
            var headers = new Dictionary<string, object?>();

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

        internal static string GetQueueName(MassiveJobsOptions options, WorkerType workerType, int index)
        {
            switch (workerType)
            {
                case WorkerType.Immediate:
                    return options.Names.Immediate[index];
                case WorkerType.LongRunning:
                    return options.Names.LongRunning[index];
                case WorkerType.Periodic:
                    return options.Names.Periodic;
                default:
                    throw new ArgumentOutOfRangeException(nameof(workerType));
            }
        }
    }
}
