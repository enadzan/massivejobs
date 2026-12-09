# Changelog

## 1.4.0 (2026-12-09)

### Added

- **The Redis broker**, a new package: `MassiveJobs.RedisBroker`, with `.UseRedis(o => o.ConnectionString = "…")` in
  place of `.UseRabbitMq(…)`. It needs Redis 8.8 or later (checked when it connects) and runs the same jobs, retries,
  periodic jobs and continuations, at least once; each queue is a Redis stream read by one consumer group, and delayed
  jobs wait in a second stream and a sorted set. `RedisOptions.ConnectionString` is a StackExchange.Redis configuration
  string, and follows reloaded configuration like `RabbitMqOptions`. Differences from RabbitMQ: idle workers poll (a
  delayed job can start up to about 2 s after its time), an app that dies leaves its jobs to the others after 30 s, and
  `IFailedJobs` holds nothing while it reads, so two requeues at once publish the jobs twice. Log events 2001-2025. The
  docs page "Redis" has the details and the server settings (persistence, no eviction).

## 1.3.0 (2026-12-08)

### Added

- **RabbitMQ options can change while the app runs.** With reloadable configuration (`BindConfiguration("RabbitMq")`
  and a provider that reloads: a secret store, service discovery), changed options (credentials, hosts, ...) apply from
  the next connection on, without a restart; an open connection is kept until it closes (RabbitMQ closes the
  connections of a deleted user). Reloaded options that fail validation are logged and ignored, and the last valid ones
  stay. Log events 1013-1014. Moving to another broker strands the jobs waiting on the old one: the new docs page
  "Moving to another broker" describes how to move them (shovels).

## 1.2.0 (2026-12-06)

### Changed

- **`JobAsync` jobs override `PerformAsync`.** `JobAsync<TJob, TArgs>.PerformAsync(TArgs, CancellationToken)` and
  `JobAsync<TJob>.PerformAsync(CancellationToken)` are the methods to override. `Perform`, their 1.0 name, is obsolete
  (warning CS0672) but still works: the default `PerformAsync` calls it, so jobs written for 1.0 and 1.1 run unchanged,
  compiled against 1.2 or not. A `JobAsync` class that overrides neither is the new compile error MJ0008 (from the C#
  source generator: where it doesn't run, such a class compiles and each run fails with NotImplementedException).
  Two cases need a change: an override of `Perform` that calls `PerformAsync` without overriding it recurses (override
  `PerformAsync` instead), and a job class that declares its own `PerformAsync` now hides the base method (warning CS0114:
  make it the override).
- **Plain-class jobs can name their method `PerformAsync`**, with the same shapes as `Perform`. It counts only in a class
  without a public `Perform`, so a class that has one runs it as before.

## 1.1.0 (2026-12-03)

### Added

- **Periodic jobs that don't overlap.** `[PeriodicJob(..., DisableConcurrentExecution = true, TimeoutMs = ...)]` skips
  runs while the job of an earlier run hasn't finished: succeeded, or failed and ran out of retries. The job still runs in
  the immediate or long-running queues. A timeout is required: if the job's report that it finished is lost, it counts as
  finished once all its attempts could have run.
- **Retries per job.** `[JobRetry(3, new[] { 10, 60, 300 })]` on a job class sets its own retries, and optionally its
  delays in seconds (the last one repeats), in place of `MassiveJobsOptions.MaxRetries` and the default delays.
  `[JobRetry(0)]` sends a failed job to the failed queue at once. A periodic job with `DisableConcurrentExecution` counts
  its own retries in the time a lost report blocks its runs.
- **Continuations.** `job.ContinueWith(JobInfo.For<Next>())` starts a job when another has finished: on success (the
  default), on failure (`JobContinuation.OnFailure`) or either way (`OnFinish`), at once or after a delay
  (`ContinueWith(next, delay: TimeSpan.FromHours(1))`, counted from the job's finish). They chain, travel in the job's message
  and its retries, and need no state anywhere. A continuation whose condition isn't met is skipped and counts as failed for
  its own continuations. A job requeued from the failed queue starts over without them. New `JobInfo.For<TJob>()` for a
  job without arguments, and the metric `massivejobs.continuation.skipped`.

### Wire format

Additions, which 1.0 apps ignore (`v1.1.json` holds them):

- `PeriodicRunInfo.InFlightUntilUtc` in a periodic run: until when the job of an earlier run may still run.
- The message `massivejobs.periodic.done` (body `{"Id":"..."}`) in the periodic queue, sent when such a job has finished.
  A 1.0 app that consumes the periodic queue drops it as an unknown tag.
- The header `massivejobs-periodic-job-id` on the job, which names the periodic job to report to.
- `C` in the envelope: the job's continuations, `[{"W":condition,"J":job tag,"D":delay in ms,"B":the continuation's envelope}]`
  (`D` only when set). A 1.0
  app ignores it: if it runs or retries such a job, the continuations are lost. Publish continuations once every app that
  runs jobs is on 1.1.

During a rolling deployment from 1.0, a periodic job that gets `DisableConcurrentExecution` is a new version: the old apps
drop its runs, as with any change to the attribute.

## 1.0.1 (2026-12-03)

### Fixed

- **The packages had no README on nuget.org.** Both packages include it now.
- **A periodic job could run twice when publishing its next run failed.** A run published the job and the next run
  together, to two queues. When only the next run failed, the job was already out, and the redelivered run published
  it again. The next run is published first now, and the job once the broker has confirmed it.

## 1.0.0 (2026-12-02)

1.0 is a breaking release. The last published version is **0.45.1** (July 2021); everything below is relative to it.

### Upgrading

- **The license is MIT** (it was LGPL-3.0-only). The cron parser, modeled on the Spring Framework's, keeps its Apache 2.0
  notice (`LICENSE-APACHE-2.0.txt`).
- **RabbitMQ 4.4 or later is required.** Scheduled jobs, retries and periodic runs use the quorum queues' delayed delivery
  (`x-opt-delivery-time`), new in 4.4. MassiveJobs refuses to connect to an older server.
- **Start with empty queues.** 1.0 declares quorum queues, and drops the scheduled, error and stats queues. RabbitMQ refuses
  to redeclare an existing classic queue as a quorum queue, so drain and delete the 0.4x queues (or use a new `NamePrefix`
  or virtual host). Messages of 0.4x aren't migrated.
- **Periodic jobs are defined in code**, with `[PeriodicJob]` on the job class (see below), instead of published at runtime.
- **Register your jobs.** Only registered jobs can be published and run: `WithJob<MyJob>("my-job")` or
  `WithJobsFromAssembly(assembly)`, in every app that publishes or runs them (see below).
- **Jobs are found at compile time.** MassiveJobs.Core brings a source generator that lists each project's job classes and
  writes the code that calls `Perform`; nothing is found by reflection at runtime. A project that registers jobs needs a
  C# compiler from the .NET 8 SDK or Visual Studio 2022 17.8 on. Private nested job classes must become internal (the
  generator warns, MJ0005). Under trimming or Native AOT, list the jobs' argument types in a `JsonSerializerContext` and
  set `MassiveJobsOptions.JsonTypeInfoResolver`.
- **Two packages, one way to configure.** `MassiveJobs.Core.Hosting` and `MassiveJobs.RabbitMqBroker.Hosting` are gone:
  remove them and use `MassiveJobs.Core` and `MassiveJobs.RabbitMqBroker`. Every app configures MassiveJobs the same way:

  ```csharp
  services.AddMassiveJobs(o => o.NamePrefix = "shop.")
      .WithJobsFromAssemblyOf<SendEmailJob>()
      .UseRabbitMq(o => o.ConnectionString = "amqps://user:password@rabbit.example.com/shop");
  ```

  A host starts and stops MassiveJobs with it. Without a host, start it once the service provider is built:
  `await MassiveJobsMediator.Initialize(provider).StartAsync()`, and stop it with `StopAsync`.

### Breaking changes

- **`Job<…>` no longer derives from `JobAsync<…>`.** Both derive from `JobBase<…>`, which has the static `Publish` and
  `PublishAsync` methods, so `MyJob.PublishAsync(…)` works as before. A sync job no longer inherits an async
  `Perform(args, cancellationToken)` (overriding it bypassed the job's own `Perform`), and a `Job<…>` is no longer a
  `JobAsync<…>`. Sync jobs now run on the thread pool, like sync plain classes, so their explicit timeouts are enforced:
  that costs about 0.7 KB more per job, and on RabbitMQ about 15% more CPU per no-op job at the same throughput.
- **A timeout must be positive.** Publishing a job with a timeout of 0 or less (`Timeout.Infinite` included) throws
  `ArgumentOutOfRangeException`; leave it null for the default.

Since 0.45.1, from the 2023 refactor (previously unreleased):

- MassiveJobs' own DI and logging abstractions were replaced by `Microsoft.Extensions.DependencyInjection` and
  `Microsoft.Extensions.Logging`.
- The `MassiveJobs.Logging.Log4Net`, `.NLog` and `.Serilog` packages were removed: plug your logger into
  `Microsoft.Extensions.Logging` instead.
- The SQL Server broker (`MassiveJobs.SqlServerBroker`) was removed.

In 1.0:

- **Target frameworks:** `net11.0`, `net10.0`, `netstandard2.0` (which covers .NET Framework 4.6.2+ and .NET 8/9).
- **Settings are options.** `MassiveJobsSettings` is now `MassiveJobsOptions`, and `RabbitMqSettings` is now
  `RabbitMqOptions`, like other .NET libraries' `IOptions<T>` classes. Removed members below keep their old type name.
- **Configuration.** `services.AddMassiveJobs(Action<MassiveJobsOptions>)` (in `Microsoft.Extensions.DependencyInjection`,
  in Core) returns a `MassiveJobsBuilder` (`WithJob`, `WithJobsFromAssembly`, `WithJobsFromAssemblyOf<T>`,
  `UseInMemoryBroker`); the RabbitMQ package adds `UseRabbitMq(Action<RabbitMqOptions>)`. Both are options
  (`IOptions<MassiveJobsOptions>`, `IOptions<RabbitMqOptions>`), bindable from configuration
  (`services.AddOptions<MassiveJobsOptions>().BindConfiguration("MassiveJobs")`), and validated when MassiveJobs starts:
  invalid options, a bad job registration or a missing broker stop the host from starting (or make
  `MassiveJobsMediator.Initialize` throw). `AddMassiveJobs` can be called more than once; the configure actions add up.
  Removed: `JobsBuilder` (`Configure`, `WithDefaultImplementations`, `Build`, `DisposeJobs`: use `AddMassiveJobs`,
  `MassiveJobsMediator.Initialize` and `MassiveJobsMediator.Deinitialize`), `WithInMemoryBroker`, `WithRabbitMqBroker`,
  the `MassiveJobs.Core.Hosting` package (`MassiveJobsHostingBuilder`, `MassiveJobsHostingOptions` with `OnInitAction`,
  `MassiveJobsBackgroundService`, now an internal hosted service) and `MassiveJobs.RabbitMqBroker.Hosting`
  (`UseRabbitMqBroker`). `MassiveJobsOptions.NamePrefix` is settable (the constructor parameter is gone), the queue names
  follow it, and `StartWorkers` (from the hosting options) moved there. Core depends on
  `Microsoft.Extensions.Hosting.Abstractions` and `Microsoft.Extensions.Options` (both in-box on .NET 11).
- **RabbitMQ connection (M8).** `RabbitMqOptions.ConnectionString` takes an AMQP URI
  (`amqp://user:password@host:port/vhost`, `amqps://` for TLS) instead of the connection properties; setting both fails
  validation. The properties default to null (`HostNames` localhost, `VirtualHost` `/`, `Username`/`Password` guest, which
  RabbitMQ accepts only from localhost).
- **RabbitMQ.Client 7, RabbitMQ 4.4, quorum queues.** `ModelPool`, `ModelPoolEntry` and `ConnectionExtensions` were removed;
  `RabbitMqMessageBroker` was rewritten. `RabbitMqSettings.PrefetchCount` was removed: the prefetch count is
  `MassiveJobsOptions.BatchSize`.
- **No scheduled or error queues.** A scheduled job or a retry waits, delayed by the broker, in the immediate or long-running
  queue it runs from. Removed: `MassiveJobsSettings.ScheduledWorkersCount`, `ScheduledQueueNameTemplate`, `ErrorQueueName`,
  `StatsQueueName` and the four `*WorkersBatchSize` settings.
- **Periodic jobs** are defined with attributes on the job class, like XactJobs:
  `[PeriodicJob("id", "0 0 3 * * ?", TimeZone = "Europe/Sarajevo")]` (cron with seconds, UTC by default) or
  `[PeriodicJob("id", 30)]` (every 30 s, aligned to whole intervals), with optional `Config` (passed to the job's string
  argument) and `TimeoutMs`. A class can have several. They're defined in every app that registers the class. Removed:
  `PublishPeriodic`, `PublishPeriodicAsync`, `CancelPeriodic`, `CancelPeriodicAsync` (static and extension methods), and
  periodic end times. To stop a periodic job, remove its attribute; to change it, change the attribute (the old version's
  runs are dropped). Every app that defines periodic jobs must
  define the same ones. Runs go to one queue, `{prefix}massivejobs.periodic`, consumed by one app at a time among those that
  define periodic jobs. Removed: `MassiveJobsSettings.PeriodicWorkersCount`, `PeriodicQueueNameTemplate` (now
  `PeriodicQueueName`) and `JobInfo.GetGroupKeyHashCode`.
- **Job registry (H5).** A message names its job by a registered tag instead of .NET type names, and workers run only
  registered jobs. Register jobs with `WithJob<TJob>(tag)`, `WithJob<TJob, TArgs>(tag)`, `WithJobsFromAssembly(assembly)`
  or `WithJobsFromAssemblyOf<T>()` on the builder `AddMassiveJobs` returns; the tag is the argument, else `[JobTag("...")]`,
  else the class's full name. Publishing an unregistered job throws; a duplicate tag fails at startup. Removed:
  `IJobTypeProvider`, `DefaultTypeProvider`, `CustomTypeProvider`. `IJobSerializer` is now `Serialize(JobInfo)` and
  `Deserialize(data, jobType, argsType)`; `DefaultJobPublisher` takes a `JobRegistry` instead of an `IJobTypeProvider`.
- **Wire format:** the message type (AMQP `type`) is the job's tag, not the arguments' type name; the envelope no longer has
  `J` (the job type name). `PeriodicRunInfo` is `RunTimeUtc, Version, IntervalSeconds, CronExpression, TimeZoneId`
  (`NextRunTime`, `RepeatSeconds`, `CronExp`, `TzId`, `EndAtUtc` and `LastRunTimeUtc` removed or renamed).
- **Async transport contracts.** `IMessagePublisher` (`PublishAsync`, with `RawMessage.DeliverAtUtc` for delayed delivery),
  `IMessageConsumer` (`ConnectAsync`, `CreateReceiverAsync`) and `IMessageReceiver` (`ChannelReader<RawMessage> Messages`,
  `AckAsync(tag, multiple)`, `RejectAsync`, `IAsyncDisposable`) replace the sync ones. `IMessageConsumer.Disconnected` is gone: each worker recovers
  its own receiver.
- **Broker transactions removed:** `IBrokerTransaction`, `IMessageReceiver.BeginTransaction` and the job `UseTransaction`
  property. They only existed for the SQL Server broker.
- **`IJobPublisher`** gained `PublishAsync` and a `TimeProvider` property (the clock relative run times and retries are
  measured with). Custom implementations must add both.
- **Time comes from `TimeProvider`.** The library reads the clock and waits only through the `TimeProvider` in DI
  (`TimeProvider.System` unless the app registers one). `RetryTimeGenerator.GetNextRetryTime` takes the time to count
  from. `JobInfo.For(args, TimeSpan runIn, …)` was removed: use the `DateTime runAtUtc` overload, or the publisher's
  `runIn` extension methods (they use the publisher's clock). `InMemoryMessages` takes an optional `TimeProvider`.
  RabbitMQ delivers delayed messages by its own clock.
- **Retries and the long-running threshold are options (M5).** `DefaultJobPublisher.MaxRetries` and
  `LongRunningThresholdMs` were removed: use `MassiveJobsOptions.MaxRetries` (25) and `LongRunningThreshold` (10 s).
  `MaxRetries` now counts retries: a job runs at most `MaxRetries + 1` times (with 25 it used to run 25 times, 24 retries).
- **Brokers implement `IQueueBrowser`** (count, browse, purge a queue), for `IFailedJobs`; a custom broker must register one.
  The RabbitMQ failed queue is declared with `x-delivery-limit = -1`: delete an existing failed queue of a 1.0 pre-release.
- **Sealed and internal types.** Classes not designed for inheritance are sealed: `MassiveJobsMediator` (its protected
  members and public constructor are gone: use `Initialize`), `DefaultJobRunner`, `DefaultSerializer`, `JobInfo`,
  `PeriodicRunInfo`, `RawMessage`, `ReceiverOptions`, `ReceiverLostException`, `VoidArgs`, `MassiveJobsOptions`,
  `RabbitMqOptions`, the in-memory broker classes and the RabbitMQ consumer, publisher and browser. Only the RabbitMQ
  package's own classes can derive from `RabbitMqMessageBroker`. Internal now: `ReflectionUtilities`
  (`ReflectionCache`, `JobReflectionInfo`, `PerformMethodType`), `ExceptionExtensions`, `SafeDisposingExtensions`.
  Still open for inheritance: `DefaultJobPublisher` (routing), the job base classes.
- **Nullable annotations.** Both packages are annotated for nullable reference types; apps with nullable enabled may get
  new warnings where they pass or read null. Null where it's allowed: `JobInfo.Args`, `Err`, `GroupKey`,
  `PeriodicRunInfo`; `RawMessage.TypeTag` (a message from another publisher may have none); `FailedJob`'s `JobTag`, `Job`,
  `ReadError`, `Error` and `OriginalQueue`; the `RabbitMqOptions` strings; the optional parameters. Header dictionaries
  are `IDictionary<string, object?>` (`RawMessage.Headers`, itself nullable) and `IReadOnlyDictionary<string, object?>`
  (`FailedJob.Headers`). `RawMessage.Body` defaults to an empty array.
- **`IJobRunner`** is now `Task RunJobAsync(JobInfo, IServiceScope, CancellationToken)`. It runs the job and throws on failure;
  rescheduling and acknowledging moved to the workers.
- **`IWorkerCoordinator`** gained `StartAsync`/`StopAsync`. The workers (`Worker`, `WorkerImmediate`, `WorkerScheduled`,
  `BatchProcessor`), `IWorker`, `WorkerCoordinator` and `WorkerType` are internal now.
- **`MassiveJobsMediator.Initialize`** replaces an existing instance instead of ignoring the call, and returns the new instance.
- **`MassiveJobsBackgroundService`** is a plain `IHostedService`: it starts the workers in `StartAsync` and stops them
  in `StopAsync`, instead of polling every 10 s.
- **Stopping is graceful.** `IWorkerCoordinator.StopAsync` (and `StopJobWorkers`, the host's stop) no longer cancels running
  jobs at once: the workers take no new jobs, and the running ones get `MassiveJobsOptions.ShutdownTimeout` (20 s) to
  finish, or until the token passed to `StopAsync` is cancelled (the host's shutdown timeout). Then they're cancelled,
  and the workers wait at most 5 s more. A job cancelled by the shutdown doesn't count as failed, whatever it throws: its
  message is redelivered and no retry is counted. Disposing the coordinator or the mediator
  (`MassiveJobsMediator.Deinitialize`) still cancels running jobs at once.
- **Default queues and parallelism.** `ImmediateWorkersCount` is 4 (was 2), `LongRunningWorkersCount` 2 (was 1),
  `MaxDegreeOfParallelismPerWorker` 1 (was 2): an app runs one job per queue, 4 immediate and 2 long-running jobs at once
  (was 4 and 2). On RabbitMQ more queues drain a backlog faster: about 95,000 no-op jobs/s against 72,000 with the old
  defaults. Apps that share jobs must use the same queue counts, so an app that sets a count explicitly needs the
  same value in every app it shares jobs with.
  Apps with jobs that mostly wait (HTTP, database) may want a higher `MaxDegreeOfParallelismPerWorker`.
- **Job construction** uses `ActivatorUtilities`: the constructor is chosen deterministically and every parameter is
  resolved from the job's scope (an `IJobPublisher` parameter gets the scoped publisher, as before).
- **Source generator instead of reflection.** The jobs `WithJobsFromAssembly` registers, and the code that calls a
  plain class's `Perform`, are generated when the project compiles (the analyzer `MassiveJobs.Core.Generators.dll` in the
  MassiveJobs.Core package; C# 7.3 output, so .NET Framework projects work too). The assembly scan and the reflection
  path are gone:
  - `WithJobsFromAssembly` throws for an assembly the generator didn't run for (one that doesn't reference
    MassiveJobs.Core), and skips private and protected nested job classes (warning MJ0005).
  - A plain class (not derived from `Job`/`JobAsync`) runs only if the generator saw it passed to `WithJob<T>()` (or to a
    type parameter marked `[JobTypeArgument]`). What can't be a job is a compile error: no public `Perform` (MJ0001),
    `Perform` methods for several argument types without `WithJob<TJob, TArgs>` (MJ0002), no `Perform` for the given
    arguments (MJ0003), a job type that is an unmarked type parameter (MJ0004), a private job class (MJ0006). A marked
    type parameter that calls could leave to inference is a warning (MJ0007): the generator only sees calls that name it.
  - `BaseSerializer` was removed: implement `IJobSerializer`. `DefaultSerializer` writes the envelope itself (the bytes
    are unchanged) and takes an optional `IJsonTypeInfoResolver` for the arguments.
  - `DefaultJobRunner`'s constructor takes the `JobRegistry`.
  - `ReflectionUtilities` (internal since this release) was deleted.

### Fixed

- **Any loaded type with a `Perform` method could be run by a message naming it (H5, security).** Only registered jobs run.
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
- **A job with an explicit timeout was disposed while still running when the workers stopped**, and its message was
  released before it ended. The workers now wait for it like for any other job.
- **The failed queue had no tooling (M6).** `IFailedJobs` peeks at it, requeues and purges it.
- **A job that ran out of retries reached the failed queue only at its next retry time** (days later for the last retries),
  as a delayed message. It goes there at once now.
- **An explicit timeout wasn't enforced for sync jobs derived from `Job<…>`**: they ran inline, so a hung one blocked its
  queue. They run on the thread pool now.
- **A timeout near `int.MaxValue` made every attempt fail** (the grace period overflowed).
- **A local `DateTime` passed as the run time was read as UTC**, so the job ran hours early or late. It's converted now;
  a `DateTime` without a kind (`Unspecified`) is taken as UTC.
- **An abandoned job's services were disposed while it still ran**: its DI scope is disposed once the job ends.
- **Job timeouts weren't enforced (H2).** A job published with an explicit timeout that ignores cancellation is abandoned
  after the timeout (plus 1 s grace) and retried. Jobs without an explicit timeout keep the cooperative 5 s token.
- **`JobBatch` threw on nesting and didn't flow across `await` (H3).** Nested batches join the outer batch; `JobBatch.DoAsync` added.
- **The static API kept the first host's services**, possibly already disposed (H4).
- **Hosted services couldn't use the static API in their `StartAsync` or `StopAsync`** if they started before MassiveJobs
  or stopped after it (registered before `AddMassiveJobs`). The host sets it up before any hosted service starts and clears
  it after all have stopped (`IHostedLifecycleService`; a host older than 8.0 still does it in `StartAsync` and `StopAsync`).
  If the host's start fails, disposing it clears the static API.
- **Jobs implementing `IDisposable`/`IAsyncDisposable` were never disposed (M1).**
- **Periodic jobs with `PeriodicWorkersCount = 0` threw `DivideByZeroException`, and some group keys threw `OverflowException` (M4).**
  Fixed by removal: there is one periodic queue.
- **`SimpleBinarySerializer` silently dropped `bool` (and other unsupported) properties and the error text (M9).** Fixed by removal.
- **A job published after its `JobBatch` ended was lost**: a task started inside the batch, which inherits it, added the
  job to a batch already published. It's published directly now.
- **Cron schedules in a time zone skipped the local times that daylight saving time skips**: a job at 02:30 didn't run
  on the day the clocks went forward. Like Hangfire and Quartz.NET 4 now: those times run once, at the end of the gap; a
  time that occurs twice runs the first time, and both times for an expression with an interval in its seconds, minutes
  or hours (a range in a list now counts as one). The fix XactJobs made to the same code.
- **Cron run times kept the sub-millisecond ticks of the clock reading they were computed from**, so apps could compute
  slightly different times for the same periodic run. They're whole seconds now (the fix XactJobs made to the same code).
- **Cron day and month names failed to parse in some cultures** (in Turkish, `fri` didn't match `FRI`).
- **A `MaxDegreeOfParallelismPerWorker` above 65,535 wrapped the prefetch count** (70,000 held 4,464 messages). The
  options validator refuses it now.
- **The in-memory receiver hung on dispose if never started (L3).** `UseInMemoryBroker` was duplicated in Core and Core.Hosting
  (L4); there's one now, on `MassiveJobsBuilder`.

### Added

- Async publishing everywhere: `IJobPublisher.PublishAsync`, `PublishAsync` extension methods, `JobBatch.DoAsync`, and
  static `PublishAsync` methods on jobs derived from `Job`/`JobAsync` (`await SendInvoice.PublishAsync(orderId)`), beside
  the blocking static `Publish`. The async methods take a cancellation token positionally, `PublishAsync(args, ct)`, or
  after a timeout, `PublishAsync(args, timeoutMs, ct)`. Inside a `JobBatch` the static methods use the batch's publisher,
  so a batch given a publisher works without the static instance. The static `Publish(TimeSpan)` and `Publish(DateTime)` of jobs without arguments no longer
  need a timeout argument.
- `MassiveJobsOptions.BatchSize`: how many jobs an immediate worker holds (default 250). Finished jobs are acknowledged
  together, half a batch at a time; on RabbitMQ that drains a backlog about a third faster at the same prefetch.
- Periodic jobs in code: `PeriodicJobAttribute`, `MassiveJobsOptions.PeriodicSeedInterval`.
- `MassiveJobsOptions.ShutdownTimeout`: how long running jobs get to finish when the workers stop (default 20 s).
- `IFailedJobs` (inject it): `CountAsync`, `PeekAsync(maxCount)`, `RequeueAsync(filter)`, `PurgeAsync(filter)` over the failed
  queue. A requeued job starts over (runs now, fresh retry count; a periodic run runs once as an ordinary job); a message the
  app can't read goes back unchanged to the queue it came from. `FailedJob` has the job, the error and the original queue.
- `MassiveJobsOptions.MaxRetries` and `LongRunningThreshold`.
- Traces and metrics, on the activity source and meter `MassiveJobs` (`MassiveJobsTelemetry.ActivitySourceName`,
  `MeterName`), for OpenTelemetry: an activity per run of a job, linked to the trace that published it (a `traceparent`
  message header); counters and histograms of runs by outcome, their duration, running and published jobs, unknown tags,
  unreadable messages and periodic runs. Nothing is recorded while nothing listens.
  Linking a run to its publisher needs W3C activity ids: the .NET default, and what OpenTelemetry sets. On .NET
  Framework without OpenTelemetry, set `Activity.DefaultIdFormat = ActivityIdFormat.W3C` (and `ForceDefaultIdFormat`).
- `MassiveJobsHealthCheck`: `services.AddHealthChecks().AddCheck<MassiveJobsHealthCheck>("massivejobs")`. Degraded while a
  worker reconnects to the broker, unhealthy after a minute without consuming. Core depends on
  `Microsoft.Extensions.Diagnostics.HealthChecks.Abstractions`.
- Log messages have stable event ids (Core 1–34, RabbitMQ 1001–1012), source-generated (L1: no string interpolation left).
- Messages delivered too many times without being settled (a job that crashes the process) go to the failed queue.
- `RawMessage.Headers`, `RawMessage.DeliverAtUtc`.
- `JobRegistry`, `JobRegistration`, `JobTagAttribute`.
- Trimming and Native AOT: both libraries are `IsAotCompatible` on .NET and free of trim and AOT warnings. Job arguments
  can be serialized with source-generated metadata: `MassiveJobsOptions.JsonTypeInfoResolver = MyJsonContext.Default`.
  At start MassiveJobs checks that every registered job's arguments have metadata. Strings and other primitives need none.
- `JobTypeArgumentAttribute` and `JobArgsTypeArgumentAttribute`, for an app's own generic methods that register jobs.
- The RabbitMQ connection's name is `MassiveJobs.NET/{entry assembly name}` (it was the file name, empty in single-file apps).
- `TimeProvider` support: register a `FakeTimeProvider` (Microsoft.Extensions.TimeProvider.Testing) to test scheduled
  jobs, retries, periodic jobs and timeouts without waiting, on the in-memory broker. netstandard2.0 gets it from
  `Microsoft.Bcl.TimeProvider`.
- Rolling deploys with new jobs: a worker that receives a job tag it doesn't know delays the message (5 s, growing to
  1 min) for an app that knows it, and moves it to the failed queue after `MassiveJobsOptions.UnknownJobTimeout`
  (default 30 min). A periodic run with an unknown tag is dropped, like a run of an undefined periodic job.
