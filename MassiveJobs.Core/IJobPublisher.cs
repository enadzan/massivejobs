using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MassiveJobs.Core
{
    public interface IJobPublisher : IDisposable
    {
        /// <summary>
        /// Publishes jobs and completes when the broker has accepted them.
        /// </summary>
        Task PublishAsync(IEnumerable<JobInfo> jobs, CancellationToken cancellationToken = default);

        /// <summary>
        /// Synchronous wrapper around <see cref="PublishAsync"/>, for code that can't await (constructors, synchronous
        /// interfaces, call chains that aren't async). It blocks the calling thread until the broker has accepted the jobs.
        /// Prefer <see cref="PublishAsync"/>.
        /// </summary>
        void Publish(IEnumerable<JobInfo> jobs);

        /// <summary>
        /// The clock that relative times are measured with: a job published to run in 5 minutes runs 5 minutes after
        /// this clock's now. Retries are scheduled with it too.
        /// </summary>
        TimeProvider TimeProvider { get; }
    }
}
