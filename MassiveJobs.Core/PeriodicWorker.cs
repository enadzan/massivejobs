using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Consumes the periodic queue (single active consumer: one app at a time, among the apps that define periodic jobs). Each message is one run of a periodic job,
    /// delivered by the broker at its time. The worker publishes the next run as a delayed message, then the job, then
    /// acknowledges the run. It holds nothing between runs.
    /// <para>
    /// Every app with workers also publishes the next run of each of its periodic jobs (see <see cref="PeriodicSeeder"/>),
    /// so several copies of a run can arrive. Run times depend only on the schedule, so the copies have the same time: the
    /// worker remembers the last run time it handled per job and drops runs at or before it. A run of a definition this
    /// app doesn't have, or of another version, is dropped too.
    /// </para>
    /// </summary>
    internal sealed class PeriodicWorker : Worker
    {
        private readonly PeriodicJobRegistry _registry;

        // The last run handled per periodic job id. Lost when the worker restarts or another app takes over the queue,
        // so a run can then happen twice (at-least-once, like every job).
        private readonly Dictionary<string, DateTime> _lastRunTimes = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        public PeriodicWorker(IServiceProvider serviceProvider)
            : base(WorkerType.Periodic, 0, serviceProvider, serviceProvider.GetRequiredService<ILogger<PeriodicWorker>>())
        {
            _registry = serviceProvider.GetRequiredService<PeriodicJobRegistry>();
        }

        // Runs are handled one at a time (the de-duplication relies on it); a small prefetch keeps the next ones close.
        protected override ReceiverOptions ReceiverOptions { get; } = new ReceiverOptions { PrefetchCount = 20 };

        protected override Task ProcessAsync(IMessageReceiver receiver, CancellationToken stoppingToken, CancellationToken jobsToken)
        {
            return ReadAllAsync(receiver, msg => HandleAsync(receiver, msg, jobsToken), stoppingToken);
        }

        private async Task HandleAsync(IMessageReceiver receiver, RawMessage message, CancellationToken jobsToken)
        {
            // A run of a job this app doesn't register is a run of a periodic job it doesn't define (e.g. one of a newer
            // version of the app): drop it, like a run of an undefined id. The seeders of the apps that define it put the
            // chain back.
            if (HasUnknownTag(message))
            {
                Log.PeriodicRunOfUnknownTag(Logger, message.TypeTag);
                await receiver.AckAsync(message.DeliveryTag, false, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            JobInfo? run;
            using (var scope = ServiceProvider.CreateScope())
            {
                if (!TryDeserializeJob(message, scope, out run, out var error))
                {
                    await MoveToFailedQueueAsync(receiver, message, error, jobsToken).ConfigureAwait(false);
                    MassiveJobsDiagnostics.RecordUnreadable(QueueName);
                    return;
                }
            }

            var id = run.GroupKey;
            var runInfo = run.PeriodicRunInfo;

            if (runInfo == null || id == null || id.Length == 0)
            {
                Log.NotAPeriodicRun(Logger, QueueName, run.JobType);
                await receiver.AckAsync(message.DeliveryTag, false, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (!_registry.TryGet(id, out var entry))
            {
                Log.PeriodicRunUndefined(Logger, id);
                MassiveJobsDiagnostics.RecordPeriodicRun(id, MassiveJobsDiagnostics.Undefined);
                await receiver.AckAsync(message.DeliveryTag, false, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (runInfo.Version != entry.Version)
            {
                Log.PeriodicRunOfOtherVersion(Logger, id, runInfo.Version, entry.Version);
                MassiveJobsDiagnostics.RecordPeriodicRun(id, MassiveJobsDiagnostics.OtherVersion);
                await receiver.AckAsync(message.DeliveryTag, false, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var runTime = runInfo.RunTimeUtc;

            if (_lastRunTimes.TryGetValue(id, out var lastRunTime) && runTime <= lastRunTime)
            {
                Log.PeriodicRunCopy(Logger, runTime, id);
                MassiveJobsDiagnostics.RecordPeriodicRun(id, MassiveJobsDiagnostics.Copy);
                await receiver.AckAsync(message.DeliveryTag, false, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            // A run that comes late (no worker was running at its time) runs once; the runs missed since are skipped.
            var now = TimeProvider.UtcNow();
            var nextRunTime = entry.Definition.Schedule.NextAfter(runTime > now ? runTime : now);

            using (var scope = ServiceProvider.CreateScope())
            {
                var publisher = scope.ServiceProvider.GetRequiredService<IJobPublisher>();

                // The next run first, then the job, each confirmed before the next step: they go to different queues, so
                // one call wouldn't make them atomic. If either fails, the run isn't acknowledged and is redelivered. A
                // failed job publish leaves an extra next run, a copy that's dropped when due; published together, a
                // failed next run left the job published, and the redelivered run ran it twice.
                await publisher.PublishAsync(entry.CreateRunMessage(nextRunTime), jobsToken).ConfigureAwait(false);
                await publisher.PublishAsync(entry.CreateJob(), jobsToken).ConfigureAwait(false);
            }

            _lastRunTimes[id] = runTime;
            MassiveJobsDiagnostics.RecordPeriodicRun(id, MassiveJobsDiagnostics.Started);

            await receiver.AckAsync(message.DeliveryTag, false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Makes sure the next run of each periodic job defined in this app is in the broker: at start, and then every
    /// <see cref="MassiveJobsOptions.PeriodicSeedInterval"/> for jobs whose next run time changed since the last time.
    /// Normally the runs chain on their own and these copies are dropped as duplicates; they restore a chain that was
    /// lost, e.g. when an app with another version of the definition dropped a run.
    /// </summary>
    internal sealed class PeriodicSeeder
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly PeriodicJobRegistry _registry;
        private readonly MassiveJobsOptions _options;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<PeriodicSeeder> _logger;
        private readonly Dictionary<string, DateTime> _seeded = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        private CancellationTokenSource? _stopSource;
        private Task? _runTask;

        public PeriodicSeeder(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
            _registry = serviceProvider.GetRequiredService<PeriodicJobRegistry>();
            _options = serviceProvider.GetRequiredService<MassiveJobsOptions>();
            _timeProvider = serviceProvider.GetRequiredService<TimeProvider>();
            _logger = serviceProvider.GetRequiredService<ILogger<PeriodicSeeder>>();
        }

        public void Start()
        {
            if (_registry.Entries.Count == 0 || _runTask != null) return;

            _stopSource = new CancellationTokenSource();
            var token = _stopSource.Token;
            _runTask = Task.Run(() => RunAsync(token), CancellationToken.None);
        }

        public async Task StopAsync()
        {
            if (_runTask == null) return;

            await _stopSource!.CancelAsync().ConfigureAwait(false);
            try
            {
                await _runTask.ConfigureAwait(false);
            }
            finally
            {
                _stopSource?.Dispose();
                _stopSource = null;
                _runTask = null;
            }
        }

        private async Task RunAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await SeedAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.PeriodicSeedFailed(_logger, ex);
                }

                try
                {
                    await _timeProvider.DelayAsync(_options.PeriodicSeedInterval, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task SeedAsync(CancellationToken cancellationToken)
        {
            var now = _timeProvider.UtcNow();
            var runs = new List<(string Id, DateTime RunTime, JobInfo Message)>();

            foreach (var entry in _registry.Entries)
            {
                var runTime = entry.Definition.Schedule.NextAfter(now);
                if (_seeded.TryGetValue(entry.Definition.Id, out var seeded) && seeded == runTime) continue;

                runs.Add((entry.Definition.Id, runTime, entry.CreateRunMessage(runTime)));
            }

            if (runs.Count == 0) return;

            using (var scope = _serviceProvider.CreateScope())
            {
                var publisher = scope.ServiceProvider.GetRequiredService<IJobPublisher>();
                var messages = new List<JobInfo>(runs.Count);
                foreach (var run in runs) messages.Add(run.Message);

                await publisher.PublishAsync(messages, cancellationToken).ConfigureAwait(false);
            }

            foreach (var run in runs) _seeded[run.Id] = run.RunTime;

            Log.PeriodicJobsSeeded(_logger, runs.Count);
        }
    }
}
