using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core
{
    /// <summary>
    /// The failed queue (<see cref="MassiveJobsOptions.FailedQueueName"/>): jobs that ran out of retries, messages that
    /// couldn't be read as a job, jobs whose tag no app knew for <see cref="MassiveJobsOptions.UnknownJobTimeout"/>, and
    /// messages the broker gave up on (delivered too many times without being acknowledged: a job that crashes the process).
    /// Nothing consumes it: look at it, requeue the jobs once their problem is fixed, or purge it. Inject it anywhere,
    /// e.g. in an admin endpoint of an app that only publishes.
    /// <para>
    /// A queue has no random access: every call goes through the messages from the head, and holds them until it returns
    /// (requeue and purge with a filter hold the whole queue). Meanwhile other calls don't see them.
    /// </para>
    /// </summary>
    public interface IFailedJobs
    {
        /// <summary>
        /// How many messages are in the failed queue. Approximate: on RabbitMQ, jobs that a peek has just looked at are
        /// counted again a moment later.
        /// </summary>
        Task<long> CountAsync(CancellationToken cancellationToken = default);

        /// <summary>The first <paramref name="maxCount"/> failed jobs, oldest first. They stay in the queue.</summary>
        Task<IReadOnlyList<FailedJob>> PeekAsync(int maxCount = 100, CancellationToken cancellationToken = default);

        /// <summary>
        /// Publishes the failed jobs again, those that <paramref name="filter"/> accepts (all of them if it's null), and
        /// removes them from the failed queue. Returns how many were requeued.
        /// <para>
        /// A job that this app can read starts over: it's published as new, to run now, with a fresh retry count; a run of
        /// a periodic job runs once, as an ordinary job (as a periodic run it would start a second chain of runs). A message
        /// this app can't read (its job isn't registered here, or the body is corrupt) goes back unchanged to the queue it
        /// came from, if that's known (<see cref="FailedJob.OriginalQueue"/>); otherwise it stays in the failed queue.
        /// </para>
        /// </summary>
        Task<int> RequeueAsync(Func<FailedJob, bool> filter = null, CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes the failed jobs that <paramref name="filter"/> accepts, or all of them if it's null. Returns how many.
        /// </summary>
        Task<long> PurgeAsync(Func<FailedJob, bool> filter = null, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// A message in the failed queue.
    /// </summary>
    public sealed class FailedJob
    {
        internal FailedJob(RawMessage message, JobInfo job, string readError, string error, string originalQueue)
        {
            JobTag = message.TypeTag;
            Job = job;
            ReadError = readError;
            Error = error;
            OriginalQueue = originalQueue;
            Body = message.Body;
            Headers = new ReadOnlyDictionary<string, object>(message.Headers ?? new Dictionary<string, object>());
        }

        /// <summary>The job's tag (the message type).</summary>
        public string JobTag { get; }

        /// <summary>
        /// The job, with its arguments, last error (<see cref="JobInfo.Err"/>) and retry count; null when this app can't
        /// read the message (see <see cref="ReadError"/>).
        /// </summary>
        public JobInfo Job { get; }

        /// <summary>Why <see cref="Job"/> is null: the tag isn't registered in this app, or the body can't be read.</summary>
        public string ReadError { get; }

        /// <summary>
        /// Why the message is in the failed queue: the job's last error, the reason a worker moved it here, or the
        /// broker's (delivered too many times).
        /// </summary>
        public string Error { get; }

        /// <summary>
        /// The queue a worker or the broker moved the message from; null for a job that ran out of retries (requeued, it's
        /// routed like a new job).
        /// </summary>
        public string OriginalQueue { get; }

        /// <summary>The message body (the serialized job).</summary>
        public byte[] Body { get; }

        /// <summary>The message headers. On RabbitMQ, text values are UTF-8 bytes.</summary>
        public IReadOnlyDictionary<string, object> Headers { get; }
    }

    internal sealed class FailedJobs : IFailedJobs
    {
        // Set by the broker on a message it dead-lettered (RabbitMQ).
        private const string FirstDeathQueueHeader = "x-first-death-queue";
        private const string FirstDeathReasonHeader = "x-first-death-reason";

        private readonly IQueueBrowser _browser;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IMessagePublisher _messagePublisher;
        private readonly JobRegistry _jobs;
        private readonly IJobSerializer _serializer;
        private readonly ILogger<FailedJobs> _logger;
        private readonly string _queueName;

        public FailedJobs(MassiveJobsOptions options, IServiceProvider serviceProvider, ILogger<FailedJobs> logger)
        {
            _queueName = options.FailedQueueName;
            _logger = logger;

            _browser = serviceProvider.GetService<IQueueBrowser>() ?? throw new InvalidOperationException(
                "The failed jobs need a broker: add one with services.AddMassiveJobs().UseRabbitMq(…) or .UseInMemoryBroker()");

            _scopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>();
            _messagePublisher = serviceProvider.GetRequiredService<IMessagePublisher>();
            _jobs = serviceProvider.GetRequiredService<JobRegistry>();
            _serializer = serviceProvider.GetRequiredService<IJobSerializer>();
        }

        public Task<long> CountAsync(CancellationToken cancellationToken = default)
            => _browser.GetReadyCountAsync(_queueName, cancellationToken);

        public async Task<IReadOnlyList<FailedJob>> PeekAsync(int maxCount = 100, CancellationToken cancellationToken = default)
        {
            if (maxCount < 1) throw new ArgumentOutOfRangeException(nameof(maxCount), maxCount, "Must be 1 or more");

            var failedJobs = new List<FailedJob>();

            await _browser.BrowseAsync(_queueName, maxCount, (messages, remove) =>
            {
                foreach (var message in messages) failedJobs.Add(Read(message));
                return Task.CompletedTask;
            }, cancellationToken).ConfigureAwait(false);

            return failedJobs;
        }

        public async Task<int> RequeueAsync(Func<FailedJob, bool> filter = null, CancellationToken cancellationToken = default)
        {
            var requeued = 0;
            var notRequeued = 0;

            using (var scope = _scopeFactory.CreateScope())
            {
                var publisher = scope.ServiceProvider.GetRequiredService<IJobPublisher>();

                // The whole queue is taken first, then the jobs are published: a requeued job that fails again at once
                // isn't in this browse, so it isn't requeued again and again.
                await _browser.BrowseAsync(_queueName, int.MaxValue, async (messages, remove) =>
                {
                    foreach (var message in messages)
                    {
                        var failedJob = Read(message);
                        if (filter != null && !filter(failedJob)) continue;

                        if (failedJob.Job != null)
                        {
                            await publisher.PublishAsync(new[] { StartOver(failedJob.Job) }, cancellationToken).ConfigureAwait(false);
                        }
                        else if (failedJob.OriginalQueue != null)
                        {
                            await _messagePublisher.PublishAsync(failedJob.OriginalQueue, new[] { CopyForRequeue(message) }, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            notRequeued++;
                            continue;
                        }

                        // After the publish: a failure in between leaves the job in both queues rather than in neither.
                        await remove(message).ConfigureAwait(false);
                        requeued++;
                    }
                }, cancellationToken).ConfigureAwait(false);
            }

            if (notRequeued > 0)
            {
                _logger.LogWarning("{Count} failed jobs weren't requeued: this app can't read them, and the queue they came from isn't known", notRequeued);
            }

            _logger.LogInformation("Requeued {Count} failed jobs", requeued);
            return requeued;
        }

        public async Task<long> PurgeAsync(Func<FailedJob, bool> filter = null, CancellationToken cancellationToken = default)
        {
            long purged = 0;

            if (filter == null)
            {
                purged = await _browser.PurgeAsync(_queueName, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _browser.BrowseAsync(_queueName, int.MaxValue, async (messages, remove) =>
                {
                    foreach (var message in messages)
                    {
                        if (!filter(Read(message))) continue;

                        await remove(message).ConfigureAwait(false);
                        purged++;
                    }
                }, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogInformation("Purged {Count} failed jobs", purged);
            return purged;
        }

        private FailedJob Read(RawMessage message)
        {
            JobInfo job = null;
            string readError = null;

            if (string.IsNullOrEmpty(message.TypeTag))
            {
                readError = "The message has no job tag";
            }
            else if (!_jobs.TryGetByTag(message.TypeTag, out var registration))
            {
                readError = $"Job tag '{message.TypeTag}' isn't registered in this app";
            }
            else
            {
                try
                {
                    job = _serializer.Deserialize(message.Body, registration.JobType, registration.ArgsType);
                }
                catch (Exception ex)
                {
                    readError = ex.GetSummary();
                }
            }

            var error = job?.Err ?? GetHeader(message, Worker.ErrorHeader);
            if (error == null && GetHeader(message, FirstDeathReasonHeader) is string reason)
            {
                error = reason == "delivery_limit"
                    ? "Delivered too many times without being acknowledged (does the job crash the process?)"
                    : $"Dead-lettered by the broker ({reason})";
            }

            var originalQueue = GetHeader(message, Worker.OriginalQueueHeader) ?? GetHeader(message, FirstDeathQueueHeader);

            return new FailedJob(message, job, readError, error, originalQueue);
        }

        private static JobInfo StartOver(JobInfo job)
        {
            job.HasErrors = false;
            job.Err = null;
            job.Retries = null;
            job.RunAtUtc = null;

            // As an ordinary job: as a periodic run it would start a second chain of runs.
            job.PeriodicRunInfo = null;
            job.GroupKey = null;

            return job;
        }

        // Unchanged, without what the failed queue added: the unknown-tag timer starts over too.
        private static RawMessage CopyForRequeue(RawMessage message)
        {
            var copy = Worker.CopyForRepublish(message);
            copy.Headers.Remove(Worker.ErrorHeader);
            copy.Headers.Remove(Worker.OriginalQueueHeader);
            copy.Headers.Remove(Worker.UnknownSinceHeader);
            return copy;
        }

        private static string GetHeader(RawMessage message, string name)
        {
            if (message.Headers == null || !message.Headers.TryGetValue(name, out var value)) return null;

            switch (value)
            {
                case string s:
                    return s;
                case byte[] bytes:
                    return System.Text.Encoding.UTF8.GetString(bytes);
                default:
                    return value?.ToString();
            }
        }
    }
}
