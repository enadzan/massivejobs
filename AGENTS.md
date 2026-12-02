# AGENTS.md

Guidance for coding agents (and humans) working in this repository.

> **Status:** legacy codebase being revived. The last functional change was April 2023
> (`e77c2fc`, "Major refactor - using Microsoft.Extensions.DependencyInjection and Logging").
> Phases 0 (tooling) and 1 (target frameworks, dependencies) are done. Phase 2 was cut short after C3/H1; its other items
> moved into Phase 3 (async core, RabbitMQ.Client 7, scheduling redesign), which is done. Breaking changes for 1.0 are
> listed in [`CHANGELOG.md`](CHANGELOG.md). The modernization roadmap lives in [`docs/MODERNIZATION_PLAN.md`](docs/MODERNIZATION_PLAN.md).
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
| `MassiveJobs.RabbitMqBroker/` | RabbitMQ transport (RabbitMQ.Client 7.3, async `IChannel` API, publisher confirms, delay tiers) |
| `MassiveJobs.RabbitMqBroker.Hosting/` | `UseRabbitMqBroker()` for the hosting builder |
| `MassiveJobs.Core.Tests/` | MSTest 4 unit tests (cron, in-memory end-to-end, worker failure isolation). `WireFormat/` holds golden messages produced by published releases |
| `MassiveJobs.RabbitMqBroker.Tests/` | MSTest 4 **integration** tests, need a live RabbitMQ with vhost `massivejobs.tests`. TFMs run one after another (`TestTfmsInParallel=false`) because they share queues. One test (`[TestCategory("Slow")]`) takes ~65 s: it waits for a real 1-minute delay tier |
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

Baseline (2026-12-02): build has 0 warnings. `MassiveJobs.Core.Tests` 63/63 on net10.0 and net11.0, about 50 s per TFM.
`MassiveJobs.RabbitMqBroker.Tests` 7/7 per TFM, about 1.5 min per TFM (one 65 s test). The net481 leg compiles on Linux;
it ran green in CI for Phase 1, and has not run since the Phase 3 rewrite until the next Windows CI run.

Testing notes:
- New in-memory tests derive from `InMemoryTestBase` (one worker of each kind, `Build(configureServices)`).
  `MassiveJobsSettings.SchedulingHorizon` is internal so tests can shrink it.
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

## Architecture (async, since Phase 3)

Publish path:

```
Job<T,A>.Publish(args)            static facade over MassiveJobsMediator.DefaultInstance (set by the host; last Initialize wins)
IJobPublisher.PublishAsync(jobs)  the DI-first API; sync Publish() is a documented blocking wrapper
  -> DefaultJobPublisher (scoped)
       routing: HasErrors -> error/failed queue; PeriodicRunInfo -> periodic[hash(GroupKey) % n];
                RunAtUtc > now -> scheduled[round robin]; TimeoutMs >= 10000 -> long-running; else immediate
  -> IJobSerializer (JSON) + IJobTypeProvider -> RawMessage { TypeTag = args type tag, Body, Headers }
  -> IMessagePublisher.PublishAsync / PublishDelayedAsync (singleton, broker-specific, confirmed)
```

Consume path:

```
WorkerCoordinator (singleton, internal): creates and starts/stops the workers. Nothing else.
  Worker (internal, one per queue): IMessageConsumer.CreateReceiverAsync -> ProcessAsync(receiver).
    Receiver lost (channel closed, consumer cancelled, connection gone) or processing failed
    -> dispose receiver (unacked messages are redelivered) -> restart THIS worker after 1..60 s backoff.
  ImmediateWorker (immediate + long-running): MaxDegreeOfParallelismPerWorker async loops over receiver.Messages.
    Per message: deserialize (failure -> failed queue + ack, C3) -> IJobRunner.RunJobAsync -> ack.
    Job failed -> RescheduleJobAsync (retry via error queue) -> ack. Reschedule failed -> reject(requeue) that one message, restart (H1).
  ScheduledWorker (scheduled + error queues): due within SchedulingHorizon (1 min) -> hold unacked, publish as immediate when due, ack.
    Due later -> PublishDelayedAsync to the delay tiers, ack immediately. Nothing is held long (C1/C2).
  PeriodicWorker (periodic queues, single active consumer, prefetch unlimited): holds one definition per group key (de-duplication),
    publishes run + next definition when due, and refreshes each held definition every PeriodicRefreshInterval (10 min)
    by re-publishing it to its own queue with the massivejobs-refresh header, so consumer_timeout never fires.
  DefaultJobRunner: ActivatorUtilities.CreateInstance in the job's scope, sync Perform runs via Task.Run, async awaited,
    explicit TimeoutMs enforced (abandoned after timeout + 1 s, counts as failed), job disposed afterwards (IDisposable/IAsyncDisposable).
```

RabbitMQ delay tiers: `{prefix}massivejobs.delay.{1m,10m,1h,6h,1d}`, each a fanout exchange plus a queue with `x-message-ttl` and
`x-dead-letter-exchange = {prefix}massivejobs.direct`. A delayed message is published to the longest tier not exceeding the delay,
with routing key = destination queue; it is dead-lettered back there when the TTL expires and re-evaluated.

Key types: `IMessagePublisher`, `IMessageConsumer`, `IMessageReceiver` (`ChannelReader<RawMessage>` + `AckAsync`/`RejectAsync`),
`ReceiverOptions` (`IMessageBroker.cs`), `IJobPublisher`, `IJobRunner`, `IJobSerializer`, `IJobTypeProvider`, `IWorkerCoordinator`,
`MassiveJobsSettings`. Worker, coordinator and `WorkerType` are internal.

Queue names come from `MassiveJobsSettings` templates (`{prefix}massivejobs.immediate.00`, …). RabbitMQ uses one
direct exchange `{prefix}massivejobs.direct` with routing key = queue name. Existing queues are declared with exactly the
0.4x arguments (RabbitMQ rejects a redeclaration with different arguments); new topology is additive.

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
5. **Don't add sync-over-async.** The only allowed spots are the documented sync wrappers (`IJobPublisher.Publish`,
   `IWorkerCoordinator.StartJobWorkers/StopJobWorkers`, `JobBatch.Do`, sync `Dispose` of the RabbitMQ broker). Every `await` in
   library code uses `ConfigureAwait(false)`; `.editorconfig` turns CA2007 on for the four library projects, so a missing one is a
   build warning (an error in CI).
6. **Logging:** use message templates (`LogError(ex, "Failed running job {JobType}", …)`), not string interpolation.
7. **Keep dependencies minimal.** Core must only depend on `Microsoft.Extensions.*.Abstractions` (+ polyfills for .NET Framework).
8. Don't commit generated `bin/`/`obj/`/`artifacts/` output, and don't bump `VersionPrefix` or publish to NuGet unless asked.
   The last published version is 0.45.1 (July 2021). `master` contains unreleased breaking changes since then.
9. License is **LGPL-3.0-only**. Don't paste in code under incompatible licenses.

## Known hazards (read before touching these areas)

Details are in the plan, section "Defects found". Fixed in Phase 2/3: C1–C4, H1–H4, M1, M2, M4, M9, L3, L4. Still open:

- `DefaultTypeProvider` resolves arbitrary CLR types named in messages (`Type.GetType`, H5). Anyone who can publish to the
  broker can invoke any loaded type with a matching `Perform` method. The job registry is Phase 4.
- Timeouts are enforced only for jobs published **with** an explicit timeout; the default 5 s timeout is cooperative only.
  An abandoned job's task keeps running until it observes cancellation.
- The periodic worker relies on holding definitions unacknowledged. Keep `PeriodicRefreshInterval` well below the broker's
  `consumer_timeout`. On RabbitMQ 4.4 a timeout cancels the consumer (`consumer_timeout_response = notify_consumer`); the
  receiver treats that as lost and the worker restarts, so it is recoverable but noisy.
- `x-consumer-timeout` can't be set on classic queues on RabbitMQ 4.4 (queue or consumer argument: `PRECONDITION_FAILED`).
- The in-memory receiver uses a dedicated thread on purpose: with a thread-pool pump, a burst of sync publishes from
  pool threads fills the queue before it can be drained (`TestPublishParallel`).
- Tests use real time and the static mediator, so the test assemblies run sequentially. Phase 5 moves them to `FakeTimeProvider`.
