# AGENTS.md

Guidance for coding agents (and humans) working in this repository.

> **Status:** legacy codebase being revived. The last functional change was April 2023
> (`637439a`, "Major refactor - using Microsoft.Extensions.DependencyInjection and Logging").
> Phase 0 (tooling) is done. The modernization roadmap lives in [`docs/MODERNIZATION_PLAN.md`](docs/MODERNIZATION_PLAN.md).
> When a plan phase changes something described here (TFMs, commands, architecture), update this file in the same change.

## What this is

MassiveJobs is a background-job library for .NET. Jobs are published as messages to a broker
and executed by in-process workers. Supported brokers:

- **In-memory** (`MassiveJobs.Core.Memory`): single process only, used by tests.
- **RabbitMQ** (`MassiveJobs.RabbitMqBroker`): distributed, many publishers and workers on many machines.

A SQL Server broker existed but was **deleted** in `637439a`. Its last version is in git history
(`git show ff212e9 --stat`) if it is ever revived.

Job kinds: immediate, long-running (timeout >= 10 s), scheduled (run at/in), periodic (repeat seconds or cron + time zone),
plus automatic retries with Sidekiq-style backoff (25 retries max, then the "failed" queue).

## Repository layout

| Path | What it is |
|---|---|
| `MassiveJobs.Core/` | Core package: job API (`Job<TJob,TArgs>`, `JobAsync<…>`, `JobBatch`), publisher, workers, serializers, cron, in-memory broker |
| `MassiveJobs.Core/Cron/` | Self-contained cron parser (`CronSequenceGenerator`, Spring-style 6-field with seconds) |
| `MassiveJobs.Core/Serialization/` | `IJobSerializer` implementations: `DefaultSerializer` (System.Text.Json), `SimpleBinarySerializer` (custom binary); type providers |
| `MassiveJobs.Core/Memory/` | In-memory broker (`InMemoryMessages`, publisher/consumer/receiver) |
| `MassiveJobs.Core/ReflectionUtilities/` | Cached reflection for job constructors and `Perform` methods |
| `MassiveJobs.Core.Hosting/` | `AddMassiveJobs()` + `MassiveJobsBackgroundService` for Generic Host / ASP.NET Core |
| `MassiveJobs.RabbitMqBroker/` | RabbitMQ transport (RabbitMQ.Client 6.x, sync `IModel` API) |
| `MassiveJobs.RabbitMqBroker.Hosting/` | `UseRabbitMqBroker()` for the hosting builder |
| `MassiveJobs.Core.Tests/` | MSTest unit tests (cron, binary serializer, in-memory end-to-end) |
| `MassiveJobs.RabbitMqBroker.Tests/` | MSTest **integration** tests, need a live RabbitMQ with vhost `massivejobs.tests` |
| `Examples/` | Separate solution. **Stale**: uses the pre-2023 API and NuGet 0.44.2 packages, does not compile against current source. Opted out of the root `Directory.*.props` |
| `MassiveJobs.slnx` | The solution (XML `.slnx` format; needs SDK 9.0.200+, VS 2022 17.13+ or current Rider) |
| `Directory.Build.props` | Shared build settings and **all package metadata** (version, authors, license, icon, SourceLink, symbols) |
| `Directory.Packages.props` | Central Package Management: **every package version lives here**, csproj files use `<PackageReference Include="…" />` with no version |
| `global.json` | SDK 10.0.100, `rollForward: latestMajor` (SDK 11 also works) |
| `icon.png` | Single package icon, packed into every library by `Directory.Build.props` |
| `.github/workflows/ci.yml` | CI: build + unit tests + pack (blocking); RabbitMQ integration tests against a service container (non-blocking, flaky) |

## Build and test

Installed SDKs on the dev box: 10.0.x and 11.0.x. Runtimes: 8, 9, 10, 11. No .NET 6/7 runtime.

```bash
dotnet build MassiveJobs.slnx                     # only NU1903 warnings (System.Text.Json 7.0.2, fixed in Phase 1)
dotnet test MassiveJobs.Core.Tests                # test projects target net6.0 with RollForward=Major
dotnet pack MassiveJobs.slnx -c Release -o artifacts

# Same as CI: warnings become errors (except NU1903) and ContinuousIntegrationBuild is on
CI=true dotnet build MassiveJobs.slnx -c Release

# RabbitMQ integration tests (optional, need Docker)
docker run --rm -d --name mj-rabbit -p 5672:5672 -e RABBITMQ_DEFAULT_VHOST=massivejobs.tests rabbitmq:4-management
dotnet test MassiveJobs.RabbitMqBroker.Tests
docker stop mj-rabbit
```

Baseline (2026-12-01): build succeeds, `MassiveJobs.Core.Tests` 41/41 pass in about 45 s, and
`MassiveJobs.RabbitMqBroker.Tests` 4/4 pass *most* runs (timing-dependent, so expect occasional failures).
The tests are slow because they use real time and `Thread.Sleep`. Don't add more sleep-based tests.

Adding a dependency: add a `<PackageVersion>` to `Directory.Packages.props`, then a version-less
`<PackageReference>` to the project. Don't put package metadata (`Version`, `Authors`, `RepositoryUrl`, …) in csproj
files; only `Description` and `TargetFrameworks` belong there.

## Architecture (current, sync, thread-based)

Publish path:

```
Job<T,A>.Publish(args)            static, goes through MassiveJobsMediator.DefaultInstance (global static)
  -> IJobPublisher (DefaultJobPublisher, scoped)
       routing: HasErrors -> error/failed queue; PeriodicRunInfo -> periodic[hash(GroupKey) % n];
                RunAtUtc > now -> scheduled[round robin]; TimeoutMs >= 10000 -> long-running; else immediate
  -> IJobSerializer + IJobTypeProvider -> RawMessage { TypeTag = args type tag, Body }
  -> IMessagePublisher (singleton, broker-specific)
```

Consume path:

```
WorkerCoordinator (singleton): creates workers, restarts all of them with backoff (1..120 s) on any worker error or broker disconnect
  Worker : BatchProcessor<RawMessage>   (one dedicated Thread each)
    WorkerImmediate: immediate + long-running queues, Parallel.ForEach(MaxDegreeOfParallelismPerWorker), ack whole batch at end
    WorkerScheduled: scheduled, periodic and error queues; holds messages UNACKED in memory until due,
                     then republishes them as immediate jobs and acks; second thread polls every 250 ms
  -> IJobRunner (DefaultJobRunner): builds the job via reflection (ctor(IJobPublisher) | ctor() | first public ctor resolved from DI),
     calls Perform, blocks on returned Task, on exception -> RescheduleJob (retry) and ack
```

Key types: `IMessagePublisher`, `IMessageConsumer`, `IMessageReceiver`, `IBrokerTransaction` (`IMessageBroker.cs`),
`IJobPublisher`, `IJobRunner`, `IJobSerializer`, `IJobTypeProvider`, `IWorkerCoordinator`, `MassiveJobsSettings`.

Queue names come from `MassiveJobsSettings` templates (`{prefix}massivejobs.immediate.00`, …). RabbitMQ uses one
direct exchange `{prefix}massivejobs.direct` with routing key = queue name. Periodic queues use single-active-consumer
so only one process holds the periodic jobs.

## Rules for changes

1. **Wire compatibility is a hard constraint.** Messages already sitting in users' queues were produced by 0.4x.
   Don't change the JSON envelope property names (`J, A, At, R, E, T, G, P`), the `PeriodicRunInfo` property names,
   the `SimpleBinarySerializer` byte layout, the type-tag format (`FullName, AssemblyName`), or queue and exchange names
   without a versioned migration path and a golden-bytes test proving old messages still deserialize.
2. **Public API is shipped on NuGet.** Treat every `public`/`protected` member as API. Breaking changes are allowed only
   where the plan says so, and they must be listed in the changelog. Note the existing typo `WorkerType.Immedate` is public.
3. **Tests first for bug fixes.** Reproduce with a failing test (use the in-memory broker where possible), then fix.
4. **No new `Thread.Sleep`-based timing in tests or library code.** Prefer `TimeProvider` (see plan Phase 4).
5. **Don't add sync-over-async.** The existing `GetAwaiter().GetResult()` / `Task.WaitAll` spots are known debt (see plan).
6. **Logging:** use message templates (`LogError(ex, "Failed running job {JobType}", …)`), not string interpolation.
7. **Keep dependencies minimal.** Core must only depend on `Microsoft.Extensions.*.Abstractions` (+ polyfills for .NET Framework).
8. Don't commit generated `bin/`/`obj/`/`artifacts/` output, and don't bump `VersionPrefix` or publish to NuGet unless asked.
   The last published version is 0.45.1 (July 2021). `master` contains unreleased breaking changes since then.
9. License is **LGPL-3.0-only**. Don't paste in code under incompatible licenses.

## Known hazards (read before touching these areas)

Details and fixes are in the plan, section "Defects found". Short version:

- `WorkerScheduled` relies on holding broker messages unacked for as long as the job is scheduled. Modern RabbitMQ
  (`consumer_timeout`, 30 min by default) closes such channels, and the receiver doesn't watch channel shutdown, so workers silently stop.
- A single undeserializable or unknown-type message makes **all** workers restart in a loop (poison message).
- `ModelPool` puts closed RabbitMQ channels back into the pool, so publishing can fail permanently until restart.
- `MassiveJobsMediator` is a process-wide static. Multiple hosts in one process (tests, `WebApplicationFactory`) share the first one.
- `JobBatch` uses `ThreadLocal`: nested `JobBatch.Do` throws `NullReferenceException`, and batches don't flow across `await`.
- Job timeouts are cooperative only. Sync `Job<T>.Perform` is never interrupted.
- `DefaultTypeProvider` resolves arbitrary CLR types named in messages (`Type.GetType`). Anyone who can publish to the broker
  can invoke any loaded type with a matching `Perform` method.
