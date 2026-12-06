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
        Task PerformAsync(object? args, CancellationToken cancellationToken);
    }

    /// <summary>
    /// How a worker runs a job derived from <see cref="Job{TJob, TArgs}"/> or <see cref="Job{TJob}"/>: like any synchronous
    /// Perform, on the thread pool, so that an explicit timeout can abandon it.
    /// </summary>
    internal interface ISyncJobPerformer
    {
        void Perform(object? args);
    }

    /// <summary>
    /// What <see cref="JobAsync{TJob, TArgs}"/> and <see cref="Job{TJob, TArgs}"/> share: the static <c>PublishAsync</c> and
    /// <c>Publish</c> methods, which publish the job without an injected <see cref="IJobPublisher"/>: through the active
    /// <see cref="JobBatch"/>'s publisher, else <see cref="MassiveJobsMediator.DefaultInstance"/>. Inside a batch the job joins
    /// the batch (which publishes it when it ends), even if a publisher is passed explicitly. Derive jobs from
    /// <see cref="JobAsync{TJob, TArgs}"/> or <see cref="Job{TJob, TArgs}"/>, not from this class.
    /// </summary>
    public abstract class JobBase<TJob, TArgs>
    {
        private protected JobBase()
        {
        }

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

        [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0027:API with optional parameter(s) should have the most parameters amongst its public overloads",
            Justification = "All of 1.0's overloads shipped together: no existing call can become ambiguous.")]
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
            if (JobBatch.TryAdd(jobInfo)) return;

            (publisher ?? MassiveJobsMediator.DefaultInstance).Publish(jobInfo);
        }

        private static Task PublishOrAddAsync(JobInfo jobInfo, IJobPublisher? publisher, CancellationToken cancellationToken)
        {
            if (JobBatch.TryAdd(jobInfo)) return Task.CompletedTask;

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
    /// What <see cref="JobAsync{TJob}"/> and <see cref="Job{TJob}"/> (jobs without arguments) share: the static publish
    /// methods. See <see cref="JobBase{TJob, TArgs}"/>.
    /// </summary>
    public abstract class JobBase<TJob>
    {
        private protected JobBase()
        {
        }

        public static void Publish(int? timeoutMs = null)
        {
            JobBase<TJob, VoidArgs>.Publish(null!, timeoutMs);
        }

        public static void Publish(TimeSpan runIn, int? timeoutMs = null)
        {
            JobBase<TJob, VoidArgs>.Publish(null!, runIn, timeoutMs);
        }

        public static void Publish(DateTime runAtUtc, int? timeoutMs = null)
        {
            JobBase<TJob, VoidArgs>.Publish(null!, runAtUtc, timeoutMs);
        }

        public static Task PublishAsync(CancellationToken cancellationToken)
        {
            return JobBase<TJob, VoidArgs>.PublishAsync(null!, cancellationToken);
        }

        public static Task PublishAsync(int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return JobBase<TJob, VoidArgs>.PublishAsync(null!, timeoutMs, cancellationToken);
        }

        public static Task PublishAsync(TimeSpan runIn, CancellationToken cancellationToken)
        {
            return JobBase<TJob, VoidArgs>.PublishAsync(null!, runIn, cancellationToken);
        }

        public static Task PublishAsync(TimeSpan runIn, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return JobBase<TJob, VoidArgs>.PublishAsync(null!, runIn, timeoutMs, cancellationToken);
        }

        public static Task PublishAsync(DateTime runAtUtc, CancellationToken cancellationToken)
        {
            return JobBase<TJob, VoidArgs>.PublishAsync(null!, runAtUtc, cancellationToken);
        }

        public static Task PublishAsync(DateTime runAtUtc, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return JobBase<TJob, VoidArgs>.PublishAsync(null!, runAtUtc, timeoutMs, cancellationToken);
        }
    }

    /// <summary>An asynchronous job with arguments.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0022", Justification = "Jobs derive from Job and JobAsync; JobBase's private protected constructor keeps everything else out.")]
    public abstract class JobAsync<TJob, TArgs> : JobBase<TJob, TArgs>, IJobPerformer
    {
        /// <summary>
        /// Runs the job: override it. The worker calls it; unless overridden it calls the obsolete <see cref="Perform"/>
        /// (the method's 1.0 name), so jobs written for 1.0 run unchanged.
        /// </summary>
        public virtual Task PerformAsync(TArgs args, CancellationToken cancellationToken)
        {
#pragma warning disable CS0618 // the fallback to the 1.0 name
            return Perform(args, cancellationToken);
#pragma warning restore CS0618
        }

        /// <summary>
        /// The 1.0 name of <see cref="PerformAsync"/>: override <see cref="PerformAsync"/> instead. An override of it must
        /// not call <see cref="PerformAsync"/> unless that's overridden too: the default calls this method back.
        /// </summary>
        [Obsolete("Override PerformAsync instead.")]
#pragma warning disable VSTHRD200 // the 1.0 name, kept for jobs written for 1.0
        public virtual Task Perform(TArgs args, CancellationToken cancellationToken)
#pragma warning restore VSTHRD200
        {
            throw new NotImplementedException($"{typeof(TJob)} must override PerformAsync.");
        }

        Task IJobPerformer.PerformAsync(object? args, CancellationToken cancellationToken) => PerformAsync((TArgs)args!, cancellationToken);
    }

    /// <summary>An asynchronous job without arguments.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0022", Justification = "Jobs derive from Job and JobAsync; JobBase's private protected constructor keeps everything else out.")]
    public abstract class JobAsync<TJob> : JobBase<TJob>, IJobPerformer
    {
        /// <summary>
        /// Runs the job: override it. The worker calls it; unless overridden it calls the obsolete <see cref="Perform"/>
        /// (the method's 1.0 name), so jobs written for 1.0 run unchanged.
        /// </summary>
        public virtual Task PerformAsync(CancellationToken cancellationToken)
        {
#pragma warning disable CS0618 // the fallback to the 1.0 name
            return Perform(cancellationToken);
#pragma warning restore CS0618
        }

        /// <summary>
        /// The 1.0 name of <see cref="PerformAsync"/>: override <see cref="PerformAsync"/> instead. An override of it must
        /// not call <see cref="PerformAsync"/> unless that's overridden too: the default calls this method back.
        /// </summary>
        [Obsolete("Override PerformAsync instead.")]
#pragma warning disable VSTHRD200 // the 1.0 name, kept for jobs written for 1.0
        public virtual Task Perform(CancellationToken cancellationToken)
#pragma warning restore VSTHRD200
        {
            throw new NotImplementedException($"{typeof(TJob)} must override PerformAsync.");
        }

        Task IJobPerformer.PerformAsync(object? args, CancellationToken cancellationToken) => PerformAsync(cancellationToken);
    }

    /// <summary>
    /// A synchronous job with arguments. It runs on the thread pool; with an explicit timeout it's abandoned (not cancelled:
    /// it gets no token) when the timeout passes.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0022", Justification = "Jobs derive from Job and JobAsync; JobBase's private protected constructor keeps everything else out.")]
    public abstract class Job<TJob, TArgs> : JobBase<TJob, TArgs>, ISyncJobPerformer
    {
        public abstract void Perform(TArgs args);

        void ISyncJobPerformer.Perform(object? args) => Perform((TArgs)args!);
    }

    /// <summary>A synchronous job without arguments. See <see cref="Job{TJob, TArgs}"/>.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0022", Justification = "Jobs derive from Job and JobAsync; JobBase's private protected constructor keeps everything else out.")]
    public abstract class Job<TJob> : JobBase<TJob>, ISyncJobPerformer
    {
        public abstract void Perform();

        void ISyncJobPerformer.Perform(object? args) => Perform();
    }
}
