using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using MassiveJobs.Core.ReflectionUtilities;

namespace MassiveJobs.Core
{
    public class DefaultJobRunner : IJobRunner
    {
        /// <summary>
        /// Timeout for jobs published without one. It cancels the job's token (cooperative); the job isn't abandoned.
        /// </summary>
        public const int DefaultJobTimeoutMs = 5 * 1000;

        private const int AbandonGraceMs = 1000;

        private readonly ILogger<DefaultJobRunner> _logger;

        private readonly TimeProvider _timeProvider;

        public DefaultJobRunner(ILogger<DefaultJobRunner> logger, TimeProvider timeProvider)
        {
            _logger = logger;
            _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        }

        public async Task RunJobAsync(JobInfo jobInfo, IServiceScope scope, CancellationToken cancellationToken)
        {
            var reflectionInfo = ReflectionCache.GetJobReflectionInfo(jobInfo.JobType, jobInfo.ArgsType);

            // ActivatorUtilities picks the constructor deterministically and resolves its parameters from the job's
            // scope, including a scoped IJobPublisher (M2).
            var job = ActivatorUtilities.CreateInstance(scope.ServiceProvider, jobInfo.JobType);

            var timeoutMs = jobInfo.TimeoutMs ?? DefaultJobTimeoutMs;
            var abandoned = false;

            using (var timeoutSource = _timeProvider.CreateTimeoutSource(TimeSpan.FromMilliseconds(timeoutMs)))
            using (var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token))
            {
                var task = Invoke(reflectionInfo, job, jobInfo.Args, linkedSource.Token);

                try
                {
                    if (jobInfo.TimeoutMs.HasValue && !task.IsCompleted)
                    {
                        // An explicit timeout is enforced (H2): a job that ignores its cancellation token is abandoned
                        // and counts as failed, so it doesn't block a worker slot forever. The job's task keeps
                        // running in the background; only cooperative cancellation actually stops it.
                        // Not linked to cancellationToken: a job cancelled by the shutdown is awaited like any other
                        // (the worker decides how long to wait), not left running while it's disposed.
                        using (var delaySource = new CancellationTokenSource())
                        {
                            // Grace period, so a job that honours cancellation right at the timeout isn't abandoned.
                            var delay = _timeProvider.DelayAsync(TimeSpan.FromMilliseconds(timeoutMs + AbandonGraceMs), delaySource.Token);
                            var completed = await Task.WhenAny(task, delay).ConfigureAwait(false);
                            delaySource.Cancel();

                            if (completed != task)
                            {
                                abandoned = true;
                                ObserveAbandoned(task, job, jobInfo);

                                cancellationToken.ThrowIfCancellationRequested();

                                throw new TimeoutException(
                                    $"Job {jobInfo.JobType} did not finish within {timeoutMs} ms and was abandoned. Its task keeps running until it observes cancellation.");
                            }
                        }
                    }

                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"Job {jobInfo.JobType} timed out after {timeoutMs} ms.", ex);
                }
                finally
                {
                    if (!abandoned)
                    {
                        await DisposeJobAsync(job).ConfigureAwait(false);
                    }
                }
            }
        }

        private static Task Invoke(JobReflectionInfo reflectionInfo, object job, object args, CancellationToken cancellationToken)
        {
            if (reflectionInfo.IsAsync)
            {
                try
                {
                    return (Task)InvokePerform(reflectionInfo, job, args, cancellationToken) ?? Task.CompletedTask;
                }
                catch (Exception ex)
                {
                    // A Perform that throws before returning its task
                    return Task.FromException(ex);
                }
            }

            // Synchronous Perform: run it on the thread pool so it doesn't block the worker's consumer loop.
            return Task.Run(() => { InvokePerform(reflectionInfo, job, args, cancellationToken); }, CancellationToken.None);
        }

        private static object InvokePerform(JobReflectionInfo reflectionInfo, object job, object args, CancellationToken cancellationToken)
        {
            switch (reflectionInfo.PerfMethodType)
            {
                case PerformMethodType.NoArgs:
                    return reflectionInfo.PerformDelegate1(job);
                case PerformMethodType.NeedsArgs:
                    return reflectionInfo.PerformDelegate2(job, args);
                case PerformMethodType.NeedsCancellationToken:
                    return reflectionInfo.PerformDelegate3(job, cancellationToken);
                case PerformMethodType.NeedsArgsAndCancellationToken:
                    return reflectionInfo.PerformDelegate4(job, args, cancellationToken);
                default:
                    throw new ArgumentOutOfRangeException(nameof(reflectionInfo.PerfMethodType));
            }
        }

        private void ObserveAbandoned(Task task, object job, JobInfo jobInfo)
        {
            task.ContinueWith(async t =>
            {
                if (t.IsFaulted)
                {
                    _logger.LogWarning(t.Exception, "Abandoned job {JobType} failed after its timeout", jobInfo.JobType);
                }
                else
                {
                    _logger.LogWarning("Abandoned job {JobType} finished after its timeout", jobInfo.JobType);
                }

                try
                {
                    await DisposeJobAsync(job).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed disposing abandoned job {JobType}", jobInfo.JobType);
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        // M1: jobs are created by the runner, not by the container, so the runner disposes them.
        private static async Task DisposeJobAsync(object job)
        {
            switch (job)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
    }
}
