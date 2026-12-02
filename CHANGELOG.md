# Changelog

## Unreleased: 1.0.0

1.0 is a breaking release. The last published version is **0.45.1** (July 2021); everything below is relative to it.

### Upgrading

- **Drain the binary messages first.** `SimpleBinarySerializer` is gone. If you configured it, let the queues empty (or move
  the messages away) before deploying 1.0. Messages produced by the default JSON serializer of 0.4x are fully compatible:
  1.0 reads them and writes the same bytes, so old and new workers can run side by side during a rolling deploy.
- **RabbitMQ topology is additive.** Existing queues are declared with the same arguments as before. 1.0 adds the delay
  tiers (`{prefix}massivejobs.delay.1m|10m|1h|6h|1d`, each a fanout exchange plus a queue). The account needs permission to declare them.
- **Scheduled jobs and retries held by 0.4x workers** go back to their queues when those workers stop, and 1.0 workers
  pick them up.

### Breaking changes

Since 0.45.1, from the 2023 refactor (previously unreleased):

- MassiveJobs' own DI and logging abstractions were replaced by `Microsoft.Extensions.DependencyInjection` and
  `Microsoft.Extensions.Logging`. Configure with `JobsBuilder.Configure(services)` or `services.AddMassiveJobs()`.
- The `MassiveJobs.Logging.Log4Net`, `.NLog` and `.Serilog` packages were removed: plug your logger into
  `Microsoft.Extensions.Logging` instead.
- The SQL Server broker (`MassiveJobs.SqlServerBroker`) was removed.

In 1.0:

- **Target frameworks:** `net11.0`, `net10.0`, `netstandard2.0` (which covers .NET Framework 4.6.2+ and .NET 8/9).
- **RabbitMQ.Client 7.** `ModelPool`, `ModelPoolEntry` and `ConnectionExtensions` were removed; `RabbitMqMessageBroker` was rewritten.
- **Async transport contracts.** `IMessagePublisher` (`PublishAsync`, `PublishDelayedAsync`), `IMessageConsumer`
  (`ConnectAsync`, `CreateReceiverAsync`) and `IMessageReceiver` (`ChannelReader<RawMessage> Messages`, `AckAsync`,
  `RejectAsync`, `IAsyncDisposable`) replace the sync ones. `IMessageConsumer.Disconnected` is gone: each worker recovers
  its own receiver.
- **Broker transactions removed:** `IBrokerTransaction`, `IMessageReceiver.BeginTransaction` and the job `UseTransaction`
  property. They only existed for the SQL Server broker.
- **`IJobPublisher`** gained `PublishAsync`. Custom implementations must add it.
- **`IJobRunner`** is now `Task RunJobAsync(JobInfo, IServiceScope, CancellationToken)`. It runs the job and throws on failure;
  rescheduling and acknowledging moved to the workers.
- **`IWorkerCoordinator`** gained `StartAsync`/`StopAsync`. The workers (`Worker`, `WorkerImmediate`, `WorkerScheduled`,
  `BatchProcessor`), `IWorker`, `WorkerCoordinator` and `WorkerType` are internal now.
- **`MassiveJobsSettings`:** the four `*WorkersBatchSize` settings are obsolete and have no effect (workers no longer batch).
- **`MassiveJobsMediator.Initialize`** replaces an existing instance instead of ignoring the call, and returns the new instance.
- **`MassiveJobsBackgroundService`** is a plain `IHostedService`: it starts the workers in `StartAsync` and stops them
  (waiting for in-flight jobs) in `StopAsync`, instead of polling every 10 s.
- **Job construction** uses `ActivatorUtilities`: the constructor is chosen deterministically and every parameter is
  resolved from the job's scope (an `IJobPublisher` parameter gets the scoped publisher, as before).
- **`ReflectionUtilities.JobReflectionInfo`** no longer exposes constructor or transaction information.

### Fixed

- **Scheduled jobs, retries and periodic jobs stopped on current RabbitMQ (C1, C2).** Workers held these messages
  unacknowledged until due, which RabbitMQ's consumer timeout (30 min by default) breaks, and a closed channel went
  unnoticed. Jobs due more than a minute ahead now wait in broker delay queues (TTL + dead-lettering) instead. Periodic
  definitions are refreshed before the timeout (`PeriodicRefreshInterval`, default 10 min). A lost channel or a consumer
  cancelled by the broker restarts only the affected worker.
- **A message that couldn't be deserialized restarted every worker, forever (C3).** It now goes to the failed queue,
  unchanged, with `massivejobs-error` and `massivejobs-original-queue` headers.
- **Publishing failed permanently after a channel error (C4).** Closed channels are discarded, and the publish is retried
  once on a new channel.
- **Jobs that had already succeeded ran again** when rescheduling a failed job in the same batch failed (H1). Each message
  is acknowledged on its own; only the failed one is redelivered.
- **Job timeouts weren't enforced (H2).** A job published with an explicit timeout that ignores cancellation is abandoned
  after the timeout (plus 1 s grace) and retried. Jobs without an explicit timeout keep the cooperative 5 s token.
- **`JobBatch` threw on nesting and didn't flow across `await` (H3).** Nested batches join the outer batch; `JobBatch.DoAsync` added.
- **The static API kept the first host's services**, possibly already disposed (H4).
- **Jobs implementing `IDisposable`/`IAsyncDisposable` were never disposed (M1).**
- **Periodic jobs with `PeriodicWorkersCount = 0` threw `DivideByZeroException`, and some group keys threw `OverflowException` (M4).**
- **`SimpleBinarySerializer` silently dropped `bool` (and other unsupported) properties and the error text (M9).** Fixed by removal.
- **The in-memory receiver hung on dispose if never started (L3).** `UseInMemoryBroker` in Core.Hosting duplicated Core's (L4).

### Added

- Async publishing everywhere: `IJobPublisher.PublishAsync`, `PublishAsync`/`PublishPeriodicAsync`/`CancelPeriodicAsync`
  extension methods, `JobBatch.DoAsync`.
- `MassiveJobsSettings.PeriodicRefreshInterval`.
- `RawMessage.Headers`.
