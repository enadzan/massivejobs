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
        private readonly MassiveJobsSettings _settings;
        private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

        private List<Worker> _workers;
        private PeriodicSeeder _seeder;
        private int _disposed;

        public WorkerCoordinator(MassiveJobsSettings settings, IServiceProvider serviceProvider, ILogger<WorkerCoordinator> logger)
        {
            _settings = settings;
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_workers != null) return;

                _workers = CreateWorkers();
                foreach (var worker in _workers)
                {
                    worker.Start();
                }

                if (DefinesPeriodicJobs)
                {
                    _seeder = new PeriodicSeeder(_serviceProvider);
                    _seeder.Start();
                }

                _logger.LogInformation("Started {WorkerCount} workers", _workers.Count);
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_workers == null) return;

                if (_seeder != null)
                {
                    await _seeder.StopAsync().ConfigureAwait(false);
                    _seeder = null;
                }

                await Task.WhenAll(_workers.Select(w => w.StopAsync())).ConfigureAwait(false);
                _workers = null;

                _logger.LogInformation("Stopped workers");
            }
            finally
            {
                _lock.Release();
            }
        }

        // Starting doesn't do I/O (workers connect in the background), so blocking here is short.
        public void StartJobWorkers() => StartAsync().GetAwaiter().GetResult();

        // Sync-over-async by design: callers expect the workers to be stopped when this returns.
        public void StopJobWorkers() => StopAsync().GetAwaiter().GetResult();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            // The semaphore isn't disposed: a late Stop from another owner (e.g. the static mediator) must still work.
            StopJobWorkers();
        }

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

            for (var i = 0; i < _settings.ImmediateWorkersCount; i++)
            {
                workers.Add(new ImmediateWorker(WorkerType.Immediate, i, _serviceProvider));
            }

            for (var i = 0; i < _settings.LongRunningWorkersCount; i++)
            {
                workers.Add(new ImmediateWorker(WorkerType.LongRunning, i, _serviceProvider));
            }

            return workers;
        }
    }
}
