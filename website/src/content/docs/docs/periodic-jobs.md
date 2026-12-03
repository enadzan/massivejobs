---
title: Periodic jobs
description: Jobs that run on a cron schedule or an interval, defined with an attribute on the job class, safe with any number of apps.
---

Put `[PeriodicJob]` on a job class, and every app that registers the class runs it on that schedule. One app runs each
run, however many apps define it.

```csharp
// every 5 minutes, and every day at 06:00 in Sarajevo
[PeriodicJob("cleanup.sessions", 300)]
[PeriodicJob("report.daily", "0 0 6 * * ?", TimeZone = "Europe/Sarajevo")]
public class Housekeeping(AppDbContext db) : JobAsync<Housekeeping>
{
    public override Task Perform(CancellationToken cancellationToken) => ...;
}
```

There's nothing to publish: a periodic job starts when the first app that defines it starts.

## The attribute

| | |
|---|---|
| `id` | The periodic job's name: the same in every app, unique among the app's periodic jobs. |
| `cronExpression` | Six fields, with seconds first: `second minute hour day-of-month month day-of-week`. `0 */15 * * * *` is every 15 minutes, `0 0 3 * * MON-FRI` 03:00 on weekdays. |
| `intervalSeconds` | Instead of a cron expression: runs at multiples of the interval since 1970-01-01 UTC, so `60` runs at every full minute and `3600` at every full hour. |
| `TimeZone` | The cron expression's time zone: UTC if not set. IANA (`Europe/Sarajevo`) or Windows ids on .NET; only Windows ids on .NET Framework. |
| `Config` | A string passed to the job's argument. The job then takes a string: `JobAsync<TJob, string>`. |
| `TimeoutMs` | The job's timeout, as when publishing it. 10 s or more runs it in the long-running queues. |

A class can have several attributes, e.g. one per config:

```csharp
[PeriodicJob("sync.eu", "0 */10 * * * *", Config = "eu")]
[PeriodicJob("sync.us", "0 */10 * * * *", Config = "us")]
public class SyncRegion(IRegionSync sync) : JobAsync<SyncRegion, string>
{
    public override Task Perform(string region, CancellationToken cancellationToken) => sync.RunAsync(region, cancellationToken);
}
```

Invalid attributes (a bad cron expression, an unknown time zone, a `Config` on a job without a string argument, a
duplicate id) fail at startup.

In a time zone with daylight saving time, the expression matches the zone's local times, like Hangfire and Quartz.NET:

- **Clocks go forward:** the local times they skip run once, at the end of the gap. A job at 02:30 runs at 03:00 that day.
- **Clocks go back:** a local time that occurs twice runs the first time. If the expression has an interval in its
  seconds, minutes or hours (`*/15`, `1-3`), it runs both times, so the interval goes on: `0 */30 * * * *` still runs
  every 30 minutes.

## How it runs

Each run is a message in the **periodic queue**, delivered by RabbitMQ at the run's time. The app consuming the queue
publishes the next run, then the job (an ordinary job, retried if it fails), then acknowledges the run. Between runs no app
holds anything.

- **One consumer at a time.** The periodic queue has a single active consumer: of the apps that define periodic jobs,
  one gets the runs, and another takes over if it goes away.
- **Same run times everywhere.** Run times depend only on the schedule, never on when an app started, so every app computes
  the same ones. Every app with workers also checks every minute (`PeriodicSeedInterval`) that the next run of each of its
  periodic jobs is in the broker, and publishes it otherwise. The copies this makes have the same time, and the consumer
  drops all but one.
- **Late runs run once.** If no app ran for a while, the first run that comes due runs; the runs missed meanwhile are
  skipped, not caught up.

A run can happen twice after the consumer fails over (it remembers the runs it handled in memory), like any job: periodic
jobs should be idempotent too. See [Guarantees](../guarantees/).

## Changing and removing periodic jobs

A periodic job's **version** is a hash of its tag, schedule, config and timeout. Change the attribute and you have a new
version: once the new code is deployed, runs of the old version are dropped when they come due, and the chain continues
with the new one.

During a rolling deployment the old and new apps drop each other's runs; the chain comes back within a minute
(`PeriodicSeedInterval`) once one version is left. Runs in that window can be skipped.

To stop a periodic job, remove its attribute. Its pending run is dropped when it comes due.

:::caution[Every app with periodic jobs must define the same ones]
Whichever app consumes the periodic queue drops the runs of periodic jobs it doesn't define. Apps that define periodic jobs
should register the same job classes; apps that define none don't consume the queue and don't matter.
:::
