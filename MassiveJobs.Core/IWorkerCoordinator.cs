using System;
using System.Threading;
using System.Threading.Tasks;

namespace MassiveJobs.Core
{
    public interface IWorkerCoordinator : IDisposable
    {
        /// <summary>
        /// Starts the workers. Returns once they are started; each worker connects to the broker in the background
        /// and keeps reconnecting (with backoff) until it is stopped.
        /// </summary>
        Task StartAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Stops the workers gracefully: they take no new jobs, and the running jobs get to finish, for at most
        /// <see cref="MassiveJobsOptions.ShutdownTimeout"/> or until <paramref name="cancellationToken"/> is cancelled
        /// (the host's shutdown timeout). Then the jobs still running are cancelled, and it waits at most 5 s more for them.
        /// Messages of jobs that didn't finish are redelivered, without counting a retry.
        /// </summary>
        Task StopAsync(CancellationToken cancellationToken = default);

        /// <summary>Synchronous wrapper around <see cref="StartAsync"/>.</summary>
        void StartJobWorkers();

        /// <summary>Synchronous wrapper around <see cref="StopAsync"/>. Blocks until the workers are stopped.</summary>
        void StopJobWorkers();
    }
}
