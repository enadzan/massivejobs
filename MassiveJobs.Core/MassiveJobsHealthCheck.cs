using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Whether this app's workers are consuming their queues:
    /// <c>services.AddHealthChecks().AddCheck&lt;MassiveJobsHealthCheck&gt;("massivejobs")</c>.
    /// <list type="bullet">
    /// <item>Healthy: every worker has a receiver (it's connected and consuming), or the app doesn't run workers.</item>
    /// <item>Degraded: a worker is connecting, or waiting to reconnect after it lost its receiver (it retries with backoff).</item>
    /// <item>Unhealthy (the registration's failure status): a worker has been without a receiver for
    /// <see cref="UnhealthyAfter"/>, e.g. the broker is down.</item>
    /// </list>
    /// The data has each queue's state. Publishing isn't checked: it connects on demand, and a failed publish throws.
    /// </summary>
    public sealed class MassiveJobsHealthCheck : IHealthCheck
    {
        /// <summary>How long a worker can be without a receiver before the check is unhealthy.</summary>
        public static readonly TimeSpan UnhealthyAfter = TimeSpan.FromMinutes(1);

        private readonly IWorkerCoordinator _coordinator;

        public MassiveJobsHealthCheck(IWorkerCoordinator coordinator)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        }

        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            var workers = (_coordinator as WorkerCoordinator)?.Workers;
            if (workers == null || workers.Count == 0)
            {
                return Task.FromResult(HealthCheckResult.Healthy("MassiveJobs workers aren't running in this app"));
            }

            var data = new Dictionary<string, object>();
            var down = new List<string>();
            var longestDown = TimeSpan.Zero;

            foreach (var worker in workers)
            {
                var notReceivingFor = worker.NotReceivingFor;
                if (notReceivingFor == null)
                {
                    data[worker.QueueName] = "consuming";
                    continue;
                }

                data[worker.QueueName] = $"not consuming for {notReceivingFor.Value:hh\\:mm\\:ss}";
                down.Add(worker.QueueName);
                if (notReceivingFor.Value > longestDown) longestDown = notReceivingFor.Value;
            }

            HealthCheckResult result;
            if (down.Count == 0)
            {
                result = HealthCheckResult.Healthy($"{workers.Count} MassiveJobs workers are consuming", data);
            }
            else
            {
                var description = $"MassiveJobs workers not consuming ({longestDown:hh\\:mm\\:ss}): {string.Join(", ", down)}";
                var status = longestDown >= UnhealthyAfter ? context?.Registration?.FailureStatus ?? HealthStatus.Unhealthy : HealthStatus.Degraded;
                result = new HealthCheckResult(status, description, data: data);
            }

            return Task.FromResult(result);
        }
    }
}
