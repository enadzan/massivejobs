---
title: Testing
description: Run your jobs in tests with the in-memory broker, and test scheduled jobs, retries and periodic jobs on a fake clock, in milliseconds.
---

## The in-memory broker

`UseInMemoryBroker()` replaces RabbitMQ with queues in the test's process. Jobs are published, routed, retried and
delayed as on RabbitMQ, but nothing leaves the process.

```csharp
var services = new ServiceCollection();
services.AddLogging();
services.AddSingleton<IOrderStore>(orders);       // whatever your jobs need
services.AddMassiveJobs()
    .WithJobsFromAssemblyOf<SendInvoice>()
    .UseInMemoryBroker();

await using var provider = services.BuildServiceProvider();

var jobs = MassiveJobsMediator.Initialize(provider);
await jobs.StartAsync();
try
{
    await jobs.PublishAsync<SendInvoice, int>(42);

    await WaitUntil(() => orders.Get(42).InvoiceSent);
}
finally
{
    await jobs.StopAsync();
    MassiveJobsMediator.Deinitialize();
}
```

`MassiveJobsMediator` is an `IJobPublisher` too, so tests can publish without a scope. The jobs run on other threads:
wait for their effect with a timeout (a loop that checks a condition), not a fixed sleep.

`MassiveJobsMediator.Initialize` sets the static instance the static `PublishAsync`/`Publish` methods use, so tests that start
MassiveJobs this way can't run in parallel with each other.

## Fake time

MassiveJobs reads the clock and waits only through the `TimeProvider` in DI: scheduled jobs, retries, timeouts, periodic
runs, the in-memory broker's delays. Register a `FakeTimeProvider` (package `Microsoft.Extensions.TimeProvider.Testing`)
and move time yourself:

```csharp
var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero));
services.AddSingleton<TimeProvider>(time);
services.AddMassiveJobs().WithJobsFromAssemblyOf<RemindAbandonedCart>().UseInMemoryBroker();

// ...start as above

await jobs.PublishAsync<RemindAbandonedCart, int>(7, TimeSpan.FromMinutes(15));

time.Advance(TimeSpan.FromMinutes(14));
Assert.IsFalse(reminders.Sent(7));                      // not due yet

time.Advance(TimeSpan.FromMinutes(1));
await WaitUntil(() => reminders.Sent(7));              // due: it runs
```

A delay starts when its message reaches the broker. Advance the clock only after that: for a job you published, once
`PublishAsync` returned; for a retry, once the failed run is over (wait for it, e.g. for the job's own record of the
attempt). Time advanced before a timer exists doesn't count for it.

The same works for retries (advance past the backoff), job timeouts and [periodic jobs](../periodic-jobs/) (advance to the
next run time).

## Code that publishes with the static API

Code that calls `SendWelcomeEmail.PublishAsync(...)` needs no publisher passed in, and its test needs no broker either.
Run it inside a [`JobBatch`](../jobs/#several-jobs-together) with a fake `IJobPublisher`: the static methods add their
jobs to the batch, and the batch hands them to the fake when it ends.

```csharp
public class FakeJobPublisher : IJobPublisher
{
    public List<JobInfo> Jobs { get; } = new();

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public Task PublishAsync(IEnumerable<JobInfo> jobs, CancellationToken cancellationToken = default)
    {
        Jobs.AddRange(jobs);
        return Task.CompletedTask;
    }

    public void Publish(IEnumerable<JobInfo> jobs) => Jobs.AddRange(jobs);

    public void Dispose() { }
}
```

```csharp
var publisher = new FakeJobPublisher();

await JobBatch.DoAsync(() => customers.RegisterAsync(customer), publisher);

var job = publisher.Jobs.Single();
Assert.AreEqual(typeof(SendWelcomeEmail), job.JobType);
Assert.AreEqual(customer.Id, job.Args);
```

The batch flows with the test's `async` calls, so tests that do this can run in parallel: nothing static is set. A job
published with `runIn` is due at the fake's `TimeProvider` time plus the delay: give it a `FakeTimeProvider` to check
`RunAtUtc` exactly. Jobs published with an explicit `IJobPublisher` inside the batch reach the fake too. What differs
from running without a batch:

- The fake gets all the jobs in one call, when the code under test returns.
- If the code under test throws, the batch publishes nothing, while without a batch the jobs published before the
  exception would have gone out.
- A job published by a task that outlives the call (fire and forget) misses the batch and goes to the static instance,
  which throws if nothing initialized it.

## Testing a job on its own

A job is a class: construct it with fakes and call `PerformAsync` (or `Perform`). That covers its logic; the in-memory broker covers its
registration, arguments and wiring.
