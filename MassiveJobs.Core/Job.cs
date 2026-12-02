using System;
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

    public abstract class JobAsync<TJob, TArgs> : IJobPerformer
    {
        public abstract Task Perform(TArgs args, CancellationToken cancellationToken);

        Task IJobPerformer.Perform(object? args, CancellationToken cancellationToken) => Perform((TArgs)args!, cancellationToken);

        public static void Publish(TArgs args, int? timeoutMs = null)
        {
            Publish(args, MassiveJobsMediator.DefaultInstance, timeoutMs);
        }

        public static void Publish(TArgs args, IJobPublisher publisher, int? timeoutMs = null)
        {
            if (JobBatch.IsActive)
            {
                JobBatch.Add(JobInfo.For<TJob, TArgs>(args, null, timeoutMs));
                return;
            }

            publisher.Publish<TJob, TArgs>(args, null, timeoutMs);
        }

        public static void Publish(TArgs args, TimeSpan runIn, int? timeoutMs = null)
        {
            Publish(args, runIn, MassiveJobsMediator.DefaultInstance, timeoutMs);
        }

        public static void Publish(TArgs args, TimeSpan runIn, IJobPublisher publisher, int? timeoutMs = null)
        {
            if (JobBatch.IsActive)
            {
                JobBatch.Add(JobInfo.For<TJob, TArgs>(args, publisher.TimeProvider.UtcNow().Add(runIn), null, timeoutMs));
                return;
            }

            publisher.Publish<TJob, TArgs>(args, runIn, timeoutMs);
        }

        public static void Publish(TArgs args, DateTime runAtUtc, int? timeoutMs = null)
        {
            Publish(args, runAtUtc, MassiveJobsMediator.DefaultInstance, timeoutMs);
        }

        public static void Publish(TArgs args, DateTime runAtUtc, IJobPublisher publisher, int? timeoutMs = null)
        {
            if (JobBatch.IsActive)
            {
                JobBatch.Add(JobInfo.For<TJob, TArgs>(args, runAtUtc, null, timeoutMs));
                return;
            }

            publisher.Publish<TJob, TArgs>(args, runAtUtc, timeoutMs);
        }

        protected static void Publish(TArgs args, string? groupKey, int? timeoutMs = null)
        {
            Publish(args, groupKey, MassiveJobsMediator.DefaultInstance, timeoutMs);
        }

        protected static void Publish(TArgs args, string? groupKey, IJobPublisher publisher, int? timeoutMs = null)
        {
            var jobInfo = JobInfo.For<TJob, TArgs>(args, groupKey, timeoutMs);

            if (JobBatch.IsActive)
            {
                JobBatch.Add(jobInfo);
                return;
            }

            publisher.Publish(jobInfo);
        }

        public static Task PublishAsync(TArgs args, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return PublishAsync(args, MassiveJobsMediator.DefaultInstance, timeoutMs, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, IJobPublisher publisher, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return PublishOrAddToBatchAsync(JobInfo.For<TJob, TArgs>(args, null, timeoutMs), publisher, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, TimeSpan runIn, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return PublishAsync(args, runIn, MassiveJobsMediator.DefaultInstance, timeoutMs, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, TimeSpan runIn, IJobPublisher publisher, int? timeoutMs = null,
            CancellationToken cancellationToken = default)
        {
            var runAtUtc = publisher.TimeProvider.UtcNow().Add(runIn);
            return PublishOrAddToBatchAsync(JobInfo.For<TJob, TArgs>(args, runAtUtc, null, timeoutMs), publisher, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, DateTime runAtUtc, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return PublishAsync(args, runAtUtc, MassiveJobsMediator.DefaultInstance, timeoutMs, cancellationToken);
        }

        public static Task PublishAsync(TArgs args, DateTime runAtUtc, IJobPublisher publisher, int? timeoutMs = null,
            CancellationToken cancellationToken = default)
        {
            return PublishOrAddToBatchAsync(JobInfo.For<TJob, TArgs>(args, runAtUtc, null, timeoutMs), publisher, cancellationToken);
        }

        protected static Task PublishAsync(TArgs args, string? groupKey, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return PublishAsync(args, groupKey, MassiveJobsMediator.DefaultInstance, timeoutMs, cancellationToken);
        }

        protected static Task PublishAsync(TArgs args, string? groupKey, IJobPublisher publisher, int? timeoutMs = null,
            CancellationToken cancellationToken = default)
        {
            return PublishOrAddToBatchAsync(JobInfo.For<TJob, TArgs>(args, groupKey, timeoutMs), publisher, cancellationToken);
        }

        // Inside a JobBatch the job joins the batch (no I/O: the batch publishes it when it ends).
        private static Task PublishOrAddToBatchAsync(JobInfo jobInfo, IJobPublisher publisher, CancellationToken cancellationToken)
        {
            if (JobBatch.IsActive)
            {
                JobBatch.Add(jobInfo);
                return Task.CompletedTask;
            }

            return publisher.PublishAsync(jobInfo, cancellationToken);
        }
    }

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

        public static Task PublishAsync(int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return JobAsync<TJob, VoidArgs>.PublishAsync(null!, timeoutMs, cancellationToken);
        }

        public static Task PublishAsync(TimeSpan runIn, int? timeoutMs = null, CancellationToken cancellationToken = default)
        {
            return JobAsync<TJob, VoidArgs>.PublishAsync(null!, runIn, timeoutMs, cancellationToken);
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
