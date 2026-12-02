using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Starts MassiveJobs with the host: checks the settings and the registrations, points the static API
    /// (<c>Job&lt;…&gt;.Publish</c>) at this host's services, and starts the workers unless
    /// <see cref="MassiveJobsSettings.StartWorkers"/> is false. Stops the workers (waiting for running jobs) when the host stops.
    /// </summary>
    internal sealed class MassiveJobsHostedService : IHostedService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<MassiveJobsHostedService> _logger;
        private MassiveJobsMediator _mediator;

        public MassiveJobsHostedService(IServiceProvider serviceProvider, ILogger<MassiveJobsHostedService> logger)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Starting MassiveJobs");

            // Throws on invalid settings or registrations, which stops the host from starting.
            _mediator = MassiveJobsMediator.Initialize(_serviceProvider);

            if (_serviceProvider.GetRequiredService<MassiveJobsSettings>().StartWorkers)
            {
                // Returns quickly: workers connect to the broker in the background and retry with backoff.
                await _mediator.StartAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            var mediator = _mediator;
            if (mediator == null) return;

            _logger.LogInformation("Stopping MassiveJobs");

            try
            {
                await mediator.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                MassiveJobsMediator.Deinitialize(mediator);
                _mediator = null;
            }
        }
    }
}
