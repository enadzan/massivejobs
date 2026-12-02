# Changelog

## Unreleased: 1.0.0

1.0 is a breaking release. The last published version is **0.45.1** (July 2021); everything below is relative to it.

### Upgrading

- **RabbitMQ 4.4 or later is required.** Scheduled jobs, retries and periodic runs use the quorum queues' delayed delivery
  (`x-opt-delivery-time`), new in 4.4. MassiveJobs refuses to connect to an older server.
- **Start with empty queues.** 1.0 declares quorum queues, and drops the scheduled, error and stats queues. RabbitMQ refuses
  to redeclare an existing classic queue as a quorum queue, so drain and delete the 0.4x queues (or use a new `NamePrefix`
  or virtual host). Messages of 0.4x aren't migrated.
- **Periodic jobs are defined in code**, at startup, with `WithPeriodicJob` (see below), instead of published at runtime.

### Breaking changes

Since 0.45.1, from the 2023 refactor (previously unreleased):

- MassiveJobs' own DI and logging abstractions were replaced by `Microsoft.Extensions.DependencyInjection` and
  `Microsoft.Extensions.Logging`. Configure with `JobsBuilder.Configure(services)` or `services.AddMassiveJobs()`.
- The `MassiveJobs.Logging.Log4Net`, `.NLog` and `.Serilog` packages were removed: plug your logger into
  `Microsoft.Extensions.Logging` instead.
- The SQL Server broker (`MassiveJobs.SqlServerBroker`) was removed.

In 1.0:

- **Target frameworks:** `net11.0`, `net10.0`, `netstandard2.0` (which covers .NET Framework 4.6.2+ and .NET 8/9).
- **RabbitMQ.Client 7, RabbitMQ 4.4, quorum queues.** `ModelPool`, `ModelPoolEntry` and `ConnectionExtensions` were removed;
  `RabbitMqMessageBroker` was rewritten. `RabbitMqSettings.PrefetchCount` was removed: the prefetch count is
  `MassiveJobsSettings.BatchSize`.
- **No scheduled or error queues.** A scheduled job or a retry waits, delayed by the broker, in the immediate or long-running
  queue it runs from. Removed: `MassiveJobsSettings.ScheduledWorkersCount`, `ScheduledQueueNameTemplate`, `ErrorQueueName`,
  `StatsQueueName` and the four `*WorkersBatchSize` settings.
- **Periodic jobs** are defined in code: `JobsBuilder.WithPeriodicJob<TJob>(id, schedule)` (or
  `MassiveJobsHostingBuilder.WithPeriodicJob`), with a `PeriodicSchedule` (`Cron(expression, timeZoneId)`, UTC by default, or
  `Every(seconds)`, aligned to whole intervals). Removed: `PublishPeriodic`, `PublishPeriodicAsync`, `CancelPeriodic`,
  `CancelPeriodicAsync` (static and extension methods), and periodic end times. To stop a periodic job, remove its definition;
  to change it, change the definition (the old version's runs are dropped). Every app that defines periodic jobs must
  define the same ones. Runs go to one queue, `{prefix}massivejobs.periodic`, consumed by one app at a time among those that
  define periodic jobs. Removed: `MassiveJobsSettings.PeriodicWorkersCount`, `PeriodicQueueNameTemplate` (now
  `PeriodicQueueName`) and `JobInfo.GetGroupKeyHashCode`.
- **Async transport contracts.** `IMessagePublisher` (`PublishAsync`, with `RawMessage.DeliverAtUtc` for delayed delivery),
  `IMessageConsumer` (`ConnectAsync`, `CreateReceiverAsync`) and `IMessageReceiver` (`ChannelReader<RawMessage> Messages`,
  `AckAsync(tag, multiple)`, `RejectAsync`, `IAsyncDisposable`) replace the sync ones. `IMessageConsumer.Disconnected` is gone: each worker recovers
  its own receiver.
- **Broker transactions removed:** `IBrokerTransaction`, `IMessageReceiver.BeginTransaction` and the job `UseTransaction`
  property. They only existed for the SQL Server broker.
- **`IJobPublisher`** gained `PublishAsync`. Custom implementations must add it.
- **`IJobRunner`** is now `Task RunJobAsync(JobInfo, IServiceScope, CancellationToken)`. It runs the job and throws on failure;
  rescheduling and acknowledging moved to the workers.
- **`IWorkerCoordinator`** gained `StartAsync`/`StopAsync`. The workers (`Worker`, `WorkerImmediate`, `WorkerScheduled`,
  `BatchProcessor`), `IWorker`, `WorkerCoordinator` and `WorkerType` are internal now.
- **`MassiveJobsMediator.Initialize`** replaces an existing instance instead of ignoring the call, and returns the new instance.
- **`MassiveJobsBackgroundService`** is a plain `IHostedService`: it starts the workers in `StartAsync` and stops them
  (waiting for in-flight jobs) in `StopAsync`, instead of polling every 10 s.
- **Job construction** uses `ActivatorUtilities`: the constructor is chosen deterministically and every parameter is
  resolved from the job's scope (an `IJobPublisher` parameter gets the scoped publisher, as before).
- **`ReflectionUtilities.JobReflectionInfo`** no longer exposes constructor or transaction information.

### Fixed

- **Scheduled jobs, retries and periodic jobs stopped on current RabbitMQ (C1, C2).** Workers held these messages
  unacknowledged until due, which RabbitMQ's consumer timeout (30 min by default) breaks, and a closed channel went
  unnoticed. Now the broker holds them (delayed delivery) and workers hold nothing. A lost channel or a consumer cancelled
  by the broker restarts only the affected worker.
- **A message that couldn't be deserialized restarted every worker, forever (C3).** It now goes to the failed queue,
  unchanged, with `massivejobs-error` and `massivejobs-original-queue` headers.
- **Publishing failed permanently after a channel error (C4).** Closed channels are discarded, and the publish is retried
  once on a new channel.
- **Jobs that had already succeeded ran again** when rescheduling a failed job in the same batch failed (H1). Only the
  failed message is redelivered; finished jobs are acknowledged before the worker restarts.
- **Job timeouts weren't enforced (H2).** A job published with an explicit timeout that ignores cancellation is abandoned
  after the timeout (plus 1 s grace) and retried. Jobs without an explicit timeout keep the cooperative 5 s token.
- **`JobBatch` threw on nesting and didn't flow across `await` (H3).** Nested batches join the outer batch; `JobBatch.DoAsync` added.
- **The static API kept the first host's services**, possibly already disposed (H4).
- **Jobs implementing `IDisposable`/`IAsyncDisposable` were never disposed (M1).**
- **Periodic jobs with `PeriodicWorkersCount = 0` threw `DivideByZeroException`, and some group keys threw `OverflowException` (M4).**
  Fixed by removal: there is one periodic queue.
- **`SimpleBinarySerializer` silently dropped `bool` (and other unsupported) properties and the error text (M9).** Fixed by removal.
- **The in-memory receiver hung on dispose if never started (L3).** `UseInMemoryBroker` in Core.Hosting duplicated Core's (L4).

### Added

- Async publishing everywhere: `IJobPublisher.PublishAsync`, `PublishAsync` extension methods, `JobBatch.DoAsync`.
- `MassiveJobsSettings.BatchSize`: how many jobs an immediate worker holds (default 200). Finished jobs are acknowledged
  together, half a batch at a time; on RabbitMQ that drains a backlog about a third faster at the same prefetch.
- Periodic jobs in code: `WithPeriodicJob`, `PeriodicJobDefinition`, `PeriodicSchedule`, `MassiveJobsSettings.PeriodicSeedInterval`.
- Messages delivered too many times without being settled (a job that crashes the process) go to the failed queue.
- `RawMessage.Headers`, `RawMessage.DeliverAtUtc`.
