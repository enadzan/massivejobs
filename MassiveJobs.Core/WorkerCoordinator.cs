using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Creates, starts and stops the workers. Each worker reconnects on its own, so the coordinator no longer
    /// restarts every worker when one of them fails.
    /// </summary>
    internal sealed class WorkerCoordinator : IWorkerCoordinator
    {
        private readonly ILogger<WorkerCoordinator> _logger;
        private readonly IServiceProvider _serviceProvider;
        private readonly MassiveJobsOptions _options;
        private readonly TimeProvider _timeProvider;
        private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

        private List<Worker>? _workers;
        private PeriodicSeeder? _seeder;
        private int _disposed;

        public WorkerCoordinator(MassiveJobsOptions options, TimeProvider timeProvider, IServiceProvider serviceProvider, ILogger<WorkerCoordinator> logger)
        {
            _options = options;
            _timeProvider = timeProvider;
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_workers != null) return;

                var workers = CreateWorkers();
                foreach (var worker in workers)
                {
                    worker.Start();
                }

                Volatile.Write(ref _workers, workers);

                if (DefinesPeriodicJobs)
                {
                    _seeder = new PeriodicSeeder(_serviceProvider);
                    _seeder.Start();
                }

                Log.WorkersStarted(_logger, workers.Count);
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            // Created before anything is awaited, so the shutdown timeout counts from the call.
            using (var timeoutSource = CreateShutdownTimeoutSource())
            using (var abortSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token))
            {
                // Not cancellable: a stop that comes with an already cancelled token must still stop the workers.
                await _lock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (_workers == null) return;

                    if (_seeder != null)
                    {
                        await _seeder.StopAsync().ConfigureAwait(false);
                        _seeder = null;
                    }

                    Log.WorkersStopping(_logger, _options.ShutdownTimeout);

                    await Task.WhenAll(_workers.Select(w => w.StopAsync(abortSource.Token))).ConfigureAwait(false);
                    _workers = null;

                    Log.WorkersStopped(_logger);
                }
                finally
                {
                    _lock.Release();
                }
            }
        }

#pragma warning disable VSTHRD002 // documented sync wrappers
        // Starting doesn't do I/O (workers connect in the background), so blocking here is short.
        public void StartJobWorkers() => StartAsync().GetAwaiter().GetResult();

        // Sync-over-async by design: callers expect the workers to be stopped when this returns.
        public void StopJobWorkers() => StopAsync().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002

        /// <summary>
        /// Stops the workers without waiting for running jobs: they're cancelled at once (and redelivered).
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            // The semaphore isn't disposed: a late Stop from another owner (e.g. the static mediator) must still work.
#pragma warning disable VSTHRD002 // a documented sync wrapper
            StopAsync(new CancellationToken(canceled: true)).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        }

        private CancellationTokenSource CreateShutdownTimeoutSource()
        {
            if (_options.ShutdownTimeout > TimeSpan.Zero) return _timeProvider.CreateTimeoutSource(_options.ShutdownTimeout);

            var source = new CancellationTokenSource();
            source.Cancel();
            return source;
        }

        /// <summary>The started workers; null while they aren't started.</summary>
        internal IReadOnlyList<Worker>? Workers => Volatile.Read(ref _workers);

        private bool DefinesPeriodicJobs => _serviceProvider.GetRequiredService<PeriodicJobRegistry>().Entries.Count > 0;

        private List<Worker> CreateWorkers()
        {
            var workers = new List<Worker>();

            // Only apps that define periodic jobs consume the periodic queue: an app without the definitions would drop
            // every run it got as the active consumer.
            if (DefinesPeriodicJobs)
            {
                workers.Add(new PeriodicWorker(_serviceProvider));
            }

            for (var i = 0; i < _options.ImmediateWorkersCount; i++)
            {
                workers.Add(new ImmediateWorker(WorkerType.Immediate, i, _serviceProvider));
            }

            for (var i = 0; i < _options.LongRunningWorkersCount; i++)
            {
                workers.Add(new ImmediateWorker(WorkerType.LongRunning, i, _serviceProvider));
            }

            return workers;
        }
    }
}
