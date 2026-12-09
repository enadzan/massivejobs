# MassiveJobs

Distributed background jobs for .NET, on RabbitMQ or Redis.
[Docs](https://massivejobs.net/docs/getting-started/) ·
[Upgrading from 0.45](https://massivejobs.net/docs/upgrading/) ·
[Changelog](https://github.com/enadzan/massivejobs/blob/master/CHANGELOG.md)

For apps that run thousands of jobs per second and don't want them in their database: MassiveJobs publishes jobs to
RabbitMQ, and workers on as many machines as you like take them from there. Scheduled jobs, retries and periodic runs
wait in the broker. If you need jobs inside your database transactions, see [XactJobs](https://xactjobs.com/).

```csharp
public class SendWelcomeEmail(IMailer mailer) : JobAsync<SendWelcomeEmail, int>
{
    public override Task PerformAsync(int customerId, CancellationToken ct)
        => mailer.SendWelcomeAsync(customerId, ct);
}

builder.Services.AddMassiveJobs()
    .WithJobsFromAssemblyOf<Program>()
    .UseRabbitMq(o => o.ConnectionString = builder.Configuration.GetConnectionString("RabbitMq"));

// anywhere: now, or in an hour (the broker holds it until then)
await publisher.PublishAsync<SendWelcomeEmail, int>(customer.Id);
await publisher.PublishAsync<SendWelcomeEmail, int>(customer.Id, TimeSpan.FromHours(1));
```

- **Not in your database.** The job traffic goes through RabbitMQ: about 100,000 no-op jobs per second on 4 vCPUs.
- **Scales out.** Every app that runs workers takes jobs from the same queues: add a machine, get more throughput.
- **Delays live in the broker.** Scheduled jobs and retries use RabbitMQ's delayed delivery in quorum queues.
- **Periodic jobs in code.** `[PeriodicJob("nightly", "0 0 3 * * ?")]` on the class; one app runs each run.
- **Retries, then the failed queue.** 25 retries over about three weeks; `IFailedJobs` peeks, requeues and purges.
- **No reflection.** A source generator registers and calls the jobs: trimming and Native AOT without warnings.
- **Observable.** OpenTelemetry traces and metrics, and a health check.
- **Or on Redis.** `MassiveJobs.RedisBroker` and `.UseRedis(…)` run the same jobs on Redis 8.8+: see
  [Redis](https://massivejobs.net/docs/redis/).

## Status

**1.4.0 is on NuGet**: the new Redis broker, `MassiveJobs.RedisBroker`; 1.3 let RabbitMQ options (credentials, hosts) change while the app runs; 1.2 renamed `JobAsync`'s method to `PerformAsync`; 1.1 added periodic jobs that don't overlap, retries per job, and continuations. 1.0 was a breaking release from 0.45.1 (2021): it needs **RabbitMQ 4.4+**, declares new (quorum)
queues, and registers jobs in code; the 0.4x README is in the git history. Within 1.x, semantic versioning: the message
format is a contract, so apps of different 1.x versions share queues during a rolling deployment. See [CHANGELOG.md](https://github.com/enadzan/massivejobs/blob/master/CHANGELOG.md) and [Upgrading from 0.45](https://massivejobs.net/docs/upgrading/).

| | |
|---|---|
| Packages | `MassiveJobs.Core`, `MassiveJobs.RabbitMqBroker`, `MassiveJobs.RedisBroker` |
| Runtimes | .NET 10 and 11, and `netstandard2.0` (.NET 8 and 9, .NET Framework 4.6.2+) |
| Broker | RabbitMQ 4.4 or later, or Redis 8.8 or later |
| License | [MIT](https://github.com/enadzan/massivejobs/blob/master/LICENSE); the cron parser is modeled on the Spring Framework's ([Apache 2.0](https://github.com/enadzan/massivejobs/blob/master/LICENSE-APACHE-2.0.txt)) |

## Building

```bash
dotnet build MassiveJobs.slnx
dotnet test MassiveJobs.Core.Tests
```

[AGENTS.md](https://github.com/enadzan/massivejobs/blob/master/AGENTS.md) has the full build, the RabbitMQ and Redis integration tests, the benchmark and the architecture.
The website is in [`website/`](https://github.com/enadzan/massivejobs/blob/master/website/README.md).
