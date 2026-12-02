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
        /// Stops the workers and waits for in-flight jobs to finish or observe cancellation.
        /// Messages that weren't completed are redelivered.
        /// </summary>
        Task StopAsync(CancellationToken cancellationToken = default);

        /// <summary>Synchronous wrapper around <see cref="StartAsync"/>.</summary>
        void StartJobWorkers();

        /// <summary>Synchronous wrapper around <see cref="StopAsync"/>. Blocks until the workers are stopped.</summary>
        void StopJobWorkers();
    }
}
