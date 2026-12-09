# MassiveJobs on Redis

Distributed background jobs for .NET, on Redis 8.8 or later.
[Docs](https://massivejobs.net/docs/redis/) ·
[Getting started](https://massivejobs.net/docs/getting-started/) ·
[Changelog](https://github.com/enadzan/massivejobs/blob/master/CHANGELOG.md)

MassiveJobs publishes jobs to Redis streams, and workers on as many machines as you like take them from there.
Scheduled jobs, retries and periodic runs wait in Redis. This package is the Redis broker; the jobs, workers and
everything else are in `MassiveJobs.Core`, which it brings with it, and work the same as on RabbitMQ
(`MassiveJobs.RabbitMqBroker`).

```csharp
public class SendWelcomeEmail(IMailer mailer) : JobAsync<SendWelcomeEmail, int>
{
    public override Task PerformAsync(int customerId, CancellationToken ct)
        => mailer.SendWelcomeAsync(customerId, ct);
}

builder.Services.AddMassiveJobs()
    .WithJobsFromAssemblyOf<Program>()
    .UseRedis(o => o.ConnectionString = builder.Configuration.GetConnectionString("Redis"));

// anywhere: now, or in an hour (Redis holds it until then)
await publisher.PublishAsync<SendWelcomeEmail, int>(customer.Id);
await publisher.PublishAsync<SendWelcomeEmail, int>(customer.Id, TimeSpan.FromHours(1));
```

- **Not in your database.** Each queue is a Redis stream that every app's workers read as one consumer group.
- **Delays live in Redis.** Scheduled jobs and retries wait in a second stream, ordered by a sorted set; the workers
  move them to their queue when they're due, by Redis' clock.
- **At least once.** A job's message stays until its job has run; a worker that dies leaves its jobs to the others
  after 30 seconds.
- **Periodic jobs in code.** `[PeriodicJob("nightly", "0 0 3 * * ?")]` on the class; one app runs each run.
- **Retries, then the failed queue.** 25 retries over about three weeks; `IFailedJobs` peeks, requeues and purges.
- **Options that change.** Bound to reloadable configuration, a new connection string applies without a restart, once
  the current connection is lost: see
  [A connection string that changes](https://massivejobs.net/docs/redis/#a-connection-string-that-changes).
- **No reflection.** A source generator registers and calls the jobs: trimming and Native AOT without warnings.

| | |
|---|---|
| Runtimes | .NET 10 and 11, and `netstandard2.0` (.NET 8 and 9, .NET Framework 4.6.2+) |
| Server | Redis 8.8 or later (MassiveJobs checks it when it connects) |
| Client | StackExchange.Redis |
| License | [MIT](https://github.com/enadzan/massivejobs/blob/master/LICENSE) |

The [Redis page](https://massivejobs.net/docs/redis/) has the connection string, the keys MassiveJobs uses, and how it
differs from RabbitMQ.
