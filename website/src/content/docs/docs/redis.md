---
title: Redis
description: Running MassiveJobs on Redis 8.8+ - the package, the connection string, the keys it uses, the server settings it needs, and how it differs from RabbitMQ.
---

MassiveJobs runs on Redis as well as on RabbitMQ: the jobs, workers, retries, periodic jobs and continuations are the
same, and only the broker changes. Install the Redis broker instead of the RabbitMQ one:

```bash
dotnet add package MassiveJobs.RedisBroker
```

```csharp
builder.Services.AddMassiveJobs()
    .WithJobsFromAssemblyOf<Program>()
    .UseRedis(o => o.ConnectionString = builder.Configuration.GetConnectionString("Redis"));
```

Without a connection string it connects to `localhost:6379`.

## Version

MassiveJobs needs **Redis 8.8 or later**, and checks it when it connects: it refuses to connect to an older server (the
app starts, but publishes fail and the workers keep restarting, logging why). It
uses `XREADGROUP … CLAIM` (Redis 8.4) to take over the jobs of an app that died, and `XNACK` (8.8) to return the jobs a
worker didn't run.

## Connecting

`ConnectionString` is a [StackExchange.Redis configuration string](https://stackexchange.github.io/StackExchange.Redis/Configuration):
the host and port, then options separated by commas.

```csharp
.UseRedis(o => o.ConnectionString = "redis.example.com:6380,user=shop,password=secret,ssl=true")
```

It's validated when the app starts; the error never shows the string, since it can hold a password.

An app opens one connection, at its first use, and shares it: publishing, the workers and
[`IFailedJobs`](../failures-and-retries/#the-failed-queue). StackExchange.Redis re-establishes it when it's lost
(a warning per server, and Information once it's back). Meanwhile publishes fail once StackExchange.Redis' timeout has
passed, the workers restart with a backoff of 1 to 60 seconds, and the [health check](../observability/#health-check)
reports them as degraded.

MassiveJobs is built for Redis Cluster too (each queue's keys share a hash tag, so they're on one node), but it's
tested on a single server.

### A connection string that changes

`RedisOptions` follows reloaded configuration, like [`RabbitMqOptions`](../rabbitmq/#hosts-and-credentials-that-change):
bind it with `BindConfiguration` and a configuration provider that reloads.

```csharp
builder.Services.AddMassiveJobs().WithJobsFromAssemblyOf<Program>().UseRedis();
builder.Services.AddOptions<RedisOptions>().BindConfiguration("Redis");
```

- **A new connection string applies once the connection is lost**: while a server is connected, the connection is kept.
  Once none is, the app connects with the new string in the background (log event 2023) and switches when that
  connection is up. Until then it keeps the old one, which StackExchange.Redis goes on reconnecting; a failed attempt is
  a warning (2024), and the next use of the connection tries again.
- **Another server** is a different set of queues: the jobs waiting on the old one (scheduled, retries, failed) stay
  there. Move the data with the server, the way you move any Redis data (e.g. a replica of the old server that you
  promote), rather than by changing the connection string while the apps run.
- **A string that fails validation** is logged (2022) and ignored: the last valid one stays.
- An app that registers a `RedisOptions` instance of its own (or an `IOptions<RedisOptions>` with `Options.Create`) keeps
  it as it is.

## The server

- **Keep the data.** A job is in Redis until it has run, and only as safe as Redis' persistence. Turn on the
  append-only file (`appendonly yes`); with the default `appendfsync everysec`, a crash of the server can lose the last
  second of jobs.
- **Don't evict.** With a `maxmemory` limit, keep the default `maxmemory-policy noeviction`: any other policy can delete a
  queue, and the jobs in it. When Redis is out of memory, publishing fails.

## The keys

Each queue (see [Queues and workers](../queues-and-workers/#the-queues); `NamePrefix` is part of its name) has these
keys, with the hash tag `{mj:queue name}`:

| Key | Type | Holds |
|---|---|---|
| `{mj:massivejobs.immediate.00}:ready` | stream | the jobs to run now; the workers read it as the consumer group `massivejobs` |
| `{mj:massivejobs.immediate.00}:delayed` | stream | scheduled jobs and retries, until they're due |
| `{mj:massivejobs.immediate.00}:schedule` | sorted set | the delayed jobs by due time |
| `{mj:massivejobs.periodic}:lease` | string | which app runs the periodic jobs (only on the periodic queue) |

To remove MassiveJobs from a server, delete the keys that start with `{mj:` (with `NamePrefix`, `{mj:shop.`).

## How it differs from RabbitMQ

- **Workers poll.** A worker with nothing to do asks for jobs after 100 ms, then less and less often, at most every
  second. Each worker also moves its queue's due jobs from the delayed stream to the ready one. A scheduled job or a retry
  can start up to about 2 seconds after its time.
- **An app that dies** leaves its jobs to the others after 30 seconds (RabbitMQ gives them back when the connection
  closes). A job that runs long isn't taken: a heartbeat every 10 seconds keeps it with the app that runs it.
- **The periodic queue has a lease**, Redis' version of RabbitMQ's single active consumer: one app runs the periodic
  jobs, the others wait. When that app stops, another takes over within about a second; when it dies, after 30 seconds.
- **The delivery limit** is the same: a job delivered 20 times without finishing (it crashes the process every time)
  goes to the failed queue.
- **`IFailedJobs` holds nothing while it reads.** Two calls at once see the same jobs: two requeues at the same time
  publish the jobs twice. Requeue from one place at a time.

## Logs

The Redis broker logs under `MassiveJobs.RedisBroker.*`, with the event ids 2001–2025: a lost connection or a failing
heartbeat as a warning (once, then at Debug until it works again), connections and the periodic lease as information.

## Running it locally

```bash
docker run -d --name redis -p 6379:6379 redis:8.12
```

Without a volume, the data goes with the container: `docker rm -fv redis`.

## Other brokers

[RabbitMQ](../rabbitmq/) 4.4 or later, with the `MassiveJobs.RabbitMqBroker` package; and in MassiveJobs.Core, the
in-memory broker (`UseInMemoryBroker()`), for [tests](../testing/) and single-process apps.
