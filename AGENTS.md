# AGENTS.md

Guidance for coding agents (and humans) working in this repository.

> **Status:** legacy codebase being revived. The last functional change was April 2023
> (`e77c2fc`, "Major refactor - using Microsoft.Extensions.DependencyInjection and Logging").
> Phases 0 (tooling) and 1 (target frameworks, dependencies) are done. Phase 2 was cut short after C3/H1; its other items
> moved into Phase 3 (async core, RabbitMQ.Client 7, scheduling redesign), which is in progress. The modernization roadmap lives in [`docs/MODERNIZATION_PLAN.md`](docs/MODERNIZATION_PLAN.md).
> When a plan phase changes something described here (TFMs, commands, architecture), update this file in the same change.

## What this is

MassiveJobs is a background-job library for .NET. Jobs are published as messages to a broker
and executed by in-process workers. Supported brokers:

- **In-memory** (`MassiveJobs.Core.Memory`): single process only, used by tests.
- **RabbitMQ** (`MassiveJobs.RabbitMqBroker`): distributed, many publishers and workers on many machines.

A SQL Server broker existed but was **deleted** in `e77c2fc`. Its last version is in git history
(`git show ff212e9 --stat`) if it is ever revived.

Job kinds: immediate, long-running (timeout >= 10 s), scheduled (run at/in), periodic (repeat seconds or cron + time zone),
plus automatic retries with Sidekiq-style backoff (25 retries max, then the "failed" queue).

## Target frameworks

| Projects | TFMs | Notes |
|---|---|---|
| Libraries | `net11.0;net10.0;netstandard2.0` | `netstandard2.0` serves .NET Framework 4.6.2+ and net8/net9 apps |
| Tests | `net11.0;net10.0`, plus `net481` on Windows | net481 runs the `netstandard2.0` asset on .NET Framework |

Both lists are defined once in `Directory.Build.props` (`LibraryTargetFrameworks`, `TestTargetFrameworks`).
Code that needs APIs missing from `netstandard2.0` must use `#if NET` or a polyfill package (added only when it's actually used).
Microsoft.Extensions.* packages use 10.0.x for `netstandard2.0`/`net10.0` and 11.0.x for `net11.0`.
On net11.0 the `*.Abstractions` packages and System.Text.Json are part of Microsoft.NETCore.App, so NuGet prunes them
and the net11.0 package groups list no Microsoft.Extensions dependencies. That's expected.

## Repository layout

| Path | What it is |
|---|---|
| `MassiveJobs.Core/` | Core package: job API (`Job<TJob,TArgs>`, `JobAsync<…>`, `JobBatch`), publisher, workers, serializers, cron, in-memory broker |
| `MassiveJobs.Core/Cron/` | Self-contained cron parser (`CronSequenceGenerator`, Spring-style 6-field with seconds) |
| `MassiveJobs.Core/Serialization/` | `IJobSerializer` implementation `DefaultSerializer` (System.Text.Json, the only wire format since 1.0); type providers |
| `MassiveJobs.Core/Memory/` | In-memory broker (`InMemoryMessages`, publisher/consumer/receiver) |
| `MassiveJobs.Core/ReflectionUtilities/` | Cached reflection for job constructors and `Perform` methods |
| `MassiveJobs.Core.Hosting/` | `AddMassiveJobs()` + `MassiveJobsBackgroundService` for Generic Host / ASP.NET Core |
| `MassiveJobs.RabbitMqBroker/` | RabbitMQ transport (RabbitMQ.Client 6.8.1, sync `IModel` API; 7.x is Phase 3) |
| `MassiveJobs.RabbitMqBroker.Hosting/` | `UseRabbitMqBroker()` for the hosting builder |
| `MassiveJobs.Core.Tests/` | MSTest 4 unit tests (cron, in-memory end-to-end, worker failure isolation). `WireFormat/` holds golden messages produced by published releases |
| `MassiveJobs.RabbitMqBroker.Tests/` | MSTest 4 **integration** tests, need a live RabbitMQ with vhost `massivejobs.tests`. TFMs run one after another (`TestTfmsInParallel=false`) because they share queues |
| `Examples/` | Separate solution. **Stale**: uses the pre-2023 API and NuGet 0.44.2 packages, does not compile against current source. Opted out of the root `Directory.*.props` |
| `MassiveJobs.slnx` | The solution (XML `.slnx` format; needs SDK 9.0.200+, VS 2022 17.13+ or current Rider) |
| `Directory.Build.props` | Shared build settings and **all package metadata** (version, authors, license, icon, SourceLink, symbols) |
| `Directory.Packages.props` | Central Package Management: **every package version lives here**, csproj files use `<PackageReference Include="…" />` with no version |
| `global.json` | SDK 11.0.100, `rollForward: latestFeature` (SDK 11 is required for `net11.0`) |
| `icon.png` | Single package icon, packed into every library by `Directory.Build.props` |
| `.github/workflows/ci.yml` | CI: build + unit tests on ubuntu and windows (windows adds net481), pack (blocking); RabbitMQ integration tests against a service container (non-blocking, timing-based) |

## Build and test

Needs SDK 11 (installed on the dev box: SDKs 10.0.x and 11.0.x; runtimes 8, 9, 10, 11).

```bash
dotnet build MassiveJobs.slnx                     # no warnings expected
dotnet test MassiveJobs.Core.Tests                # net11.0 and net10.0 (plus net481 on Windows)
dotnet test MassiveJobs.Core.Tests -f net10.0     # one TFM
dotnet pack MassiveJobs.slnx -c Release -o artifacts

# Same as CI: warnings become errors and ContinuousIntegrationBuild is on
CI=true dotnet build MassiveJobs.slnx -c Release

# RabbitMQ integration tests (optional, need Docker). Don't reuse the name while an old --rm container is still being removed.
# --user 999:999: on this dev box the image otherwise crashes at startup (eacces on .erlang.cookie).
docker run -d --name mj-rabbit --user 999:999 -p 5672:5672 -e RABBITMQ_DEFAULT_VHOST=massivejobs.tests rabbitmq:4-management
dotnet test MassiveJobs.RabbitMqBroker.Tests
docker rm -f mj-rabbit
```

Baseline (2026-12-01): build has 0 warnings. `MassiveJobs.Core.Tests` 41/41 on net10.0 and net11.0, about 45 s per TFM.
`MassiveJobs.RabbitMqBroker.Tests` 4/4 per TFM. The net481 leg compiles on Linux but has only run in CI (Windows).

Testing notes:
- The tests use real time. For "eventually" checks use the `WaitFor(condition, timeoutMs)` helper in
  `TestUtilities` instead of a fixed `Thread.Sleep` followed by an assert. Worst-case pipeline latency
  (250 ms scheduler check + 100 ms receiver poll + thread wake-ups) is larger than the old fixed sleeps allowed for.
  Fixed sleeps are fine only for "must not have happened yet" checks.
- Don't add new sleep-based tests; Phase 5 moves the suite to `FakeTimeProvider`.
- Building a test project with `-p:TestTargetFrameworks=…` re-restores `obj/` for only those TFMs.
  A later `dotnet test --no-build` then silently runs **nothing**. Run a normal `dotnet build` afterwards.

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
   the type-tag format (`FullName, AssemblyName`), or queue and exchange names without a versioned migration path.
   `MassiveJobs.Core.Tests/WireFormat/` holds golden messages from published releases (generated with the real NuGet
   package); `WireFormatTests` proves they still deserialize and re-serialize to identical bytes. Never edit a fixture;
   add a new file per release. The custom binary serializer was removed in 1.0 (maintainer decision 2026-12-02).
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
