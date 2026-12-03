# MassiveJobs modernization plan

*Written 2026-12-01 against `master` @ `e77c2fc` (version 0.45.1, last change April 2023).*

## 1. Goals

1. Ship on **.NET 11, .NET 10 and .NET Standard 2.0** (which covers .NET Framework 4.6.2+, including 4.8.1) from one codebase.
2. Fix the defects that make the library unsafe in production today (section 3).
3. Move to the current ecosystem: RabbitMQ.Client 7 (async-only), current Microsoft.Extensions, options pattern, async end-to-end.
4. Keep **message wire compatibility** with 0.4x, so users can upgrade with messages still in their queues.
5. Make it maintainable: green CI on every TFM, fast deterministic tests, an accurate README and samples.

### Target framework decision

| TFM | Support status on 2026-12-01 | Decision |
|---|---|---|
| `net11.0` | Current (STS, released Nov 2026) | Target |
| `net10.0` | LTS, supported to Nov 2028 | Target. Primary dev and CI runtime |
| `netstandard2.0` | Still the way to reach .NET Framework 4.6.2–4.8.1 | Target. **Feasible**: RabbitMQ.Client 7.3.0 ships `netstandard2.0` + `net8.0`, and Microsoft.Extensions.* 10.x ship `netstandard2.0` |
| `net9.0`, `net8.0` | Both **out of support since Nov 10 2026** | Dropped (maintainer decision 2026-12-01). net8/net9 apps consume the `netstandard2.0` asset |

Notes:
- net8/net9 apps still work: NuGet picks the `netstandard2.0` asset. They lose only the net10-specific code paths (in-box System.Text.Json, `TimeProvider`, and so on come from packages instead).
- To make sure the `netstandard2.0` asset actually works on .NET Framework, test projects also target `net481` (Windows CI leg only). Linux builds that TFM via `Microsoft.NETFramework.ReferenceAssemblies` but doesn't run it.
- `netstandard2.0` code needs polyfills: `Microsoft.Bcl.AsyncInterfaces`, `System.Threading.Channels`, `Microsoft.Bcl.TimeProvider`, and PolySharp for language-feature attributes.

Resulting property (in `Directory.Build.props`):

```xml
<!-- libraries -->
<TargetFrameworks>net11.0;net10.0;netstandard2.0</TargetFrameworks>
<!-- tests -->
<TargetFrameworks>net11.0;net10.0</TargetFrameworks>
<TargetFrameworks Condition="$([MSBuild]::IsOSPlatform('Windows'))">$(TargetFrameworks);net481</TargetFrameworks>
```

## 2. Current state

- 4 packages: `MassiveJobs.Core`, `.Core.Hosting`, `.RabbitMqBroker`, `.RabbitMqBroker.Hosting`. About 5,000 lines of library code.
- TFMs `netstandard2.0;net6;net7`: net6 and net7 are both long out of support.
- Dependencies: `System.Text.Json 7.0.2` has a **known high-severity vulnerability** (NU1903, GHSA-hh2w-p6rv-4g7w). Also `RabbitMQ.Client 6.2.2`, `Microsoft.Extensions.Hosting.Abstractions 3.1.16` (mixed with 7.0 abstractions), and MSTest 2.2.5.
- `dotnet build` succeeds on SDK 10/11. `MassiveJobs.Core.Tests` passes 41/41 (with `DOTNET_ROLL_FORWARD=Major`), taking about 45 s because the tests sleep.
- CI is broken: it pins .NET Core 3.1 and builds the deleted `Logging.*` and `SqlServerBroker` projects.
- README and `Examples/` describe the pre-refactor API (`JobsBuilder.Configure()` with no arguments, `.WithSettings`, `.WithSerilog`, `.Build()`), which no longer compiles.
- Release builds swap project references for NuGet `MassiveJobs.Core 0.45.1`, so a Release build never tests the current Core.
- The SQL Server broker was deleted in the last commit and the README no longer mentions it.

## 3. Defects found

Severity reflects production impact. Each fix needs a regression test (rule 3 in AGENTS.md).

### Critical

**C1. Scheduled, periodic and retry jobs break on current RabbitMQ.**
`WorkerScheduled` keeps messages *unacknowledged* until they are due (`WorkerScheduled.cs`, `_scheduledJobs`). Two problems follow:
- RabbitMQ's `consumer_timeout` (default 30 min) closes any channel that holds a delivery longer than that. Affected: any job scheduled more than 30 min ahead, any retry after the first few (backoff reaches 25⁴ s ≈ 4.5 days), and any periodic or cron job with an interval over 30 min.
- `RabbitMqMessageConsumer.MessageReceiver` doesn't subscribe to `ModelShutdown`. Only connection shutdown reaches the coordinator. After a channel close the worker therefore **silently stops consuming** while the process looks healthy.
- *Found 2026-12-02 on RabbitMQ 4.4.0:* `x-consumer-timeout` is rejected on **classic** queues, both as a queue argument and as a consumer argument (`PRECONDITION_FAILED - invalid arg`); quorum queues accept it. The broker default `consumer_timeout_response` is `notify_consumer`, so a timeout may cancel the consumer rather than close the channel. The receiver watches neither. The Phase 2 minimal fix (raise the timeout per queue) is therefore not possible for MassiveJobs' classic queues.

**C2. Prefetch head-of-line blocking on scheduled queues.**
`PrefetchCount` (default 100) also limits how many messages a scheduled worker can hold. Once 100 far-future jobs are held, a job due in 5 seconds sits undelivered behind them. Same for the error queue and for periodic queues with more than 100 periodic jobs.

**C3. A poison message takes down every worker in a loop.**
An unknown type tag, a type that can't be loaded, or a deserialization error throws inside `Worker.RunJobs` or `WorkerScheduled.ProcessMessageBatch`. That kills the batch processor, `WorkerCoordinator.OnWorkerError` stops **all** workers, and RabbitMQ redelivers the same message. The cycle repeats forever (backoff up to 120 s). `DefaultTypeProvider.TagToType` throws instead of returning null, so the `TryDeserializeJob` "false" path never runs.

**C4. Publishing can fail permanently after one error.**
`ModelPool.Return` puts channels back without checking `IsOpen`. `WaitForConfirmsOrDie` closes the channel on nack or timeout, `RabbitMqMessagePublisher.Publish` returns it in `finally`, and from then on publishes keep picking the dead channel (pool size 2). `ModelPool` can also be set to null by `CloseConnection` while a publish is running, which causes a `NullReferenceException`.

### High

**H1. Failure handling replays successful jobs.**
If `RescheduleJob` throws in `DefaultJobRunner`'s catch block (for example, the broker is down), the exception escapes `Parallel.ForEach`. The batch is never acked, so the whole batch, including jobs that already succeeded, runs again. This also triggers the restart-all behaviour from C3.

**H2. Job timeouts aren't enforced.**
The timeout only cancels a token. Sync `Job<T>.Perform(args)` never sees it, and an async job that ignores it runs forever. Async jobs are executed with `GetAwaiter().GetResult()` on dedicated threads (sync-over-async).

**H3. `JobBatch` is broken for nesting and async.**
It uses `ThreadLocal`. A nested `JobBatch.Do` resets the value to `null`, so the outer `Do` throws `NullReferenceException` and the outer batch is lost. Batches also don't flow across `await`. Fix: switch to `AsyncLocal` and support nesting.

**H4. Global static mediator.**
`MassiveJobsMediator.DefaultInstance` captures the **first** `IServiceProvider` and `Initialize` ignores later calls. Two hosts in one process (integration tests, `WebApplicationFactory`, multi-tenant) share a provider that may already be disposed.

**H5. Arbitrary type activation from messages (security).**
`DefaultTypeProvider` calls `Type.GetType(tag)` on broker-supplied strings. `DefaultJobRunner` then constructs that type, resolving its constructor dependencies from DI, and invokes `Perform`. Anyone with publish rights on the exchange can run any loaded type that has a matching `Perform` method. Fix: an explicit job registry or allowlist (registered job types only), keeping `DefaultTypeProvider` behind an opt-in "legacy" switch.

**H6. Vulnerable and out-of-support dependencies:** System.Text.Json 7.0.2 (NU1903), net6/net7 TFMs, and RabbitMQ.Client 6.x, which is legacy (7.x is the supported line).

### Medium and low

- **M1.** Jobs that implement `IDisposable`/`IAsyncDisposable` are never disposed. They're created via reflection, not DI.
- **M2.** Constructor choice falls back to "first public constructor", which depends on reflection order. Use `ActivatorUtilities`.
- **M3.** The consumer connection is closed asynchronously after a shutdown event, while the coordinator's reconnect can call `EnsureConnectionExists` first and reuse the dead connection. It self-heals after a backoff but logs noise.
- **M4.** `MassiveJobsSettings.PeriodicWorkersCount = 0` throws `DivideByZeroException` in `GetRoutingKey`. `Math.Abs(int.MinValue)` can throw `OverflowException` for an unlucky group-key hash, and also once `Environment.TickCount` wraps.
- **M5.** The error worker uses `ScheduledWorkersBatchSize`. The retry limit of 25 and the 10 s long-running threshold are hard-coded.
- **M6.** The "failed" queue (dead jobs) is never consumed and has no inspection or requeue tooling. The "stats" queue is declared but unused.
- **M7.** `x-queue-mode: lazy` has no effect on RabbitMQ 3.12+/4.x. Quorum queues aren't supported, though they're the RabbitMQ 4 recommendation for durability.
- **M8.** `RabbitMqSettings` has no URI or connection-string support, defaults to `guest/guest`, and isn't bindable from configuration (`IOptions`).
- **L1.** Logging uses string interpolation everywhere (allocations, no structured fields). The `#if DEBUG Console.WriteLine` in `BatchProcessor.OnError` should go.
- **L2.** Public typo `WorkerType.Immedate`.
- **L3.** `InMemoryMessageReceiver.Dispose` hangs if `Start` was never called.
- **L4.** `UseInMemoryBroker` is duplicated in Core and Core.Hosting. The XML docs on `IMessageReceiver` reference the deleted `IJobServiceScope`.
- **M9.** *(Found while writing the golden fixtures.)* `SimpleBinarySerializer` silently dropped every property type it didn't know (including `bool`) and had no field for the error text `E`. Resolved by removing the binary serializer in 1.0 (maintainer decision 2026-12-02): it isn't going to be maintained. Users with binary messages in their queues must drain them before upgrading (changelog item).

## 4. Phased plan

Each phase ends in a releasable state with green CI. Phases 3–5 make up **1.0.0**, with breaking API changes listed in a migration guide.

**Release-line caveat:** the last published version is 0.45.1 (2021-07-11, commit `0ce534b`, TFMs `net461;netstandard2.0`). `master` already holds **unreleased breaking changes** since then: the 2023 refactor replaced the custom DI and logging abstractions with Microsoft.Extensions, and the `Logging.*` and SQL Server packages were deleted. So a 0.46.0 cut after Phase 2 is *not* a drop-in update for 0.45.1 users. Its release notes must list those breaks. Package validation against the 0.45.1 baseline is therefore off until 0.46.0 ships; after that, 0.46.0 becomes the baseline.

### Phase 0: Repository hygiene and tooling (non-breaking) ✅ done 2026-12-01

- `global.json`: SDK 10.0.100 with `rollForward: latestMajor`, so SDK 11 also works. CI installs 10.0.x.
- `Directory.Build.props`: shared package metadata, `LangVersion latest`, `ImplicitUsings disable`, `AnalysisLevel latest`, `TreatWarningsAsErrors` + `ContinuousIntegrationBuild` in CI (NU1903 was exempt until Phase 1 fixed it), `Deterministic`, SourceLink, `.snupkg` symbols, `EnablePackageValidation` (no baseline yet, see release-line caveat). `Nullable` moves to Phase 4, because enabling it on this code means hundreds of warnings.
- `Directory.Packages.props` (Central Package Management) for all versions.
- Remove the Release-config NuGet-reference swap. Always use `ProjectReference`; `dotnet pack` turns these into package dependencies automatically.
- `.editorconfig` matching the existing style. `AnalysisLevel latest-recommended` and `Microsoft.CodeAnalysis.PublicApiAnalyzers` are deferred to Phase 4, when the API is reworked anyway; adding them now would mean baselining an API that is about to change.
- Convert `MassiveJobs.sln` to `.slnx`, with src/tests folders. Isolate the stale `Examples/` from the root props (replaced by `samples/` in Phase 6). Single shared `icon.png`.
- Rewrite CI (GitHub Actions): `actions/checkout@v4`, `actions/setup-dotnet@v4`. Build and unit tests on `ubuntu-latest`, plus RabbitMQ integration tests against a service container. The `windows-latest` leg for net481 tests is added in Phase 1, when test projects get that TFM. Add a pack job that uploads `.nupkg` artifacts. Add Dependabot or Renovate for NuGet and Actions.
- **Exit criteria:** CI green on current code. AGENTS.md commands updated.

### Phase 1: Target frameworks and dependencies ✅ done 2026-12-01

- SDK: `global.json` → 11.0.100 (`latestFeature`). CI installs 10.0.x + 11.0.x. `RollForward=Major` removed from the test projects.
- Library TFMs `net11.0;net10.0;netstandard2.0`, test TFMs `net11.0;net10.0` + `net481` on Windows, both defined once in `Directory.Build.props`.
- Microsoft.Extensions.* follow the TFM: 10.0.15 for `netstandard2.0`/`net10.0`, 11.0.0 for `net11.0`, so .NET 10 LTS apps aren't pushed onto 11.x. Finding: on .NET 11 the `*.Abstractions` packages (DI, Logging, Hosting, Options) and System.Text.Json are in Microsoft.NETCore.App, so NuGet prunes them and the net11.0 package groups have no Microsoft.Extensions dependencies.
- System.Text.Json referenced for `netstandard2.0` only (10.0.15). NU1903 fixed; `dotnet list package --vulnerable --include-transitive` is clean.
- RabbitMQ.Client 6.2.2 → 6.8.1 (last 6.x; ships `netstandard2.0` and `net462`). RabbitMQ.Client 7.3.0 also still ships `netstandard2.0`, so Phase 3 keeps .NET Framework support.
- Test stack: MSTest 2.2.5 → 4.5.3, Microsoft.NET.Test.Sdk 18.12.0, coverlet.collector 10.1.1, TimeZoneConverter 8.0.1. No test code changes were needed for MSTest 4.
- Polyfills (`Microsoft.Bcl.AsyncInterfaces`, `System.Threading.Channels`, `Microsoft.Bcl.TimeProvider`, PolySharp) were **not** added: nothing uses them yet. Phases 3–4 add each one with the code that needs it.
- Test stabilization (not planned, but needed for a green CI). The in-memory tests were already flaky at the Phase 0 commit (2 of 3 runs failed when re-checked). Fixed-sleep asserts had less margin than the worst-case pipeline latency (250 ms scheduler check + 100 ms receiver poll). "Eventually" asserts now poll with a deadline (`WaitFor`), "not yet" asserts are unchanged, and `TestPeriodicJob` asserts elapsed time so the rate is still checked. `TestLongRunningImmediateJob` stops the workers before counting the queue (it tests routing). The RabbitMQ tests run their TFMs one after another because they share queues.
- **Result:** 0 build warnings. Unit tests 41/41 on net10.0 and net11.0 in 6 of 6 runs, including 2 with both TFMs running at once. RabbitMQ tests 4/4 per TFM in 3 of 3 runs. The net481 tests compile on Linux; their first real run is the Windows CI leg.

### Phase 2: Critical and high fixes on the current architecture ⚠️ cut short 2026-12-02

**Status:** items 1 and 2 (C3, H1) are done with regression tests (`WorkerFailureTests`). The maintainer then moved straight to Phase 3 on the same branch, so there is **no 0.46.0 release**: the next release is 1.0. The remaining items are folded into Phase 3: C4 and C1/C2 are rewritten anyway by the RabbitMQ.Client 7 transport and the scheduling redesign, and H3, M1/M2, M4, L3 and L4 are done during the worker rewrite. Item 4 below turned out not to be possible on RabbitMQ 4.4 (see C1).

Original list. Tests first, using the in-memory broker. The order follows risk.

1. **C3 poison messages.** Catch deserialization and type-resolution failures per message. Route the raw message to the `failed` queue with an error header, then ack it. Never fail the whole worker for a bad message.
2. **H1.** Isolate per-message failure. If reschedule fails, nack/requeue only that message, not the batch.
3. **C4.** `ModelPool.Return` discards closed channels. Capture `ModelPool` in a local. Retry the publish once on a fresh channel.
4. **C1 and C2, minimal fix that keeps the design.** Declare scheduled, periodic and error queues with an unlimited per-consumer prefetch (`BasicQos(0, 0)`) bounded by `x-max-length`. Set **`x-consumer-timeout`** on those queues (RabbitMQ 3.12+, queue argument or policy). Subscribe to `ModelShutdown` in the receiver and raise `Disconnected` so the coordinator restarts. Document "RabbitMQ 3.12+ required". *(The structural fix is in Phase 3.)*
5. **H3.** `JobBatch` on `AsyncLocal`, with a nesting-safe stack.
6. **M1/M2.** Create jobs with `ActivatorUtilities.CreateInstance` from the job's scope and dispose them.
7. M4, L3 and L4 quick fixes.
- **Exit criteria:** a regression test per defect. A RabbitMQ integration test proving a job scheduled 40 min ahead survives with `consumer_timeout` lowered to 1 min in the test container.

### Phase 3: Async core and RabbitMQ.Client 7 (breaking, 1.0) ✅ done 2026-12-02

**Result:** RabbitMQ.Client 7.3 on **RabbitMQ 4.4+, quorum queues only**; async transport contracts (`IMessageReceiver` =
`ChannelReader<RawMessage>` + `AckAsync(tag, multiple)`/`RejectAsync`); async workers (one per queue, each recovering its own
receiver with backoff, no restart-all); scheduled jobs and retries delayed by the broker (`x-opt-delivery-time`) in the queue
they run from, with no scheduled or error queues; periodic jobs defined in code and chained as delayed messages (like XactJobs);
one periodic queue instead of shards (apps with different shard counts routed copies of a run to different consumers,
which ran each run twice); batched acks (`BatchSize`, measured with the new drain benchmark); enforced explicit timeouts (H2); `JobBatch` on `AsyncLocal` with nesting (H3); mediator replaced on
`Initialize` (H4); `ActivatorUtilities` and job disposal (M1/M2); C4 (closed channels discarded, one retry); M4, L3, L4; broker
transactions removed; `ConfigureAwait(false)` enforced by CA2007 in library code. Breaking changes are listed in `CHANGELOG.md`.
Tests: 66 unit tests (new: `SchedulingTests`, `JobLifecycleTests`, `WireFormatTests`) and 8 RabbitMQ tests (new: delivery time, an app without periodic jobs not consuming them,
periodic runs with three apps, removed and changed periodic definitions, closed-channel recovery), all green on net10.0 and
net11.0 against RabbitMQ 4.4.

How it got there: the first version used TTL/dead-letter delay tiers (1m…1d) for scheduled jobs and held, periodically
refreshed periodic definitions (decision D2). The maintainer called both a hack. The delayed-message-exchange plugin turned
out to be archived (September 2026), and RabbitMQ 4.4 (October 2026) added delayed delivery to quorum queues. Measured on 4.4
with RabbitMQ.Client 7.3: messages arrive in delivery-time order (no head-of-line blocking), about 3 ms late; past times are
delivered at once; 100,000 delayed messages took about 19 MB of broker memory and none arrived early. Classic queues ignore the
header. So 1.0 requires 4.4 and quorum queues, and doesn't keep 0.4x queues (maintainer decision 2026-12-02).

Batching: the drain benchmark (20,000 no-op jobs, one worker x 4, RabbitMQ 4.4 in Docker on the same 4-vCPU machine):
batch 1 ran 505 jobs/s, 8 ran 2,950, 50 ran 16,300, 200 ran 38,100, 1000 ran 64,700. At the same prefetch, acking each job on
its own instead of together cost about a quarter of the throughput (200: 31,600 vs 41,400; 1000: 48,400 vs 66,800) and
doubled the client CPU per job. Default 200 for immediate workers; long-running workers hold twice their parallelism.

Deviations from the original text below:
- **No automatic recovery.** Both connections have the library's recovery off; workers re-create receivers themselves
  (a lost receiver completes its message channel with `ReceiverLostException`). Simpler to reason about than recovered
  channels with remapped delivery tags, and it also covers consumer cancellation, which recovery doesn't.
- **Quorum queues only, no migration from 0.4x queues** (see above).
- **Timeouts are enforced only for jobs with an explicit timeout.** Enforcing the 5 s default would abandon and retry
  every sync job that takes longer than 5 s, which used to work.
- **Static API kept as is** (D6): `Job<T,A>.Publish` stays on `MassiveJobsMediator.DefaultInstance`, no `MassiveJobs.Current` rename.

Original plan:

RabbitMQ.Client 7 removed the sync `IModel` API, so the transport abstraction has to go async. Do the core at the same time.

- New transport contracts (async, `CancellationToken` everywhere):
  `IMessagePublisher.PublishAsync(string routingKey, IReadOnlyList<RawMessage>, CancellationToken)`, an `IMessageReceiver` built on `ChannelReader<RawMessage>` or an async callback, `AckAsync`/`NackAsync`, and `IAsyncDisposable`.
- RabbitMQ: `IConnection`/`IChannel`, `AsyncEventingBasicConsumer`, publisher confirms through `CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true)`. Use automatic recovery on both connections instead of the hand-rolled consumer reconnect, and keep the coordinator only for topology re-checks. Optionally support quorum queues (`QueueType = Classic | Quorum` setting).
- Workers: replace `Thread` + `AutoResetEvent` + `Parallel.ForEach` with one `Channel<T>` per worker and N async consumers (`MaxDegreeOfParallelismPerWorker`). Await job tasks directly; no sync-over-async.
- **Real timeouts (H2):** a linked CTS plus `Task.WaitAsync(timeout)`. A job that doesn't stop counts as failed and is retried, while its task is abandoned and logged. Document that cooperative cancellation is required for true termination.
- **Golden wire-format fixtures** ✅ (`MassiveJobs.Core.Tests/WireFormat/v0.45.1.json`, generated with the real 0.45.1 NuGet package). Every published message shape deserializes and re-serializes to identical bytes.
- **Binary serializer removed** ✅ (M9, maintainer decision 2026-12-02). JSON is the only wire format.
- **Scheduling redesign (C1/C2, structural)**, decision D2: **superseded**, see the Phase 3 result (native delayed delivery). Text as first decided: TTL/DLX delay tiers. Refinement while designing: scheduled and error (retry) queues use the tiers as described below. **Periodic** queues don't, because their de-duplication (one live definition per group key; app restarts mustn't add a second; `CancelPeriodic` must win) needs every definition to stay in the periodic queue where the single active consumer sees it. If definitions travelled through delay queues, a worker restart would lose that state, and a cancelled job could come back. Instead the periodic worker keeps holding its (few) definitions, and **refreshes** each one before `consumer_timeout` can hit: it re-publishes the unchanged message to its own queue with a refresh header and acks the old delivery (`PeriodicRefreshInterval`, default 10 min). Receivers also watch channel shutdown and consumer cancellation and restart only their own worker. Original text: **don't hold deliveries**. A scheduled worker consumes a message, and if it isn't due within a short horizon (for example 60 s) it re-publishes the message to a tiered delay queue (TTL + dead-letter back to the scheduled queue, buckets such as 1 m / 10 m / 1 h / 6 h) and acks immediately. Only near-due jobs stay in memory. Periodic jobs keep single-active-consumer, with each next run published as its own delayed message. This makes RabbitMQ the source of truth, removes the prefetch and timeout limits, and makes restarts cheap. Alternative: the RabbitMQ delayed-message-exchange plugin. It's simpler but needs a plugin, which managed brokers may not offer.
- Remove the static mediator from the core path (H4). `IJobPublisher` is the DI-first API. Keep `Job<T,A>.Publish(...)` statics as a thin facade over an ambient `MassiveJobs.Current` that the host sets, marked `[Obsolete]`-candidate in docs.
- Add `PublishAsync` APIs. Keep sync `Publish` for .NET Framework and simple apps as a documented wrapper.

### Phase 4: API and operational modernization (1.0) 🚧 in progress

Rewritten 2026-12-02 for the decisions of Phase 3: 1.0 breaks freely, RabbitMQ 4.4+, quorum queues, no 0.4x queues.
Already done by Phase 3: stats queue removed, `WorkerType` internal and spelled `Immediate` (L2), quorum queues (M7);
the connection handling of M3 was rewritten (verify and close). Order of work: registry, time, configuration and
hosting, failed jobs, observability, trimming.

- **Job registry (H5)** ✅. Jobs are registered in code at startup: `WithJob<TJob>(tag)`, `WithJobsFromAssembly(assembly)`,
  `[JobTag("...")]`. The registry lives in each app's DI, built from its own code, like the periodic definitions; nothing is
  stored in the broker. A message carries the job's tag (the AMQP `type` property); the args type follows from the job
  (`JobAsync<TJob, TArgs>`), so the body no longer names .NET types. Only registered jobs run; there is no opt-out. Default
  tag: the attribute, else the type's full name without the assembly (explicit tags are recommended: the tag is a contract
  with the messages waiting in the queues). Duplicate tags, or one job under two tags, fail at startup. Publishing an
  unregistered job throws. Periodic jobs are `[PeriodicJob]` attributes on the job class (like XactJobs), defined
  wherever the class is registered; `WithPeriodicJob` was removed (maintainer decision 2026-12-02).
  **Unknown tags during rolling deploys** (maintainer requirement): an app that receives a tag it doesn't know (a newer
  version's job) doesn't fail it at once. It republishes the message unchanged, delayed (5 s, growing to 1 min), with a
  `massivejobs-unknown-since` header, and acks the original; once the tag has been unknown longer than
  `UnknownJobTimeout` (default 30 min) the message goes to the failed queue. Republish, not reject/requeue (a tight loop,
  and the quorum delivery limit). Doesn't count as a retry. A body that can't be read still goes to the failed queue at
  once (C3). The periodic worker drops runs with an unknown tag, like runs of undefined ids. Wire format changes on purpose:
  the 0.45.1 fixtures are replaced by 1.0 fixtures.
- **Time** ✅. Every clock read and wait in Core goes through the `TimeProvider` in DI (`TryAddSingleton(TimeProvider.System)`):
  publisher (`runIn`, retry times; exposed as `IJobPublisher.TimeProvider`), job timeouts, `AckBatcher`, worker restart
  backoff, unknown-tag delays, periodic worker and seeder, in-memory delayed delivery. The RabbitMQ broker had none.
  `Microsoft.Bcl.TimeProvider` for netstandard2.0. The slow unit tests moved to `FakeTimeProvider` (core suite 39 s → 9 s
  per TFM); the rest of Phase 5 builds on it.
- **Configuration** ✅. `services.AddMassiveJobs(o => …)` (Core, namespace `Microsoft.Extensions.DependencyInjection`, like
  XactJobs' `AddXactJobs`) returns a `MassiveJobsBuilder` (`WithJob…`, `UseInMemoryBroker`); `UseRabbitMq(o => …)` in the
  RabbitMQ package. `MassiveJobsOptions` and `RabbitMqOptions` (renamed from `…Settings`) are `IOptions<T>`, bindable from configuration (POCOs; the app brings the binder),
  with `IValidateOptions` validators that report every problem at once. `MassiveJobsMediator.Initialize` resolves the
  options, the registries and the broker, so invalid options, a bad registration or a missing broker fail at start (the
  hosted service calls it). `RabbitMqOptions.ConnectionString` (AMQP URI) or the properties, not both (M8; the guest
  defaults stay: RabbitMQ accepts guest only from localhost). `Core.Hosting` and `RabbitMqBroker.Hosting` folded into Core
  and RabbitMqBroker: 2 packages. `JobsBuilder` removed. Tests: a real host (`HostingTests`), configuration binding,
  validation, connection strings.
- **Graceful stop** ✅. Stopping takes no new jobs and lets the running ones finish, like XactJobs: for
  `MassiveJobsOptions.ShutdownTimeout` (default 20 s, so that with the 5 s below it fits the host's default 30 s) or until
  the host's stop token is cancelled. Then the jobs still running are cancelled and the workers wait at most 5 s more
  (`Worker.JobCancellationTimeout`); a job that ignores cancellation is left behind with its message unacknowledged.
  A job cancelled by the shutdown isn't a failure whatever it throws (no retry counted; the message is redelivered).
  Received messages that weren't started are redelivered when the receiver closes. Dispose (coordinator, mediator)
  cancels at once. Found on the way: the runner disposed a job with an explicit timeout while it was still running when
  the worker stopped. Tests on the fake clock (`ShutdownTests`) plus a real host (`HostingTests`).
- **Failed jobs** ✅. `IFailedJobs` (`CountAsync`, `PeekAsync`, `RequeueAsync(filter)`, `PurgeAsync(filter)`) over the failed
  queue (M6), on a broker-side `IQueueBrowser` (in-memory; RabbitMQ with `basic.get` on its own connection). Requeue follows
  XactJobs' retry from the history: the job starts over (fresh retry count, runs now), a periodic run runs once as an
  ordinary job; a message the app can't read goes back unchanged to its original queue (`massivejobs-original-queue`, or the
  broker's `x-first-death-queue`). The whole queue is taken before anything is published, so a requeued job that fails
  again at once isn't picked up by the same call (and RabbitMQ's ready count lags after a browse, so it can't bound one).
  The failed queue has `x-delivery-limit = -1`: measured, the default limit dropped a job after about 20 peeks.
  `MaxRetries` and `LongRunningThreshold` are options (M5); `MaxRetries` now means retries (it was one short). Found on the
  way: a job out of retries was published to the failed queue delayed until its next retry time.
- **Observability:** `ActivitySource("MassiveJobs")` with W3C trace context in message headers; `Meter("MassiveJobs")`
  (published, succeeded, failed, retried, unknown-tag delays, duration); source-generated `LoggerMessage` logging (L1);
  health checks for the broker connection and the workers.
  Traces and metrics ✅, following XactJobs (`XactJobsTracing`, `XactJobsMetrics`): one root Consumer activity per run,
  linked to the publisher's `traceparent` header; metric names in `MassiveJobsTelemetry`'s docs. Drain benchmark unchanged
  without listeners (42,000 jobs/s median).
  Health check ✅: `MassiveJobsHealthCheck` over the workers' receivers (healthy, degraded while reconnecting, unhealthy
  after 1 min). Only the HealthChecks abstractions (registering needs the app's `AddHealthChecks()`). The publisher's
  connection isn't checked: it connects on demand.
  Logging ✅ (L1): every message is a `[LoggerMessage]` method of an internal `Log` class per assembly, with stable event
  ids; the last interpolated messages (`SafeDispose`) are gone.
- **Cleanup ✅:** classes not designed for inheritance sealed, reflection and helper classes internal. Nullable reference
  types enabled for both libraries (`Directory.Build.props`), 192 warnings resolved by annotating what can be null, not by
  suppressing; `NotNullWhen` is defined internally for netstandard2.0 (`NullableAttributes.cs`, now `CodeAnalysisAttributes.cs`). The four `Perform`
  delegates became one. Drain benchmark unchanged (41,500 jobs/s median).
- **Source generator, trimming and Native AOT ✅** (brought into 1.0, maintainer decision 2026-12-02, so the API could still
  change): no reflection path is left, instead of annotating one with `[RequiresUnreferencedCode]`.
  `MassiveJobs.Core.Generators` (packed into the Core package) lists each project's `Job`/`JobAsync` classes for
  `WithJobsFromAssembly` and writes the invokers of plain classes passed to `WithJob<T>()` (or any type parameter marked
  `[JobTypeArgument]`); what can't be a job is a compile error (MJ0001–MJ0006). Decisions: generator only (no reflection
  fallback; a job the generator didn't see fails at registration); plain jobs are found from `WithJob<T>()` calls, not by
  scanning every class with a `Perform`. `DefaultSerializer` writes the envelope itself (byte-identical, the 1.0 fixtures
  pass) and takes the arguments' metadata from `MassiveJobsOptions.JsonTypeInfoResolver`, checked at start. Both libraries
  are `IsAotCompatible`; `MassiveJobs.AotSmoke` is published with Native AOT in CI (trimmed locally: no clang here).
  Drain benchmark unchanged (master 40,300–41,900 vs 42,200–43,200 jobs/s median, side by side), 3% less allocated per job.

### Phase 5: Test suite

Rewritten 2026-12-02: no 0.4x compatibility to test, RabbitMQ 4.4+ quorum queues only.

- Unit tests on `FakeTimeProvider` on all TFMs, no real-time waits. Target under 10 s total. Started in Phase 4: the
  scheduling, timeout, unknown-tag and publisher tests run on it (`InMemoryTestBase.UseFakeTime`).
- Golden wire-format fixtures for the 1.0 envelope (added with the registry in Phase 4).
- RabbitMQ integration tests on **Testcontainers** (`Testcontainers.RabbitMq`) against RabbitMQ 4.4+. Scenarios: broker restart,
  channel kill, consumer cancellation, poison message, unknown tag during a "rolling deploy" (two apps, different registries),
  periodic failover between apps.
- A hosting test with two hosts in one process (H4 regression).
- Coverage gate in CI (start at the current level, ratchet up).

### Phase 6: Docs, samples, release

- README rewritten for the 1.0 API: quick start with Worker Service, ASP.NET Core minimal API, and .NET Framework 4.8.1 console. Supported matrix (TFMs, RabbitMQ 4.4+).
- `samples/`: `WorkerService`, `AspNetCore`, `NetFramework481` (SDK-style project), and a `docker-compose.yml` for RabbitMQ.
  Not done: the stale `Examples/` was deleted on 2026-12-03 without a replacement in this repo.
- `CHANGELOG.md` and `docs/MIGRATING-0.4x-to-1.0.md` (API changes, RabbitMQ 4.4, job registration, periodic jobs in code; 0.4x and 1.0 don't share queues: drain the old ones first).
- Release workflow: tag → pack → push to NuGet with trusted publishing or an API key secret (needs the NuGet ownership decision D4).

## 5. Decisions needed from the maintainer

| # | Question | Recommendation |
|---|---|---|
| D1 | ~~Keep a `netstandard2.0` asset?~~ | **Decided 2026-12-01:** keep `netstandard2.0`; drop net8/net9 |
| D2 | ~~Scheduling design for 1.0~~ | **Decided 2026-12-02, revised the same day:** RabbitMQ 4.4 delayed delivery in quorum queues; periodic jobs defined in code and chained (first decision, TTL/DLX delay tiers, replaced; see Phase 3) |
| D3 | ~~Test framework~~ | **Done in Phase 1:** stayed on MSTest, upgraded to 4.x |
| D4 | NuGet package IDs `MassiveJobs.*` and the GitHub origin belong to `enadzan`. Publish under the same IDs (need owner rights) or new IDs? | Same IDs if ownership can be shared, otherwise a new prefix |
| D5 | Revive the SQL Server broker (deleted in `e77c2fc`)? | Not for 1.0. Reconsider once the async transport contract is stable |
| D6 | ~~Keep the static `Job<T,A>.Publish` API in 1.0?~~ | **Decided 2026-12-02:** keep as a thin facade over an ambient instance, steer docs to `IJobPublisher` |

## 6. Suggested order of work

1. Phase 0 + Phase 1 (one PR each). Low risk and unblocks everything else.
2. ~~Phase 2 → release **0.46.0**~~ Cut short: C3/H1 done, the rest folded into Phase 3. No 0.46.0; the next release is 1.0 (its notes must also cover the unreleased 2023 breaking changes).
3. Golden wire-format fixtures (from Phase 5) **before** starting Phase 3. ✅ Done 2026-12-02.
4. Phase 3 (largest, split into transport, workers, scheduling and statics PRs) → Phase 4 → rest of Phase 5 → Phase 6 → **1.0.0**.
