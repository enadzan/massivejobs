---
name: massivejobs
description: Write .NET background jobs with MassiveJobs 1.x on RabbitMQ or Redis. Covers job classes, registration, publishing, scheduled and periodic jobs, retries, the failed queue, continuations and tests. Use it when code references the MassiveJobs packages, or when the user wants background jobs with MassiveJobs.
---

# MassiveJobs

MassiveJobs is a .NET background-job library. An app publishes a job as a message to a broker, RabbitMQ 4.4+ or
Redis 8.8+. Workers in every app that runs workers take jobs from the shared queues. This skill is for MassiveJobs
1.x (1.4 at the time of writing).

**Don't use the 0.4x API.** Older code and older training data use it, and none of it exists any more:
`JobsBuilder.Configure()`, `MassiveJobsSettings`, `RabbitMqSettings`, `UseRabbitMqBroker`, `PublishPeriodic`,
`CancelPeriodic`, `JobsBuilder.DisposeJobs()`, and the packages `MassiveJobs.*.Hosting`, `MassiveJobs.Logging.*` and
`MassiveJobs.SqlServerBroker`. If the project still uses them, read the
[upgrading page](https://massivejobs.net/docs/upgrading/) before changing anything.

For anything this skill doesn't cover, read the full docs as markdown: https://massivejobs.net/llms-full.txt

## Setup

Packages: `MassiveJobs.RabbitMqBroker` or `MassiveJobs.RedisBroker`. Either one brings `MassiveJobs.Core`.

```csharp
builder.Services.AddMassiveJobs()
    .WithJobsFromAssemblyOf<Program>()
    .UseRabbitMq(o => o.ConnectionString = builder.Configuration.GetConnectionString("RabbitMq"));
    // or: .UseRedis(o => o.ConnectionString = builder.Configuration.GetConnectionString("Redis"));
```

- Namespaces: the job API is in `MassiveJobs.Core`. `AddMassiveJobs`, `UseRabbitMq` and `UseRedis` are
  in `Microsoft.Extensions.DependencyInjection`. The options are in
  `MassiveJobs.RabbitMqBroker` and `MassiveJobs.RedisBroker`.
- The host starts and stops the workers. Without a host, call `await MassiveJobsMediator.Initialize(provider).StartAsync()`
  once the provider is built. At the end, call `StopAsync()` and then `MassiveJobsMediator.Deinitialize()`.
- An app that only publishes uses `AddMassiveJobs(o => o.StartWorkers = false)`. It must still register the jobs.
- Options are standard .NET options: `MassiveJobsOptions`, `RabbitMqOptions` and `RedisOptions`. You can bind them with
  `services.AddOptions<MassiveJobsOptions>().BindConfiguration("MassiveJobs")`.
- These must be the same in every app that shares the queues: `NamePrefix`, `ImmediateWorkersCount` and
  `LongRunningWorkersCount`.

## Writing a job

Derive from a base class, where `TJob` is the class itself:

| Base class | Override |
|---|---|
| `JobAsync<TJob>` | `Task PerformAsync(CancellationToken cancellationToken)` |
| `JobAsync<TJob, TArgs>` | `Task PerformAsync(TArgs args, CancellationToken cancellationToken)` |
| `Job<TJob>` | `void Perform()` |
| `Job<TJob, TArgs>` | `void Perform(TArgs args)` |

```csharp
public class ResizeImage(IBlobStore blobs) : JobAsync<ResizeImage, ResizeArgs>
{
    public override async Task PerformAsync(ResizeArgs args, CancellationToken cancellationToken)
    {
        var image = await blobs.ReadAsync(args.Path, cancellationToken);
        await blobs.WriteAsync(args.Path + ".thumb", Thumbnail(image, args.Width), cancellationToken);
    }
}

public record ResizeArgs(string Path, int Width);
```

- Prefer `JobAsync`. Pass the token to everything you await. A sync `Job<…>` gets no token, so nothing can stop it early.
- The constructor's parameters come from a DI scope created for each run, so a scoped `DbContext` belongs to that run.
  The job is disposed after the run.
- A plain class also works: no base class, just a public `PerformAsync` or `Perform` taking `()`, `(CancellationToken)`,
  `(TArgs)` or `(TArgs, CancellationToken)`. Register it with `WithJob<T>()`. It has no static publish methods.
- Arguments are serialized with System.Text.Json, without type names. Pass ids, not entities. Keep arguments compatible
  across versions: during a rolling deployment, the old app can run a job the new one published.
- Job classes must be public or internal, never private nested. A source generator writes the code that calls them.
  When a class can't be a job, the build fails with an error from MJ0001 to MJ0008. The fix is in the message.

## Registering

Only registered jobs can be published or run.

```csharp
builder.Services.AddMassiveJobs()
    .WithJobsFromAssemblyOf<ResizeImage>()      // every Job/JobAsync class in that project
    .WithJob<RebuildSearchIndex>()              // a plain class
    .WithJob<LegacyImport>("import.legacy");    // with an explicit tag
```

- A message carries the job's **tag**. The tag is the one given to `WithJob`, else the class's `[JobTag("...")]`, else
  its full class name. Without an explicit tag, renaming or moving the class breaks the messages already queued.
  To make an existing job safe to rename, tag it with its **current** full name (`[JobTag("Shop.Jobs.ResizeImage")]`).
  Any other tag is a new tag: the messages already queued no longer match it.
- **Register the same jobs in every app whose workers share the queues**, continuations included. A worker that gets a
  tag it doesn't know delays the message. After 30 min (`UnknownJobTimeout`) the message goes to the failed queue.
  Deploy the apps that run a new job before, or together with, the apps that publish it.

## Publishing

`IJobPublisher` is scoped: inject it. Each call completes once the broker has confirmed.

```csharp
await publisher.PublishAsync<ResizeImage, ResizeArgs>(new ResizeArgs(path, 320));
await publisher.PublishAsync<RebuildSearchIndex>();                                  // no arguments
await publisher.PublishAsync<ResizeImage, ResizeArgs>(paths.Select(p => new ResizeArgs(p, 320))); // many
await publisher.PublishAsync<RemindCart, int>(cartId, TimeSpan.FromMinutes(15));    // in 15 minutes
await publisher.PublishAsync<SendNewsletter, int>(issueId, issue.SendAtUtc);        // at a UTC time
await publisher.PublishAsync<ExportReport, int>(reportId, jobTimeoutMs: 10 * 60_000); // long job
```

- Classes derived from `Job`/`JobAsync` also have static methods: `await ResizeImage.PublishAsync(args)`, with the same
  overloads. They go through a static instance set up by the host, which is one per process. Inject `IJobPublisher`
  where testability matters.
- To publish many jobs in one go, use `await JobBatch.DoAsync(async () => { ... })`. The static calls inside it only
  collect jobs, and the batch sends them all when it ends.
- Every method has a blocking `Publish` twin. Use it only where `await` is impossible.
- **A job that can take more than 5 s needs a timeout.** Without one, its token is cancelled after 5 s. If the job
  observes the cancellation (it passes the token on, as it should), that attempt fails and is retried. Publish with
  `jobTimeoutMs`, or set `TimeoutMs` on `[PeriodicJob]`. A job that runs past its timeout is abandoned a second later
  and retried. With a timeout of 10 s or more (`LongRunningThreshold`), the job also goes to the long-running queues,
  so it doesn't hold up short jobs.
- **A published job can't be cancelled.** To drop a scheduled job, make it check when it runs whether it's still wanted.
- **Publishing isn't part of your database transaction.** Publish last (a failed publish throws before the commit), and
  make the job check that its data exists. Or commit first and publish afterwards. If the job must exist exactly when
  the data does, use an outbox.
- Publishing to a full queue (`MaxQueueLength`, 50,000 by default) throws.

## Periodic jobs

Periodic jobs are defined with an attribute on the job class, not published. Of all the apps that define a periodic
job, only one runs each run.

```csharp
[PeriodicJob("cleanup.sessions", 300)]                                         // every 5 minutes, aligned to the epoch
[PeriodicJob("report.daily", "0 0 6 * * ?", TimeZone = "Europe/Sarajevo",
    TimeoutMs = 10 * 60_000)]                                                   // cron with seconds first: 6 fields
public class Housekeeping(IHousekeeper housekeeper) : JobAsync<Housekeeping>
{
    public override Task PerformAsync(CancellationToken cancellationToken) => housekeeper.RunAsync(cancellationToken);
}
```

- Cron has **six fields, seconds first**: `0 */15 * * * *` means every 15 minutes. Without `TimeZone`, it's UTC.
- `Config = "eu"` passes a string, so the job must take a string: `JobAsync<TJob, string>`. Use several attributes for
  several configs.
- To skip runs while the previous run's job is still running, use `DisableConcurrentExecution = true`. It needs a
  `TimeoutMs`. Also give such a job fewer retries (`[JobRetry(2, new[] { 30, 120 })]`), because runs are skipped while
  it waits for a retry.
- To stop a periodic job, remove its attribute. Changing the attribute makes it a new version: the old one's runs are
  dropped.
- **Every app that defines periodic jobs must define the same ones.** The app that reads the periodic queue drops runs
  of ids it doesn't know.
- A late run runs once. The runs missed meanwhile are skipped, not caught up.

## Failures and retries

- A job fails when it throws or runs past an explicit timeout. It's then retried with growing delays: 25 retries over
  about three weeks (`MaxRetries`), then it goes to the failed queue.
- `[JobRetry(3, new[] { 10, 60, 300 })]` on a job class sets its own retries and delays in seconds; the last delay
  repeats. `[JobRetry(0)]` sends a failure to the failed queue at once.
- **When a job can never succeed** (the record is gone), return instead of throwing, or it's retried for weeks.
- `IFailedJobs` (inject it) manages the failed queue: `CountAsync()`, `PeekAsync(max)`, `RequeueAsync(filter)` and
  `PurgeAsync(filter)`, where filter is a `Func<FailedJob, bool>`. A requeued job starts over with a fresh retry count
  and without its continuations: they ran, or were skipped, when it failed. Nothing else reads the failed queue.
- On Redis, `IFailedJobs` holds nothing while it reads, so two requeues at the same time publish the same jobs twice.
  Don't run them concurrently.

## Continuations

```csharp
var import = JobInfo.For<ImportFile, int>(fileId);
var rebuild = import.ContinueWith(JobInfo.For<RebuildReports>());                 // after the import succeeded (default)
rebuild.ContinueWith(JobInfo.For<SendReport>(), delay: TimeSpan.FromHours(1));   // an hour after the rebuild succeeded
import.ContinueWith(JobInfo.For<AlertOps, int>(fileId), JobContinuation.OnFailure);
import.ContinueWith(JobInfo.For<CleanUpUpload, int>(fileId), JobContinuation.OnFinish);
await publisher.PublishAsync(import);
```

- **`ContinueWith` returns the continuation, not the job it was called on.** So
  `a.ContinueWith(b).ContinueWith(c)` is a chain, where `c` continues `b`. To give one job several continuations, call
  `ContinueWith` on that job each time.

- A job has finished when it succeeded or went to the failed queue. A failed attempt that will be retried doesn't
  count.
- Add continuations before publishing. A continuation can't have its own run time; only the first job can.
- Periodic runs can't have continuations.

## Write jobs for at-least-once

Every job runs **at least once, sometimes twice**: after a crash, a shutdown the job ignored, a failover of the periodic
queue, or a retried publish. Make jobs idempotent: check whether the work is done, use unique keys, and pass
idempotency keys to external calls. There is **no order between jobs**. If one must run after another, publish it at
the end of the first, or use a continuation.

On shutdown, running jobs get `ShutdownTimeout` (20 s), then their token is cancelled. A cancellation by the shutdown
doesn't count as a failure. `ShutdownTimeout` plus 5 s must fit in the host's `HostOptions.ShutdownTimeout`.

## Testing

Use the in-memory broker and, for time, `FakeTimeProvider` (package `Microsoft.Extensions.TimeProvider.Testing`).
MassiveJobs reads the clock only through the `TimeProvider` in DI.

```csharp
var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero));
var services = new ServiceCollection();
services.AddLogging();
services.AddSingleton<TimeProvider>(time);
services.AddMassiveJobs().WithJobsFromAssemblyOf<RemindCart>().UseInMemoryBroker();

await using var provider = services.BuildServiceProvider();
var jobs = MassiveJobsMediator.Initialize(provider);   // also an IJobPublisher
await jobs.StartAsync();
try
{
    await jobs.PublishAsync<RemindCart, int>(7, TimeSpan.FromMinutes(15));
    time.Advance(TimeSpan.FromMinutes(15));            // only after the publish returned
    // wait for the job's effect in a loop with a timeout, never a fixed sleep
}
finally
{
    await jobs.StopAsync();
    MassiveJobsMediator.Deinitialize();
}
```

- `Initialize` sets a static instance, so tests that start MassiveJobs this way can't run in parallel.
- To test code that publishes with the static API without a broker, run it inside
  `JobBatch.DoAsync(() => code(), fakePublisher)`. The fake `IJobPublisher` gets the jobs as `JobInfo` (`JobType`,
  `Args`, `RunAtUtc`).
- To test a job's logic, construct it with fakes and call `PerformAsync`.

## Trimming and Native AOT

List the argument types in a `JsonSerializerContext` and pass it in with
`AddMassiveJobs(o => o.JsonTypeInfoResolver = JobsJsonContext.Default)`. Primitives and strings need nothing. Startup
fails with the names of argument types that have no metadata.
