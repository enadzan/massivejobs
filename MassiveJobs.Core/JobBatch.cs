using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Collects jobs published through the static <c>Job&lt;…&gt;.Publish</c> API and publishes them together.
    /// The batch flows across <c>await</c> (it's stored in an <see cref="AsyncLocal{T}"/>). A nested batch joins the
    /// outer one: everything is published when the outermost batch completes.
    /// </summary>
    public static class JobBatch
    {
        private static readonly AsyncLocal<List<JobInfo>?> ActiveBatch = new AsyncLocal<List<JobInfo>?>();

        internal static bool IsActive => ActiveBatch.Value != null;

        internal static void Add(JobInfo jobInfo)
        {
            var batch = ActiveBatch.Value ?? throw new InvalidOperationException("Batch is not active");

            lock (batch)
            {
                batch.Add(jobInfo);
            }
        }

        public static void Do(Action action)
        {
            Do(action, MassiveJobsMediator.DefaultInstance);
        }

        public static void Do(Action action, IJobPublisher publisher)
        {
            if (ActiveBatch.Value != null)
            {
                action();
                return;
            }

            var batch = new List<JobInfo>();
            ActiveBatch.Value = batch;
            try
            {
                action();
            }
            finally
            {
                ActiveBatch.Value = null;
            }

            if (batch.Count > 0)
            {
                publisher.Publish(batch);
            }
        }

        public static Task DoAsync(Func<Task> action, CancellationToken cancellationToken = default)
        {
            return DoAsync(action, MassiveJobsMediator.DefaultInstance, cancellationToken);
        }

        public static async Task DoAsync(Func<Task> action, IJobPublisher publisher, CancellationToken cancellationToken = default)
        {
            if (ActiveBatch.Value != null)
            {
                await action().ConfigureAwait(false);
                return;
            }

            // Changes to an AsyncLocal inside an async method don't flow back to the caller,
            // so the batch ends with this method even if ActiveBatch isn't reset.
            var batch = new List<JobInfo>();
            ActiveBatch.Value = batch;
            try
            {
                await action().ConfigureAwait(false);
            }
            finally
            {
                ActiveBatch.Value = null;
            }

            if (batch.Count > 0)
            {
                await publisher.PublishAsync(batch, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
