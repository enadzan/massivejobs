using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core.Hosting
{
    /// <summary>
    /// Starts the workers with the host and stops them (waiting for in-flight jobs) when the host stops.
    /// Also points the static API (<c>Job&lt;…&gt;.Publish</c>) at this host's services.
    /// </summary>
    public class MassiveJobsBackgroundService : IHostedService
    {
        private readonly ILogger<MassiveJobsBackgroundService> _logger;
        private readonly MassiveJobsHostingOptions _options;
        private readonly IServiceProvider _serviceProvider;

        private MassiveJobsMediator _mediator;

        public MassiveJobsBackgroundService(MassiveJobsHostingOptions options, IServiceProvider serviceProvider, ILogger<MassiveJobsBackgroundService> logger)
        {
            _options = options;
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Initializing MassiveJobs");

            _mediator = MassiveJobsMediator.Initialize(_serviceProvider);

            _options.OnInitAction?.Invoke();

            if (_options.StartWorkers)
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
