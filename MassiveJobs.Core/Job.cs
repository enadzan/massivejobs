﻿using System;
using System.Threading;
using System.Threading.Tasks;

namespace MassiveJobs.Core
{
    /// <summary>
    /// How a worker runs a job derived from <see cref="JobAsync{TJob, TArgs}"/> or <see cref="JobAsync{TJob}"/>: through
    /// the base class, without reflection.
    /// </summary>
    internal interface IJobPerformer
    {
        Task Perform(object? args, CancellationToken cancellationToken);
    }

    /// <summary>
    /// A job with arguments. Its static <c>PublishAsync</c> and <c>Publish</c> methods publish it without an injected
    /// <see cref="IJobPublisher"/>: through the active <see cref="JobBatch"/>'s publisher, else
    /// <see cref="MassiveJobsMediator.DefaultInstance"/>. Inside a batch the job joins the batch (which publishes it when it
    /// ends), even if a publisher is passed explicitly.
    /// </summary>
    public abstract class JobAsync<TJob, TArgs> : IJobPerformer
    {
        public abstract Task Perform(TArgs args, CancellationToken cancellationToken);

        Task IJobPerformer.Perform(object? args, CancellationToken cancellationToken) => Perform((TArgs)args!, cancellationToken);

        // Synchronous: blocks until the broker has confirmed (inside a batch: only adds the job).

        public static void Publish(TArgs args, int? timeoutMs = null)
        {
            PublishOrAdd(JobInfo.For<TJob, TArgs>(args, null, timeoutMs), null);
        }

        public static void Publish(TArgs args, IJobPublisher publisher, int? timeoutMs = null)
        {
            PublishOrAdd(JobInfo.For<TJob, TArgs>(args, null, timeoutMs), NotNull(publisher));
        }

        public static void Publish(TArgs args, TimeSpan runIn, int? timeoutMs = null)
        {
            PublishOrAdd(JobInfo.For<TJob, TArgs>(args, RunAt(runIn, null), null, timeoutMs), null);
        }

        public static void Publish(TArgs args, TimeSpan runIn, IJobPublisher publisher, int? timeoutMs = null)
        {
            PublishOrAdd(JobInfo.For<TJob, TArgs>(args, RunAt(runIn, NotNull(publisher)), null, timeoutMs), publisher);
        }

        public static void Publish(TArgs args, DateTime runAtUtc, int? timeoutMs = null)
        {
            PublishOrAdd(JobInfo.For<TJob, TArgs>(args, runAtUtc, null, timeoutMs), null);
        }

        public static void Publish(TArgs args, DateTime runAtUtc, IJobPublisher publisher, int? timeoutMs = null)
        {
            PublishOrAdd(JobInfo.For<TJob, TArgs>(args, runAtUtc, null, timeoutMs), NotNull(publisher));
        }

        protected static void Publish(TArgs args, string? groupKey, int? timeoutMs = null)
        {
            PublishOrAdd(JobInfo.For<TJob, TArgs>(args, groupKey, timeoutMs), null);
        }

        protected static void Publish(TArgs args, string? groupKey, IJobPublisher publisher, int? timeoutMs = null)
        {
            PublishOrAdd(JobInfo.For<TJob, TArgs>(args, groupKey, timeoutMs), NotNull(publisher));
        }

        // Asynchronous. The overloads that end with a CancellationToken take it positionally: PublishAsync(args, ct).

        public static Task PublishAsync(TArgs args, CancellationToken cancellationToken)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, null, (int?)null), null, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, null, timeoutMs), null, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, IJobPublisher publisher, CancellationToken cancellationToken)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, null, (int?)null), NotNull(publisher), cancellationToken);
        }

        public static Task PublishAsync(TArgs args, IJobPublisher publisher, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, null, timeoutMs), NotNull(publisher), cancellationToken);
        }

        public static Task PublishAsync(TArgs args, TimeSpan runIn, CancellationToken cancellationToken)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, RunAt(runIn, null), null, null), null, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, TimeSpan runIn, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, RunAt(runIn, null), null, timeoutMs), null, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, TimeSpan runIn, IJobPublisher publisher, CancellationToken cancellationToken)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, RunAt(runIn, NotNull(publisher)), null, null), publisher, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, TimeSpan runIn, IJobPublisher publisher, int? timeoutMs = null,
            CancellationToken cancellationToken = default)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, RunAt(runIn, NotNull(publisher)), null, timeoutMs), publisher, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, DateTime runAtUtc, CancellationToken cancellationToken)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, runAtUtc, null, null), null, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, DateTime runAtUtc, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, runAtUtc, null, timeoutMs), null, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, DateTime runAtUtc, IJobPublisher publisher, CancellationToken cancellationToken)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, runAtUtc, null, null), NotNull(publisher), cancellationToken);
        }

        public static Task PublishAsync(TArgs args, DateTime runAtUtc, IJobPublisher publisher, int? timeoutMs = null,
            CancellationToken cancellationToken = default)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, runAtUtc, null, timeoutMs), NotNull(publisher), cancellationToken);
        }

        protected static Task PublishAsync(TArgs args, string? groupKey, CancellationToken cancellationToken)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, groupKey, null), null, cancellationToken);
        }

        protected static Task PublishAsync(TArgs args, string? groupKey, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, groupKey, timeoutMs), null, cancellationToken);
        }

        protected static Task PublishAsync(TArgs args, string? groupKey, IJobPublisher publisher, int? timeoutMs = null,
            CancellationToken cancellationToken = default)
        {
            return PublishOrAddAsync(JobInfo.For<TJob, TArgs>(args, groupKey, timeoutMs), NotNull(publisher), cancellationToken);
        }

        // The batch is checked first, so a batch with its own publisher works without a static instance.

        private static void PublishOrAdd(JobInfo jobInfo, IJobPublisher? publisher)
        {
            if (JobBatch.IsActive)
            {
                JobBatch.Add(jobInfo);
                return;
            }

            (publisher ?? MassiveJobsMediator.DefaultInstance).Publish(jobInfo);
        }

        private static Task PublishOrAddAsync(JobInfo jobInfo, IJobPublisher? publisher, CancellationToken cancellationToken)
        {
            if (JobBatch.IsActive)
            {
                JobBatch.Add(jobInfo);
                return Task.CompletedTask;
            }

            return (publisher ?? MassiveJobsMediator.DefaultInstance).PublishAsync(jobInfo, cancellationToken);
        }

        // A relative time is measured with the clock of the publisher that publishes the job: the explicit one, the
        // batch's or the static instance's.
        private static DateTime RunAt(TimeSpan runIn, IJobPublisher? publisher)
        {
            var clock = publisher ?? JobBatch.CurrentPublisher ?? MassiveJobsMediator.DefaultInstance;
            return clock.TimeProvider.UtcNow().Add(runIn);
        }

        private static IJobPublisher NotNull(IJobPublisher publisher)
        {
            return publisher ?? throw new ArgumentNullException(nameof(publisher));
        }
    }

    /// <summary>
    /// A job without arguments. See <see cref="JobAsync{TJob, TArgs}"/> for its static publish methods.
    /// </summary>
    public abstract class JobAsync<TJob> : IJobPerformer
    {
        public abstract Task Perform(CancellationToken cancellationToken);

        Task IJobPerformer.Perform(object? args, CancellationToken cancellationToken) => Perform(cancellationToken);

        public static void Publish(int? timeoutMs = null)
        {
            JobAsync<TJob, VoidArgs>.Publish(null!, timeoutMs);
        }

        public static void Publish(TimeSpan runIn, int? timeoutMs = null)
        {
            JobAsync<TJob, VoidArgs>.Publish(null!, runIn, timeoutMs);
        }

        public static void Publish(DateTime runAtUtc, int? timeoutMs = null)
        {
            JobAsync<TJob, VoidArgs>.Publish(null!, runAtUtc, timeoutMs);
        }

        public static Task PublishAsync(CancellationToken cancellationToken)
        {
            return JobAsync<TJob, VoidArgs>.PublishAsync(null!, cancellationToken);
        }

        public static Task PublishAsync(int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return JobAsync<TJob, VoidArgs>.PublishAsync(null!, timeoutMs, cancellationToken);
        }

        public static Task PublishAsync(TimeSpan runIn, CancellationToken cancellationToken)
        {
            return JobAsync<TJob, VoidArgs>.PublishAsync(null!, runIn, cancellationToken);
        }

        public static Task PublishAsync(TimeSpan runIn, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return JobAsync<TJob, VoidArgs>.PublishAsync(null!, runIn, timeoutMs, cancellationToken);
        }

        public static Task PublishAsync(DateTime runAtUtc, CancellationToken cancellationToken)
        {
            return JobAsync<TJob, VoidArgs>.PublishAsync(null!, runAtUtc, cancellationToken);
        }

        public static Task PublishAsync(DateTime runAtUtc, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return JobAsync<TJob, VoidArgs>.PublishAsync(null!, runAtUtc, timeoutMs, cancellationToken);
        }
    }

    public abstract class Job<TJob, TArgs>: JobAsync<TJob, TArgs>
    {
        public abstract void Perform(TArgs args);

        public override Task Perform(TArgs args, CancellationToken cancellationToken)
        {
            Perform(args);
            return Task.CompletedTask;
        }
    }

    public abstract class Job<TJob>: JobAsync<TJob>
    {
        public abstract void Perform();

        public override Task Perform(CancellationToken cancellationToken)
        {
            Perform();
            return Task.CompletedTask;
        }
    }
}
