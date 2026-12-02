using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Starts MassiveJobs with the host: checks the options and the registrations, points the static API
    /// (<c>Job&lt;…&gt;.Publish</c>) at this host's services, and starts the workers unless
    /// <see cref="MassiveJobsOptions.StartWorkers"/> is false. Stops the workers (waiting for running jobs) when the host stops.
    /// The static API is set up in <see cref="StartingAsync"/>, before any hosted service starts, and cleared in
    /// <see cref="StoppedAsync"/>, after all have stopped: other hosted services can publish in their StartAsync and
    /// StopAsync whatever their order. A host older than 8.0 doesn't call those two; then StartAsync and StopAsync do it.
    /// If the host never stops (its start failed after StartingAsync), disposing the container clears it.
    /// </summary>
    internal sealed class MassiveJobsHostedService : IHostedLifecycleService, IDisposable
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<MassiveJobsHostedService> _logger;
        private MassiveJobsMediator? _mediator;
        private bool _hostCallsLifecycle;

        public MassiveJobsHostedService(IServiceProvider serviceProvider, ILogger<MassiveJobsHostedService> logger)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        public Task StartingAsync(CancellationToken cancellationToken)
        {
            _hostCallsLifecycle = true;
            Initialize();
            return Task.CompletedTask;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            var mediator = _mediator ?? Initialize();

            if (_serviceProvider.GetRequiredService<MassiveJobsOptions>().StartWorkers)
            {
                // Returns quickly: workers connect to the broker in the background and retry with backoff.
                await mediator.StartAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            var mediator = _mediator;
            if (mediator == null) return;

            Log.Stopping(_logger);

            try
            {
                await mediator.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (!_hostCallsLifecycle) Deinitialize();
            }
        }

        public Task StoppedAsync(CancellationToken cancellationToken)
        {
            Deinitialize();
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            // Nothing to do after a normal stop. After a failed start the static API would otherwise keep pointing at a
            // disposed container (H4).
            Deinitialize();
        }

        private MassiveJobsMediator Initialize()
        {
            Log.Starting(_logger);

            // Throws on invalid options or registrations, which stops the host from starting.
            _mediator = MassiveJobsMediator.Initialize(_serviceProvider);
            return _mediator;
        }

        private void Deinitialize()
        {
            // Clears the static API only if it still points at this host, and stops the workers if they're still running.
            MassiveJobsMediator.Deinitialize(_mediator);
            _mediator = null;
        }
    }
}
