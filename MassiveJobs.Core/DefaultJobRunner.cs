using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using MassiveJobs.Core.Generated;

namespace MassiveJobs.Core
{
    /// <summary>
    /// A job that ignored its explicit timeout and was abandoned (H2): it counts as failed, but its task keeps running.
    /// The job's scope must stay alive until <see cref="Ended"/> completes.
    /// </summary>
    internal sealed class JobAbandonedException : TimeoutException
    {
        public JobAbandonedException(string message, Task ended) : base(message)
        {
            Ended = ended;
        }

        /// <summary>Completes once the abandoned job has ended and been disposed.</summary>
        public Task Ended { get; }
    }

    public sealed class DefaultJobRunner : IJobRunner
    {
        /// <summary>
        /// Timeout for jobs published without one. It cancels the job's token (cooperative); the job isn't abandoned.
        /// </summary>
        public const int DefaultJobTimeoutMs = 5 * 1000;

        private const int AbandonGraceMs = 1000;

        private readonly ILogger<DefaultJobRunner> _logger;

        private readonly TimeProvider _timeProvider;

        private readonly JobRegistry _jobs;

        public DefaultJobRunner(ILogger<DefaultJobRunner> logger, TimeProvider timeProvider, JobRegistry jobs)
        {
            _logger = logger;
            _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        }

        public async Task RunJobAsync(JobInfo jobInfo, IServiceScope scope, CancellationToken cancellationToken)
        {
            var registration = _jobs.GetRegistration(jobInfo);
            var job = registration.CreateJob(scope.ServiceProvider);

            var timeoutMs = jobInfo.TimeoutMs ?? DefaultJobTimeoutMs;
            var abandoned = false;

            // The job's token: cancelled at the timeout, or with cancellationToken (one source and one registration, not a
            // timeout source and a linked one).
            using (var jobSource = _timeProvider.CreateTimeoutSource(TimeSpan.FromMilliseconds(timeoutMs)))
            using (cancellationToken.Register(CancelSource, jobSource))
            // An explicit timeout is enforced (H2): a job that ignores its cancellation token is abandoned and counts as
            // failed, so it doesn't block a worker slot forever. The job's task keeps running in the background; only
            // cooperative cancellation actually stops it. The grace period (so a job that honours cancellation right at
            // the timeout isn't abandoned) starts before the job, like the timeout: started after it, a clock read in
            // between would push it later than the timeout's.
            // Not linked to cancellationToken: a job cancelled by the shutdown is awaited like any other (the worker
            // decides how long to wait), not left running while it's disposed.
            using (var abandonSource = jobInfo.TimeoutMs.HasValue ? new CancellationTokenSource() : null)
            {
                var abandonAfter = abandonSource != null
                    ? _timeProvider.DelayAsync(GetAbandonDelay(timeoutMs), abandonSource.Token)
                    : null;

                var task = InvokeAsync(registration.Invoker, job, jobInfo.Args, jobSource.Token);

                try
                {
                    if (abandonAfter != null && !task.IsCompleted)
                    {
                        var completed = await Task.WhenAny(task, abandonAfter).ConfigureAwait(false);

                        if (completed != task)
                        {
                            abandoned = true;
                            var ended = ObserveAbandonedAsync(task, job, jobInfo);

                            // Whoever owns the job's scope keeps it until the abandoned task has ended: the job still
                            // uses the services it was created with.
                            throw new JobAbandonedException(
                                $"Job {jobInfo.JobType} did not finish within {timeoutMs} ms and was abandoned. Its task keeps running until it observes cancellation.",
                                ended);
                        }
                    }

                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (jobSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"Job {jobInfo.JobType} timed out after {timeoutMs} ms.", ex);
                }
                finally
                {
                    abandonSource?.Cancel();

                    if (!abandoned)
                    {
                        await DisposeJobAsync(job).ConfigureAwait(false);
                    }
                }
            }
        }

        // The timeout plus the grace period, computed in long (int.MaxValue + 1 s overflowed), and at most int.MaxValue ms
        // (about 24.8 days): .NET Framework's timers refuse a longer delay, so the job would fail before it starts.
        private static TimeSpan GetAbandonDelay(int timeoutMs)
        {
            return TimeSpan.FromMilliseconds(Math.Min((long)timeoutMs + AbandonGraceMs, int.MaxValue));
        }

        private static readonly Action<object?> CancelSource = source => ((CancellationTokenSource)source!).Cancel();

        private static Task InvokeAsync(JobInvoker invoker, object job, object? args, CancellationToken cancellationToken)
        {
            if (invoker.IsAsync)
            {
                try
                {
                    return (Task?)invoker.Perform(job, args, cancellationToken) ?? Task.CompletedTask;
                }
                catch (Exception ex)
                {
                    // A Perform that throws before returning its task
                    return Task.FromException(ex);
                }
            }

            // Synchronous Perform: run it on the thread pool so it doesn't block the worker's consumer loop.
            return Task.Run(() => { invoker.Perform(job, args, cancellationToken); }, CancellationToken.None);
        }

        // Returns a task that completes once the abandoned job has ended and been disposed.
        private Task ObserveAbandonedAsync(Task task, object job, JobInfo jobInfo)
        {
            return task.ContinueWith(async t =>
            {
                if (t.IsFaulted)
                {
                    Log.AbandonedJobFailed(_logger, t.Exception, jobInfo.JobType);
                }
                else
                {
                    Log.AbandonedJobFinished(_logger, jobInfo.JobType);
                }

                try
                {
                    await DisposeJobAsync(job).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.AbandonedJobDisposeFailed(_logger, ex, jobInfo.JobType);
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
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
