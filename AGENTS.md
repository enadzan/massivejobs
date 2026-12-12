# AGENTS.md

Guidance for coding agents (and humans) working in this repository.

> **Status:** 1.0.0 released (2026-12-02), MIT; 1.0.1 (2026-12-03) added the packages' README; 1.1.0 (2026-12-03) added
> DisableConcurrentExecution, `[JobRetry]` and continuations; 1.2.0 (2026-12-06) renamed `JobAsync`'s method to `PerformAsync`; 1.3.0 (2026-12-08) follows reloaded RabbitMQ options without a restart; 1.4.0 (2026-12-09) adds the Redis broker. The revival of the legacy codebase (last functional change April 2023,
> `e77c2fc`) went through Phases 0 (tooling), 1 (target frameworks, dependencies), 2 (cut short after C3/H1) and 3 (async
> core, RabbitMQ.Client 7, scheduling redesign). 1.0 is a breaking release:
> it needs **RabbitMQ 4.4+**, uses quorum queues only, and doesn't keep compatibility with 0.4x queues (maintainer decision
> 2026-12-02). Breaking changes are listed in [`CHANGELOG.md`](CHANGELOG.md). The modernization roadmap lives in [`docs/MODERNIZATION_PLAN.md`](docs/MODERNIZATION_PLAN.md).
> When a plan phase changes something described here (TFMs, commands, architecture), update this file in the same change.

## What this is

MassiveJobs is a background-job library for .NET. Jobs are published as messages to a broker
and executed by in-process workers. Supported brokers:

- **In-memory** (`MassiveJobs.Core.Memory`): single process only, used by tests.
- **RabbitMQ** (`MassiveJobs.RabbitMqBroker`): distributed, many publishers and workers on many machines.
- **Redis** (`MassiveJobs.RedisBroker`, Redis 8.8+, since 1.4.0): distributed, like RabbitMQ.

A SQL Server broker existed but was **deleted** in `e77c2fc`. Its last version is in git history
(`git show ff212e9 --stat`) if it is ever revived.

Job kinds: immediate, long-running (timeout >= `LongRunningThreshold`, 10 s), scheduled (run at/in), periodic (defined in code at
startup: an interval or cron + time zone), plus automatic retries with Sidekiq-style backoff (`MaxRetries`, 25, then the
"failed" queue, which `IFailedJobs` peeks, requeues and purges).
The sibling library `../XactJobs` (database-backed, same maintainer) is the reference for designs: periodic chains, batching,
the drain benchmark.

## Target frameworks

| Projects | TFMs | Notes |
|---|---|---|
| Libraries | `net11.0;net10.0;netstandard2.0` | `netstandard2.0` serves .NET Framework 4.6.2+ and net8/net9 apps |
| Tests | `net11.0;net10.0`, plus `net481` on Windows | net481 runs the `netstandard2.0` asset on .NET Framework |
| Generator tests, benchmark, AOT smoke | `net11.0;net10.0` | `NetTestTargetFrameworks`: need .NET |
| Source generator | `netstandard2.0` | What Roslyn loads; Microsoft.CodeAnalysis.CSharp 4.8 (pinned: newer wouldn't load in older compilers) |

The lists are defined once in `Directory.Build.props` (`LibraryTargetFrameworks`, `TestTargetFrameworks`, `NetTestTargetFrameworks`).
Code that needs APIs missing from `netstandard2.0` must use `#if NET` or a polyfill package (added only when it's actually used).
The libraries have nullable reference types enabled (`Directory.Build.props`; the tests and benchmark don't). Annotate
what can be null rather than suppress with `!`; the nullable and trimming attributes netstandard2.0 lacks go in `CodeAnalysisAttributes.cs`
(internal, `#if !NET`), and `string.IsNullOrEmpty` doesn't narrow there (test for null explicitly).
Microsoft.Extensions.* packages use 10.0.x for `netstandard2.0`/`net10.0` and 11.0.x for `net11.0`.
On net11.0 the `*.Abstractions` packages and System.Text.Json are part of Microsoft.NETCore.App, so NuGet prunes them
and the net11.0 package groups list only `Microsoft.Extensions.Diagnostics.HealthChecks.Abstractions` (not in-box). That's expected.

## Repository layout

| Path | What it is |
|---|---|
| `MassiveJobs.Core/` | Core package: `AddMassiveJobs` + `MassiveJobsBuilder` + the hosted service, job API (`Job<TJob,TArgs>`, `JobAsync<…>`, `JobBatch`), publisher, workers, serializers, cron, in-memory broker |
| `MassiveJobs.Core/Cron/` | Self-contained cron parser (`CronSequenceGenerator`, Spring-style 6-field with seconds) |
| `MassiveJobs.Core/Serialization/` | `IJobSerializer` implementation `DefaultSerializer` (System.Text.Json, the only wire format since 1.0; the arguments through `MassiveJobsOptions.JsonTypeInfoResolver`) |
| `MassiveJobs.Core/Memory/` | In-memory broker (`InMemoryMessages`, publisher/consumer/receiver) |
| `MassiveJobs.Core/Generated/` | What the generated code calls (`GeneratedJobsAttribute`, `IGeneratedJobs`, `GeneratedJobsCollector`, `[JobTypeArgument]`) and `GeneratedJobRegistry`, which reads it |
| `MassiveJobs.Core.Generators/` | The source generator (`JobsGenerator`, diagnostics MJ0001–MJ0008), packed into the Core package as its analyzer |
| `MassiveJobs.Core.Generators.Tests/` | MSTest 4: runs the generator on test code with `CSharpGeneratorDriver` and compiles the result |
| `MassiveJobs.AotSmoke/` | Runs both kinds of jobs with a `JsonSerializerContext`; CI publishes it with Native AOT (warnings are errors) and runs it, in memory and with `--redis` against a service container (`--rabbitmq` too, locally) |
| `MassiveJobs.RabbitMqBroker/` | RabbitMQ transport and `UseRabbitMq` (RabbitMQ.Client 7.3, async `IChannel` API, publisher confirms, quorum queues, `x-opt-delivery-time`; refuses RabbitMQ < 4.4). Publisher, consumer and queue browser each have a connection; they share the internal `RabbitMqOptionsSource`. It watches the options' change tokens, then builds the options once with the factory (not `IOptions.Value`, which would build them twice); each reload rebuilds them in the change callback, catching (not `IOptionsMonitor`, which would throw invalid options into the configuration provider): valid ones replace the current, invalid ones are logged and ignored. Each (re)connect uses the current options; open connections are kept. Moving to another broker strands delayed and failed messages: restart plus shovels, docs page "Moving to another broker" (a live switch and a same-broker check were tried and dropped). The public constructors and an app-registered `RabbitMqOptions` or `IOptions<RabbitMqOptions>` instance are fixed options |
| `MassiveJobs.RedisBroker/` | Redis transport and `UseRedis` (since 1.4.0; its own package README, `README.md` in the project, docs page `redis.md`). Public: only `UseRedis` and `RedisOptions` (`ConnectionString`, a StackExchange.Redis configuration string, default `localhost:6379`; validated at startup without showing the string); the broker classes are internal, and the timings (`RedisReceiverSettings`) are internal constants. Reloaded options like RabbitMQ's: `RedisOptionsSource` (a copy of `RabbitMqOptionsSource`, same registration: an app-registered `RedisOptions` or `IOptions<RedisOptions>` instance is fixed). StackExchange.Redis reconnects its multiplexer by itself with the options it was made with, so the connection keeps it while a server is connected; once none is and the connection string changed (by value), a use starts one connect with the current options in the background (Information, 2023), and the new multiplexer replaces the old one only once it's connected. Uses never wait for it: they get the old one, which StackExchange.Redis goes on reconnecting; a failed attempt is a warning once per connection string (2024), then Debug (2025), and a later use tries again. What was in flight on the old one fails. The multiplexer and its options are one object, swapped atomically; a swap clears the failing endpoints (their restore would never be reported). The parts: `RedisConnection` (one shared multiplexer, connects on first use; refuses servers older than 8.8, and a connect that reached no server to check; only the servers reached at the first connect are checked, not nodes that join later; a failed reconnect is a warning once per endpoint, then debug until restored), `RedisMessagePublisher`, `RedisDelayedMover` and `RedisMessageConsumer`/`RedisMessageReceiver`, with the periodic queue's lease, and `RedisQueueBrowser` (see Redis topology). Needs Redis 8.8+ (`XREADGROUP ... CLAIM`, 8.4, and `XNACK`, 8.8); StackExchange.Redis 3.5 (`MassiveJobs.AotSmoke --redis` checks trimming and AOT). Its package takes its README from the project (`MassiveJobsReadme` in `Directory.Build.props`) and its package validation baseline is 1.4.0, its first release (rule 8) |
| `MassiveJobs.Core.Tests/` | MSTest 4 unit tests (cron, in-memory end-to-end, worker failure isolation). `WireFormat/` holds golden messages of the 1.0 wire format |
| `MassiveJobs.RabbitMqBroker.Tests/` | MSTest 4 **integration** tests, need a live RabbitMQ with vhost `massivejobs.tests`. TFMs run one after another (`TestTfmsInParallel=false`) because they share queues. `RabbitMqSchedulingTest` runs several "apps" (service providers) against one broker, each test with its own queue prefix |
| `MassiveJobs.Benchmarks/` | `drain`: publishes a backlog of no-op jobs, then measures how fast the workers empty it (in-memory, RabbitMQ or Redis). For comparing commits on one machine |
| `skills/massivejobs/` | The agent skill for apps that use MassiveJobs (`SKILL.md`, the [skills](https://skills.sh) format: `npx skills add enadzan/massivejobs`). It follows the code like the docs pages: a change to the API, an option or a default updates it too, and its code samples must compile |
| `website/` | The landing page and the docs (Astro 7 + Starlight, like XactJobs' site; its own look), plus `/llms.txt` and `/llms-full.txt`. See its README |
| `MassiveJobs.slnx` | The solution (XML `.slnx` format; needs SDK 9.0.200+, VS 2022 17.13+ or current Rider) |
| `Directory.Build.props` | Shared build settings and **all package metadata** (version, authors, license, icon, SourceLink, symbols). `IsMassiveJobsLibrary` marks the published libraries. The libraries and the generator treat warnings as errors in every build; the libraries also get the threading analyzers and PublicApiAnalyzers |
| `*/PublicAPI.Shipped.txt`, `*/PublicAPI.Unshipped.txt` | The public API of each library (PublicApiAnalyzers): released API (1.4.0) in Shipped, later additions in Unshipped |
| `Directory.Packages.props` | Central Package Management: **every package version lives here**, csproj files use `<PackageReference Include="…" />` with no version |
| `global.json` | SDK 11.0.100, `rollForward: latestFeature` (SDK 11 is required for `net11.0`) |
| `publish.sh` | Builds the three packages in Release (`GeneratePackageOnBuild`, into each project's `bin/Release`) at `VersionPrefix` and pushes them to nuget.org; prompts for the API key. Run by the maintainer, never by an agent |
| `icon.png` | Single package icon, packed into every library by `Directory.Build.props` |
| `MassiveJobs.RedisBroker.Tests/` | MSTest 4 **integration** tests, need Redis 8.8+ on localhost:6379. Each test uses its own queue prefix and deletes its keys, so TFMs can run at once. `RedisSchedulingTest` is `RabbitMqSchedulingTest` on Redis (apps through `UseRedis`); its periodic tests wait for the first run (or the expected count) rather than a fixed time (a delayed message arrives up to about 2 s late on a just-started app: the mover's 1 s wait plus an idle receiver's 1 s poll). `RedisOptionsReloadTest` changes hosts through in-test TCP proxies it stops and starts (a rotated password can't be tested: the test server's `default` user has no password, so a refused `AUTH` stays logged in as `default`) |
| `.github/workflows/ci.yml` | CI: build + unit tests on ubuntu and windows (windows adds net481), pack (blocking); RabbitMQ integration tests against a service container (non-blocking, timing-based); Redis integration tests against a service container (blocking). Skipped for changes of `website/` only |
| `.github/workflows/codeql.yml` | CodeQL (C# and the workflows, without a build) on pull requests, pushes to master and weekly; results in the Security tab |
| `.github/workflows/website*.yml` | `website.yml` deploys the site to GitHub Pages on pushes to master that change it; `website-check.yml` builds it on pull requests |

## Build and test

Needs SDK 11 (installed on the dev box: SDKs 10.0.x and 11.0.x; runtimes 8, 9, 10, 11).

```bash
dotnet build MassiveJobs.slnx                     # no warnings expected (the libraries fail on one)
dotnet test MassiveJobs.Core.Tests                # net11.0 and net10.0 (plus net481 on Windows)
dotnet test MassiveJobs.Core.Tests -f net10.0     # one TFM
dotnet test MassiveJobs.Core.Generators.Tests     # the generator's diagnostics and output
dotnet build MassiveJobs.slnx -c Release          # also the packages, in each package project's bin/Release (GeneratePackageOnBuild)

# Same as CI: warnings become errors and ContinuousIntegrationBuild is on
CI=true dotnet build MassiveJobs.slnx -c Release

# RabbitMQ integration tests (optional, need Docker). Don't reuse the name while an old --rm container is still being removed.
# --user 999:999: on this dev box the image otherwise crashes at startup (eacces on .erlang.cookie).
docker run -d --name mj-rabbit --user 999:999 -p 5672:5672 -e RABBITMQ_DEFAULT_VHOST=massivejobs.tests rabbitmq:4-management
dotnet test MassiveJobs.RabbitMqBroker.Tests
docker rm -fv mj-rabbit    # -v: also its anonymous data volume, or every run leaves one behind

# Redis integration tests (optional, need Docker)
docker run -d --name mj-redis -p 6379:6379 redis:8.12
dotnet test MassiveJobs.RedisBroker.Tests
docker rm -fv mj-redis

# Drain benchmark (Release). --rabbitmq and --redis need the containers above; --batch-size N sets MassiveJobsOptions.BatchSize
dotnet build MassiveJobs.Benchmarks -c Release
# Defaults: 100,000 jobs, 3 runs, the library's 4 workers x parallelism 1, batch 250 (--workers, --parallelism, --batch-size)
dotnet MassiveJobs.Benchmarks/bin/Release/net10.0/MassiveJobs.Benchmarks.dll drain --rabbitmq

# Trim analysis of the libraries and the generated code: must not warn, and the app prints OK. Native AOT needs a C
# toolchain (clang), which this dev box lacks: CI publishes it with AOT. Not -p:PublishTrimmed: that reaches the
# referenced projects' netstandard2.0 builds, which can't be trimmed.
dotnet publish MassiveJobs.AotSmoke -c Release -f net10.0 -p:SmokeTrimmedOnly=true -o artifacts/aot-smoke && artifacts/aot-smoke/MassiveJobs.AotSmoke
```

Website (Node.js 22.23 or later):

```bash
cd website && npm ci && npm run build    # the static site in website/dist; npm run dev serves it with reloads
```

The docs pages (`website/src/content/docs/docs/`) follow the code: a change to the API, an option or a default updates
them too (and the agent skill, `skills/massivejobs/SKILL.md`), and their code samples must compile against the current API (put them in a scratch project that references
Core, RabbitMqBroker and the generator, and build it).

Queues are declared once with their arguments; RabbitMQ refuses a redeclaration with other arguments
(`PRECONDITION_FAILED - inequivalent arg`). After a topology change, recreate the test container (`docker rm -fv mj-rabbit`, run again).

Baseline (2026-12-06): build has 0 warnings. `MassiveJobs.Core.Tests` 226/226 on net10.0 and net11.0, about 10 s per TFM.
`MassiveJobs.Core.Generators.Tests` 17/17 per TFM, about 1 s.
`MassiveJobs.RabbitMqBroker.Tests` 24/24 per TFM, about 40 s per TFM. `MassiveJobs.RedisBroker.Tests` 85/85 per TFM, about 60 s. Drain (the benchmark's defaults: 100,000 no-op jobs, 4 workers x 1, batch 250; 4 vCPU):
RabbitMQ 4.4 about 95,000-100,000 jobs/s (single runs vary up to 15%: compare alternating rounds), 1.7 KB allocated per
job; Redis 8.12 (2026-12-09, alternating with RabbitMQ at about 105,000 that day) about 120,000-136,000 jobs/s with the
append-only file on (`--appendonly yes`, fsync every second), 145,000-167,000 without (the container's default; no
persistence, not a production setup), 1.1 KB per job: Redis is ahead partly because it confirms before the disk, unlike a quorum queue;
in-memory about 780,000-900,000 jobs/s with --runs 7 (its first runs can still be at warm-up speed), 0.7 KB per job.
The benchmark's job is a `JobAsync` that finishes synchronously, so the drain measures the library's overhead. A sync
`Job<…>` runs on the thread pool (so its timeout can be enforced): 0.7 KB more per job, and on RabbitMQ about 15% more CPU
per job at the same throughput (in memory about 470,000 jobs/s).
On RabbitMQ 2 x 2 drains at about 72,000 and 1 x 4 at about 44,000: queues, not loops per queue, set no-op throughput. The net481 leg compiles on Linux;
it ran green in CI for Phase 1, and has not run since the Phase 3 rewrite until the next Windows CI run.

Testing notes:
- New in-memory tests derive from `InMemoryTestBase` (one worker of each kind, `Build(configureServices)`; define periodic
  jobs inside it with the internal `services.AddMassiveJobs().WithPeriodicJob(PeriodicJobDefinition)`, or with `[PeriodicJob]` on a plain
  class registered by `WithJob`: a `Job`-derived class with the attribute would be found by every test's assembly scan).
  Job classes in tests are internal or public, never private: generated code can't name a private nested class
  (`WithJobsFromAssembly` skips it with warning MJ0005, `WithJob` of a private plain class is error MJ0006).
  A case that doesn't compile (a class that isn't a job, an ambiguous `Perform`, a `JobAsync` without `PerformAsync`) is a test in `MassiveJobs.Core.Generators.Tests`. `PeriodicJobRegistry` is internal (visible to
  the tests) so a test can build run messages of other definitions or versions. The test setups register every job in the
  test assembly (`WithJobsFromAssembly`); a job that stands for "a newer version's job" must not be found by the scan, so
  make it a plain class with a `Perform` method (not derived from `Job`) and register it with `WithJob` where needed.
- Anything that waits on time (scheduled jobs, retries, periodic runs, timeouts, unknown-tag delays) is tested on a
  `FakeTimeProvider`: `UseFakeTime()` before `Build` in `InMemoryTestBase` (or register one as `TimeProvider` and pass it
  to `new InMemoryMessages(time)`), then `Time.Advance(...)`. Wait for the state that starts a timer before advancing
  (e.g. `WaitFor(() => Messages.GetDelayedCount(queue) == 1, …)`): a timer created after the advance waits for the next one.
  `InMemoryMessages.GetDelayedCount(queue)` counts the messages waiting for their delivery time.
- The processing itself is still asynchronous on real threads: for "eventually" checks use `WaitFor(condition, timeoutMs)`
  in `TestUtilities`, never a fixed `Thread.Sleep` followed by an assert. For "not yet" checks, advance the fake clock to
  just before the due time and assert; don't sleep.
- A few tests still use real time (worker restart backoff, the H1 batch test). Don't add new ones. The broker integration
  tests are the exception: RabbitMQ delays and Redis measures idle times and lease expiry by the server's clock, so they
  use real time with margins (wait for a state with a timeout; a "not yet" window well inside the server's timeout).
- Building a test project with `-p:TestTargetFrameworks=…` re-restores `obj/` for only those TFMs.
  A later `dotnet test --no-build` then silently runs **nothing**. Run a normal `dotnet build` afterwards.

Adding a dependency: add a `<PackageVersion>` to `Directory.Packages.props`, then a version-less
`<PackageReference>` to the project. Don't put package metadata (`Version`, `Authors`, `RepositoryUrl`, …) in csproj
files; only `Description` and `TargetFrameworks` belong there.

## Architecture (async, since Phase 3)

Setup: `services.AddMassiveJobs(o => …)` registers the options (`IOptions<MassiveJobsOptions>` + validator; the options
singleton the library's classes take is its `Value`), the default services (`TryAdd`, so an app or test can replace them),
and `MassiveJobsHostedService`. `MassiveJobsBuilder` registers jobs and the broker (`UseInMemoryBroker`, `UseRabbitMq`, `UseRedis`).
`MassiveJobsMediator.Initialize(provider)` (the hosted service calls it in `StartingAsync`, before any hosted service
starts, and clears it in `StoppedAsync` or when it's disposed; in `StartAsync`/`StopAsync` on a host older than 8.0) resolves the options, both registries and
the broker, and checks that the serializer has metadata for every registered job's arguments, so every configuration error
surfaces there; then it sets the static mediator. Without a host, tests and apps
call it themselves (`TestUtilities.StartJobs`).

Publish path:

```
Job<T,A>.PublishAsync(args)       static facade over MassiveJobsMediator.DefaultInstance (set by the host; last Initialize wins);
                                  sync Publish blocks; inside a JobBatch both only add the job (the batch's publisher sends it)
IJobPublisher.PublishAsync(jobs)  the DI-first API; sync Publish() is a documented blocking wrapper
  -> DefaultJobPublisher (scoped)
       routing: failed more than MaxRetries times -> failed queue (not delayed); PeriodicRunInfo -> the periodic queue;
                TimeoutMs >= LongRunningThreshold -> long-running[round robin]; else immediate[round robin]
       RunAtUtc (scheduled jobs, retries, periodic runs) -> RawMessage.DeliverAtUtc
  -> JobRegistry (tag of the job; unregistered -> throws) + IJobSerializer (JSON, no type names)
  -> RawMessage { TypeTag = job tag (AMQP type), Body, Headers, DeliverAtUtc }
  -> IMessagePublisher.PublishAsync (singleton, broker-specific, confirmed)
       RabbitMQ: DeliverAtUtc -> header x-opt-delivery-time (Unix ms); the quorum queue stores the message at once
       and delivers it at that time. In-memory: a timer per delayed message.
```

There are no scheduled or error queues: a scheduled job or a retry waits, delayed by the broker, in the queue it runs from.

Consume path:

```
WorkerCoordinator (singleton, internal): creates and starts/stops the workers and the PeriodicSeeder. Nothing else.
  Worker (internal, one per queue): IMessageConsumer.CreateReceiverAsync -> ProcessAsync(receiver).
    Receiver lost (channel closed, consumer cancelled, connection gone) or processing failed
    -> dispose receiver (unacked messages are redelivered) -> restart THIS worker after 1..60 s backoff.
    Stop (StopAsync, the host's stop): two tokens. The stopping token ends the reading at once; running jobs keep the
    jobs token and finish, are acked, then the receiver is disposed (received, not started: redelivered). The jobs token
    is cancelled after ShutdownTimeout (20 s) or when StopAsync's token is (the host's timeout); then the worker waits at
    most 5 s more (JobCancellationTimeout) and leaves jobs that ignore cancellation behind. Any exception from a job once
    the jobs token is cancelled = cancelled by the shutdown: not acked, no retry. Dispose = stop with a cancelled token.
  ImmediateWorker (immediate + long-running): prefetch = batch (BatchSize, default 250; long-running: 2 x parallelism),
    MaxDegreeOfParallelismPerWorker async loops over receiver.Messages, no barrier between batches.
    Per message: tag not registered -> republish delayed (5 s..1 min, header massivejobs-unknown-since) + ack, after
    UnknownJobTimeout (30 min) -> failed queue; deserialize (failure -> failed queue + ack, C3) -> IJobRunner.RunJobAsync -> AckBatcher.
    Job failed -> RescheduleJobAsync (delayed publish to its own queue; the job's [JobRetry] delays, else Sidekiq's) -> AckBatcher.
    The switch to the failed queue (DefaultJobPublisher.GetRoutingKey) and the outcome use JobRegistration.GetMaxRetries:
    the job's [JobRetry] (read once at registration, invalid = startup error), else MassiveJobsOptions.MaxRetries.
    Reschedule failed -> reject(requeue) that one message, restart (H1).
    A job with header massivejobs-periodic-job-id (DisableConcurrentExecution; its retries keep it) sends
    massivejobs.periodic.done to the periodic queue once it has finished: succeeded, or went to the failed queue (also
    unreadable or unknown-tag). Not after a failed attempt that will be retried, nor when the shutdown interrupted it.
    Continuations (JobInfo.Continuations, envelope C; the publisher serializes each with its tag, nested ones first): at
    the same points the worker publishes those whose condition the outcome meets (inside the run's activity), raw: tag and
    envelope unchanged, delivered at the finish + the entry's delay D (TimeProvider), routed by the envelope's T (not deserialized: the parent never fails on a continuation it doesn't
    know; the shared queues still need every app to register it, unknown-tag rules apply). A skipped one counts as failed for
    its own (decided at once, recursively). Unreadable and unknown-tag jobs: C is read without the args types
    (DefaultSerializer.ReadEnvelope), OnFailure/OnFinish published before the move to the failed queue. Publish failed ->
    reject(requeue), restart (H1): the job runs again. A continuation whose envelope can't be read (bad data, not a broker
    failure) goes to the failed queue as it is, with massivejobs-error; the job is done. A delay D out of range makes the
    envelope unreadable (JsonException), never an exception that escapes the worker. Failed-queue requeue drops C (StartOver, RemoveContinuations).
  AckBatcher: one `multiple` ack for the finished messages below the oldest one still running, once half a batch waits
    (or the oldest waited 100 ms, or the loop has nothing to read, or the worker stops). Finished messages behind a slow job
    are acked one by one once half a batch of them waits. Reading a message and registering it is one step, and acks are
    computed and sent under one lock, in order (a late multiple ack would name a settled tag and close the channel).
  PeriodicWorker (the one periodic queue, single active consumer, prefetch 20, one message at a time; only in apps that
    define periodic jobs, since the active consumer drops runs of ids it doesn't define): each message is one run.
    Drops runs of ids this app doesn't define, of another definition version, and at or before the last run time handled
    for the id (copies). Otherwise publishes the next run (delayed), then the job, each confirmed
    before the next (two queues: one call wouldn't be atomic; a failed job publish only leaves a dropped copy), then acks.
    DisableConcurrentExecution: remembers per id until when the job it published may run (done message -> null; limit =
    (the job's retries + 1) x (timeout + 1 s) + its longest retry delays + 1 min). A run while that's in the future publishes only
    the next run. Each run carries the time (PeriodicRunInfo.InFlightUntilUtc), which an app trusts for an id it hasn't
    handled yet (it took over the queue).
  PeriodicSeeder (every app with workers and periodic definitions): publishes the next run of each defined periodic job at start, then every
    PeriodicSeedInterval (1 min) when the next run time changed. Restores chains dropped during a deployment. Its copies of
    DisableConcurrentExecution runs are delivered 5 s after the run time, so the chain's run (with InFlightUntilUtc) comes first.
  DefaultJobRunner: the job's JobRegistration creates it (ActivatorUtilities.CreateInstance<TJob>) in the job's scope and
    calls PerformAsync/Perform through its JobInvoker (see Jobs without reflection); sync Perform runs via Task.Run, async awaited,
    explicit TimeoutMs enforced (abandoned after timeout + 1 s, counts as failed), job disposed afterwards (IDisposable/IAsyncDisposable).
```

Jobs without reflection (source generator): `MassiveJobs.Core.Generators` runs in every project that references Core
and writes one class, `MassiveJobsGenerated.Jobs_{assembly}` (an `IGeneratedJobs`, found through the assembly's
`[GeneratedJobs]` attribute by `GeneratedJobRegistry`, once per assembly):
- `jobs.Job<T>()` for each concrete, non-generic class derived from `Job`/`JobAsync` that generated code can name: the
  list `WithJobsFromAssembly` registers. Such a job runs through its base class (internal `IJobPerformer`, implemented
  explicitly by `JobAsync<…>`: it calls the virtual `PerformAsync`, whose default calls the obsolete `Perform` (the 1.0 name),
  whose default throws, so there's no loop; a `JobAsync` class that overrides neither is error MJ0008, or `ISyncJobPerformer`, implemented by the sync `Job<…>`, which the runner runs on the thread
  pool like any synchronous `Perform`, so an explicit timeout can abandon it). Both derive from `JobBase<…>` (the static publish
  methods; its constructor is `private protected`), which is what the generator looks for.
- `jobs.PlainJob<T, TArgs>(isAsync, invoker)` for each plain class (its public `Perform` methods, or its `PerformAsync` methods when it has no `Perform`, so a 1.1 class with a `PerformAsync` helper is unchanged: `()`, `(CancellationToken)`,
  `(TArgs)`, `(TArgs, CancellationToken)`; void, `Task` or `ValueTask`) passed as a type argument marked `[JobTypeArgument]`:
  `WithJob<T>()`, `WithJob<T, TArgs>()` and the tests' `PeriodicJobDefinition.For`. A marked type parameter passes the
  job on to its own callers; an unmarked one is error MJ0004. `JobRegistration.Create<T>` finds the invoker in T's assembly,
  else in any loaded one (the call site can be in another assembly than the job).
- The generated code compiles as C# 7.3 (.NET Framework projects): no `!`, `static` lambdas, `#nullable` or module
  initializers. `GeneratorTests.The_generated_code_compiles_as_csharp_7_3` checks it.
Job arguments are (de)serialized with System.Text.Json metadata: `MassiveJobsOptions.JsonTypeInfoResolver` (an app's
`JsonSerializerContext`), else reflection where it's enabled; primitives and strings need none. `DefaultSerializer` writes
and reads the envelope with `Utf8JsonWriter`/`Utf8JsonReader`. The libraries are `IsAotCompatible` on .NET.

Time: every clock read and wait goes through the `TimeProvider` in DI (`TimeProvider.System` unless the app registers one):
`runIn` and retry times (`IJobPublisher.TimeProvider`), job timeouts, ack batching, restart backoff, unknown-tag delays, the
periodic worker and seeder, and the in-memory broker's delayed delivery. RabbitMQ delays by the broker's clock.

Telemetry (`MassiveJobsTelemetry` names, internal `MassiveJobsDiagnostics`; like XactJobs' static source and meter): activity
source and meter "MassiveJobs". The publisher puts the current W3C `traceparent` in a message header (headers aren't part of
the wire-format contract; `CopyForRepublish` keeps it through unknown-tag delays and the failed queue). `ImmediateWorker`
starts one Consumer activity per run, named by the job tag, a root linked to that traceparent (the job's own activities nest
in it, and a retry published inside it links to it). Metrics: `massivejobs.job.attempts` and `.duration` (outcome
completed/retried/failed/interrupted, queue, job tag), `.job.running` (observable, per queue), `.job.published`,
`massivejobs.message.unknown_tag`, `.message.unreadable`, `massivejobs.periodic.runs`, `massivejobs.continuation.skipped`. Nothing is created while nothing
listens (`HasListeners`, `Enabled`). Only registered tags are metric tags, except `unknown_tag`'s (rare).
`MassiveJobsHealthCheck` (`AddHealthChecks().AddCheck<MassiveJobsHealthCheck>(…)`): each `Worker` records whether it has a
receiver and since when it hasn't; healthy when all have one (or no workers run), degraded while one reconnects, the
registration's failure status after 1 min without one.

Periodic jobs (`[PeriodicJob(id, cron or seconds)]` on the job class, like XactJobs' `[XactPeriodicJob]`; internal
`PeriodicJobDefinition`, `PeriodicSchedule`, `PeriodicJobRegistry`): defined wherever the job class is registered. A periodic
job takes no arguments or a string (the attribute's `Config`). Run times depend only on the schedule (cron in a time zone, UTC by default; intervals
aligned to the Unix epoch), so every app computes the same ones and copies of a run have the same time. The version is a hash
of the job's tag, its serialized arguments, the schedule and the timeout. There's no runtime publish or cancel of periodic jobs:
removing the attribute stops the job (its pending run is dropped when it comes due). A run that arrives late runs once; the
runs missed meanwhile are skipped.

RabbitMQ topology: one direct exchange `{prefix}massivejobs.direct`, routing key = queue name. All queues are quorum queues:
immediate/long-running/periodic with `x-dead-letter-exchange` + `x-dead-letter-routing-key` = failed queue,
`x-dead-letter-strategy = at-least-once`, `x-overflow = reject-publish`, optional `x-max-length` (a message over the quorum
delivery limit, 20, goes to the failed queue instead of being dropped); the periodic queue `{prefix}massivejobs.periodic`
adds `x-single-active-consumer`. The failed queue has `x-delivery-limit = -1`: `IFailedJobs` reads it with `basic.get`
and returns what it keeps by closing its channel, and returns count as deliveries (measured: with the default limit the
broker dropped a failed job after about 20 peeks). There is one periodic queue on purpose: every copy of a run must reach the same consumer
(it was sharded by a hash of the id, and apps with different shard counts ran every run twice).

Redis topology (`MassiveJobs.RedisBroker`): each queue has three keys with the hash tag `{mj:queue}` (`RedisKeys`; never empty, whatever braces the queue name has), so a cluster keeps them on one node: `{mj:queue}:ready` (stream the workers read), `{mj:queue}:delayed` (stream holding delayed messages) and `{mj:queue}:schedule` (sorted set of the delayed ids by delivery time, Unix ms). A message's fields: `t` the tag (left out when null), `b` the body, `h:<name>` each header as text (numbers invariant, null values left out). `RedisMessagePublisher` runs one Lua script per call (`#!lua`: refused before it writes when the server is out of memory; Redis doesn't undo a script's writes, so a later error keeps the messages before it): a delivery time that has come by the server's clock goes to the ready stream, a later one to the delayed stream plus the schedule. `MaxQueueLength` counts the ready stream plus the schedule (not on the failed queue); over it the script fails the call (`MASSIVEJOBS_QUEUE_FULL`). `XLEN` counts every entry, so the consumer must delete what it acknowledges (`XACKDEL`). StackExchange.Redis loads the script once per connection and sends `EVALSHA` afterwards. `RedisDelayedMover.RunAsync(queue)` (each receiver runs one for its queue) moves due messages in rounds of one script: by the server's clock, up to 500 at a time in order of their time, each one's fields to a new ready entry (an id whose delayed entry is gone, or that isn't a stream id, is dropped; messages due in the same millisecond have no order). `#!lua flags=allow-oom`: it runs when the server is out of memory (a move adds an entry and deletes one, and lets the workers drain the queue). Movers of several apps never move a message twice. Between rounds it waits until the next due time, at most 1 s (`MaxWait`: a message published with an earlier time waits at most that long after it), on the `TimeProvider`; a failed round is retried after 1 s and logged as a warning (2007) the first time, then at Debug (2008) until a round works (2009). Cancelling returns at once, never throws; a round in flight finishes on its own (Redis calls take no token). `RedisMessageConsumer.CreateReceiverAsync` creates the queue's consumer group `massivejobs` (`RedisKeys.ConsumerGroup`, every app's receivers share it) from id 0 with `MKSTREAM`, so messages published before it are delivered; an existing group is kept. Each `RedisMessageReceiver` is one consumer (`{machine}:{guid}`, never reused) and runs three loops: reads, a heartbeat and the queue's mover. Reads poll (StackExchange.Redis has no blocking reads: they would stall the shared connection; a blocking read on a connection of its own was considered and dropped, maintainer decision 2026-12-09): `XREADGROUP … CLAIM` at once while messages come, after 100 ms doubling to 1 s while none (`RedisReceiverSettings`), as many as the prefetch count's free places allow (at most 250 per read). `CLAIM` (30 s, `ClaimIdleTime`) takes messages other consumers held that long first. The heartbeat (every 10 s, a script: `XPENDING` of this consumer, then `XCLAIM … JUSTID`, which doesn't count a delivery; `allow-oom`) keeps the messages a receiver holds from being claimed while their jobs run; without it a receiver's own reads would claim them back too: a message it already holds isn't delivered again (Debug, 2017). Delivery tags are the receiver's own counter, mapped to stream ids; `multiple` settles every tag up to it; an unknown or settled tag is ignored; an ack or reject that fails leaves its messages unsettled (dispose returns them at once). Ack: `XACKDEL … DELREF` (deletes the entry). Reject with requeue: `XNACK FAIL` (counts as a delivery, next read with `CLAIM` takes it at once); without: to the failed queue. A claimed message delivered 20 times before (`MaxDeliveries`, like RabbitMQ's limit) goes to the failed queue instead, with `massivejobs-error` and `massivejobs-original-queue` (publish, then `XACKDEL`: two steps, the queues can be on different cluster nodes), after the read's other messages are delivered. A failed read (Redis down, `NOGROUP` after the stream was deleted) completes `Messages` with `ReceiverLostException`; a failed heartbeat is a warning once (2011), Debug (2012), recovered (2013). Dispose stops the loops (a read in flight finishes), returns the unsettled messages with `XNACK SILENT` (not counted: the next read takes them at once) and removes its consumer; if Redis is unreachable they're claimed after 30 s. Consumers of crashed apps: removed by a script (`XINFO CONSUMERS`, then `XGROUP DELCONSUMER` of those with no pending messages and idle over 1 h) when a receiver starts and every 30 heartbeats. The periodic queue has a lease (`{mj:queue}:lease`, `RedisKeys.Lease`; the consumer picks it by `PeriodicQueueName`), Redis's single active consumer: only the receiver whose consumer name it holds reads the queue. A script takes it when nobody holds it or renews it (`SET … PX`, `LeaseTime` 30 s; `allow-oom`) right before each read and at each heartbeat (the reads stop while the prefetch count is full); a standby tries at each poll (at most every 1 s) and runs only the heartbeat and the mover. Dispose returns the messages, then releases the lease (on its own: also when returning failed; a failed release is a warning, 2020), so a standby takes over within about a second; a crashed holder's runs out after 30 s. A holder that finds another's name in it logs a warning (2019), takes out of `Messages` what the worker hasn't read yet (left unsettled, the dispose returns it to the new holder) and completes it with `ReceiverLostException`: the worker's new receiver is a standby. Taking it is Information (2018). Not fenced: a holder that stalls for the whole lease time (its heartbeat too) can, before it notices, do one more read and run the runs its worker had already taken, next to the new holder (at-least-once, like a failover: see Known hazards). `RedisQueueBrowser` (what `IFailedJobs` reads the failed queue with) holds nothing: the ready count is `XLEN`; a browse reads up to `maxCount` from the head with `XRANGE` (pages of 1000) before calling the handler, so a requeued job that fails again isn't in it; remove is `XDELEX … DELREF` (also drops a group's reference); purge is one script, `XLEN` then `UNLINK` of the ready stream (the delayed messages stay). Maintainer decision 2026-12-09: no consumer group, claims or heartbeat for browsing, so concurrent browses see the same messages. Meant for the failed queue, which no worker reads: on a worker queue a browse also shows running messages, and a purge deletes the group too (its receivers start again). Measured on 8.12: the delivery count a read with `CLAIM` reports is the deliveries before it (0 for a new entry); a claim adds 1 and resets the idle time, `XCLAIM … JUSTID` only resets it, `XNACK FAIL` keeps the count, `SILENT` takes 1 off; a NACKed entry comes back only through `CLAIM` (not a plain `>` read), at once; `XNACK FATAL` still delivers; `XGROUP DELCONSUMER` drops the consumer's pending entries (lost jobs: remove a consumer only when it has none).

Key types: `IMessagePublisher`, `IMessageConsumer`, `IMessageReceiver` (`ChannelReader<RawMessage>` + `AckAsync(tag, multiple)`/`RejectAsync`),
`ReceiverOptions`, `IQueueBrowser` (`IMessageBroker.cs`), `IFailedJobs`/`FailedJob`, `IJobPublisher`, `IJobRunner`, `IJobSerializer`, `JobRegistry`/`JobRegistration`/`JobTagAttribute`, `IWorkerCoordinator`,
`MassiveJobsOptions`, `PeriodicJobAttribute`, `JobRetryAttribute`, `JobContinuation`. Worker, coordinator, `AckBatcher`, `PeriodicJobDefinition`, `PeriodicSchedule`,
`PeriodicJobRegistry` and `WorkerType` are internal.

## Rules for changes

1. **1.0 breaks freely; don't add compatibility work for 0.4x installs** (existing queues, queue arguments, migrations,
   rolling deploys from 0.4x). Maintainer decision 2026-12-02. Within 1.x the wire format is a contract (rolling deploys
   between 1.x versions): the message type is the job's registered tag, the JSON envelope is `A, At, R, E, T, G, P`, and
   `PeriodicRunInfo`'s property names and order; since 1.1 also `massivejobs.periodic.done` (`{"Id":...}`), the header
   `massivejobs-periodic-job-id` and the envelope's `C` (continuations: `W`, `J`, `D`, `B`). `MassiveJobs.Core.Tests/WireFormat/v1.0.json` holds the 1.0 messages, `v1.1.json` 1.1's
   additions, and `WireFormatTests` checks they deserialize and re-serialize to identical bytes. Change the format only on purpose, then
   add a fixture file (never edit one) and a changelog entry.
2. **Public API is shipped on NuGet.** Treat every `public`/`protected` member as API. Breaking changes are allowed only
   where the plan says so, and they must be listed in the changelog. The API is listed in each library's
   `PublicAPI.Unshipped.txt` (released API in `PublicAPI.Shipped.txt`): a public change fails the build (RS0016/RS0017)
   until the list is updated, so it shows in the diff. At each release, move the Unshipped lines into Shipped. A new
   overload with optional parameters is refused (RS0026/RS0027): it could make existing calls ambiguous.
3. **Tests first for bug fixes.** Reproduce with a failing test (use the in-memory broker where possible), then fix.
4. **No new `Thread.Sleep`-based timing in tests or library code.** Library code reads the clock and waits only through the
   `TimeProvider` from DI (never `DateTime.UtcNow`, `Task.Delay(ms)`, `Stopwatch` or `new CancellationTokenSource(ms)`);
   `TimeProviderExtensions` has the helpers that work on netstandard2.0 too.
5. **Don't add sync-over-async.** The only allowed spots are the documented sync wrappers (`IJobPublisher.Publish`,
   `IWorkerCoordinator.StartJobWorkers/StopJobWorkers`, `JobBatch.Do`, sync `Dispose` of the RabbitMQ broker, of `WorkerCoordinator` and of `MassiveJobsMediator`). Every `await` in
   library code uses `ConfigureAwait(false)`; `.editorconfig` turns CA2007 on for the library projects, so a missing one fails
   the build. The threading analyzers flag blocking on a task (VSTHRD002): the allowed spots suppress it with
   `#pragma warning disable VSTHRD002 // a documented sync wrapper`. Inside async code, await `CancelAsync()` (and
   `DisposeAsync()` of a registration) rather than the sync versions (VSTHRD103; `CancellationPolyfills` covers
   netstandard2.0), except where a method must not yield before its next step (`Worker.StopAsync`, commented).
6. **Logging:** source-generated only: add a `[LoggerMessage]` method to the assembly's internal `Log` class (`Log.cs`,
   next free event id; ids are stable, don't renumber) and call `Log.X(logger, …)`. No `logger.LogX(…)` calls, never string
   interpolation in a message.
7. **Keep dependencies minimal.** Core must only depend on `Microsoft.Extensions.*.Abstractions` and `Microsoft.Extensions.Options`
   (+ polyfills for .NET Framework). Configuration binding is the app's: options are POCOs, no `Configuration.Binder` dependency.
8. Don't commit generated `bin/`/`obj/`/`artifacts/` output, and don't bump `VersionPrefix` or publish to NuGet unless asked.
   The last published version is 1.4.0 (2026-12-09). `PackageValidationBaselineVersion` 1.0.0 (`Directory.Build.props`)
   fails a build on a breaking change against it. It stays 1.0.0 for every 1.x release (maintainer decision, like
   dotnet/runtime's servicing branches): don't bump it at a release; it moves at 2.0. A package first released after 1.0.0
   (RedisBroker, first released at 1.4.0) takes its first released version as its baseline, also for the rest of 1.x.
9. License is **MIT** (LGPL-3.0-only until 1.0). The cron parser is modeled on the Spring Framework's (Apache 2.0, noted in
   its header and `LICENSE-APACHE-2.0.txt`). Don't paste in code under licenses incompatible with MIT (GPL, LGPL).
10. **No reflection over job types, no trim or AOT warnings.** Jobs are found and invoked by generated code; don't add
   `GetTypes`, `GetMethod`, `MakeGenericType`, `Activator.CreateInstance(type)` or similar in the libraries. A generic
   parameter that ends up in `ActivatorUtilities.CreateInstance<T>` carries `[DynamicallyAccessedMembers(PublicConstructors)]`;
   one that names a job carries `[JobTypeArgument]` (and its arguments type `[JobArgsTypeArgument]`). The libraries build
   with the trim/AOT analyzers on (`IsAotCompatible`); `MassiveJobs.AotSmoke` checks the whole graph.

## Known hazards (read before touching these areas)

Details are in the plan, section "Defects found". Fixed in Phase 2/3/4: C1–C4, H1–H5, M1, M2, M4–M6, M9, L1, L3, L4. Still open:

- Only registered jobs run (H5, closed in Phase 4): never resolve a type named in a message. Apps that publish a job and apps
  that run it must register it under the same tag; a tag unknown to an app is delayed, then failed after `UnknownJobTimeout`.
  Apps whose workers share queues must register the same jobs, or a job bounces (delayed) until an app that knows it gets it.
- Timeouts are enforced only for jobs published **with** an explicit timeout; the default 5 s timeout is cooperative only.
  An abandoned job's task keeps running until it observes cancellation.
- Stopping waits for running jobs (`ShutdownTimeout`, then 5 s after cancelling them). Make the shutdown fit the host's
  `HostOptions.ShutdownTimeout`, which cancels the jobs earlier. A job that ignores cancellation outlives the stop; its
  message is redelivered when the connection closes, so it can run twice. Never let a shutdown cancellation count as a
  failed attempt (no retry, no failed queue).
- Messages returned to a quorum queue (a receiver closed with messages it hadn't started: graceful stops, restarts) count
  toward the delivery limit (20). A message held that way 20 times goes to the failed queue. Requeue it from there.
- `IFailedJobs` holds the messages it browses (the whole queue for requeue and purge with a filter) until the call returns;
  concurrent calls don't see them. Not on Redis: its browser reads without holding, so two requeues at once publish the
  same jobs twice. Requeue takes the whole queue first and publishes afterwards, so a requeued job that fails
  again at once isn't requeued again in the same call. Don't change that into publish-as-you-read.
- Delayed delivery needs **quorum queues on RabbitMQ 4.4+**. A classic queue, or a quorum queue on an older RabbitMQ, ignores
  `x-opt-delivery-time` silently and delivers at once; the broker checks the server version at connect and refuses < 4.4.
- Periodic de-duplication lives in the active periodic consumer's memory (last run time per id). After a failover or worker
  restart a run can happen twice (at-least-once); the two chains collapse at the next run. It relies on one periodic queue:
  don't shard it. Copies only collapse if every app computes the same run times: don't make
  run times depend on when an app started.
- DisableConcurrentExecution keeps its "job still running" state in the active periodic consumer's memory, cleared by
  the job's done message. A job moved to the failed queue at the broker's delivery limit (RabbitMQ's dead-lettering, Redis's receiver) bypasses the worker: no done message (nor continuations). A lost done message blocks the runs until the limit (with 25 retries about three weeks), so
  every path where such a job finishes must send it; a job that ignores cancellation after its timeout can overlap the
  next run.
- During a deployment an app with the old definition drops the new version's runs and the other way round; the seeders
  (every `PeriodicSeedInterval`) restore the chain once one version is left, so up to a minute of runs can be skipped.
- Continuations are published before the job is acked: a crash or a failed publish in between runs the job again and can
  publish them twice (at-least-once). After a job went to the failed queue, a failed continuation publish requeues it, so
  it fails again and lands in the failed queue twice. A 1.0 app drops `C` when it runs or retries such a job.
- Batched acks: a finished job is acknowledged up to 100 ms (or half a batch) later. If the app dies in between, it runs again.
  Never ack with `multiple` outside `AckBatcher`'s lock.
- The in-memory receiver uses a dedicated thread on purpose: with a thread-pool pump, a burst of sync publishes from
  pool threads fills the queue before it can be drained (`TestPublishParallel`).
- Tests use the static mediator, so the test assemblies run sequentially. A `FakeTimeProvider` doesn't move RabbitMQ's
  clock: the broker delivers delayed messages by its own time, so RabbitMQ tests use real time.
