using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using MassiveJobs.Core;
using MassiveJobs.Core.Memory;
using MassiveJobs.RabbitMqBroker;

namespace MassiveJobs.Benchmarks
{
    /// <summary>
    /// drain: publishes a backlog of jobs that do nothing with the workers stopped, then starts the workers and measures
    /// how fast they empty it. For comparing commits on the same machine, not for comparing with other libraries.
    /// </summary>
    public static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            var options = Options.Parse(args);
            if (options == null)
            {
                Console.WriteLine(Options.Usage);
                return 1;
            }

            Console.WriteLine($"drain: {options.Jobs} jobs, {options.Runs} runs, broker {(options.RabbitMq ? "RabbitMQ" : options.Redis ? "Redis" : "in-memory")}, " +
                              $"{options.Workers} workers x parallelism {options.Parallelism}" +
                              (options.BatchSize.HasValue ? $", batch size {options.BatchSize}" : ", default batch size"));

            var results = new List<Result>();

            for (var run = 0; run <= options.Runs; run++)
            {
                var result = await DrainAsync(options).ConfigureAwait(false);
                var label = run == 0 ? "warm-up" : $"run {run}";
                Console.WriteLine($"{label,-8} {result}");
                if (run > 0) results.Add(result);
            }

            var best = results.OrderByDescending(r => r.JobsPerSecond).First();
            var median = results.OrderBy(r => r.JobsPerSecond).ElementAt(results.Count / 2);
            Console.WriteLine($"{"median",-8} {median}");
            Console.WriteLine($"{"best",-8} {best}");

            return 0;
        }

        private static async Task<Result> DrainAsync(Options options)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.AddFilter(level => level >= LogLevel.Warning).AddSimpleConsole());
            services.AddSingleton(new DrainCounter());

            var builder = services
                .AddMassiveJobs(jobs =>
                {
                    jobs.NamePrefix = "bench.";
                    jobs.ImmediateWorkersCount = options.Workers;
                    jobs.MaxDegreeOfParallelismPerWorker = options.Parallelism;
                    jobs.MaxQueueLength = QueueLength.NoLimit;
                    BenchmarkOptions.Apply(jobs, options);
                })
                .WithJob<NoopJob>("noop");

            var messages = new InMemoryMessages();
            if (options.RabbitMq)
            {
                builder.UseRabbitMq(s => s.VirtualHost = options.VirtualHost);
            }
            else if (options.Redis)
            {
                builder.UseRedis();
            }
            else
            {
                builder.UseInMemoryBroker(messages);
            }

            var provider = services.BuildServiceProvider();
            try
            {
                MassiveJobsMediator.Initialize(provider);

                var counter = provider.GetRequiredService<DrainCounter>();
                counter.Reset(options.Jobs);

                // Publish the backlog in chunks, as one app would.
                var publisher = provider.GetRequiredService<IJobPublisher>();
                const int chunk = 1000;
                for (var published = 0; published < options.Jobs; published += chunk)
                {
                    var count = Math.Min(chunk, options.Jobs - published);
                    var jobs = Enumerable.Range(0, count).Select(_ => JobInfo.For<NoopJob, VoidArgs>(null)).ToList();
                    await publisher.PublishAsync(jobs).ConfigureAwait(false);
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                var process = Process.GetCurrentProcess();
                var cpuBefore = process.TotalProcessorTime;
                var allocatedBefore = GC.GetTotalAllocatedBytes(true);
                var gen0Before = GC.CollectionCount(0);
                var stopwatch = Stopwatch.StartNew();

                var coordinator = provider.GetRequiredService<IWorkerCoordinator>();
                await coordinator.StartAsync().ConfigureAwait(false);

                var finished = await Task.WhenAny(counter.All.Task, Task.Delay(TimeSpan.FromMinutes(5))).ConfigureAwait(false);

                // From the first completed job to the last, timed in the jobs themselves: the workers' start (connecting,
                // declaring) isn't part of the drain, and an awaiting thread may resume late on a busy thread pool.
                var elapsed = counter.Elapsed;

                process.Refresh();
                var cpu = process.TotalProcessorTime - cpuBefore;
                var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
                var gen0 = GC.CollectionCount(0) - gen0Before;

                if (finished != counter.All.Task)
                {
                    throw new TimeoutException($"Drain didn't finish: {counter.Completed}/{options.Jobs} jobs ran");
                }

                await coordinator.StopAsync().ConfigureAwait(false);

                return new Result(options.Jobs - 1, elapsed, cpu, allocated, gen0);
            }
            finally
            {
                MassiveJobsMediator.Deinitialize();
                await provider.DisposeAsync().ConfigureAwait(false);
                messages.Dispose();
            }
        }
    }

    // Async, like most real jobs (they do I/O), and finishes synchronously: the drain measures the library's overhead
    // (queues, workers, acks). A sync Job<…> also pays for the thread pool hop that makes its timeout enforceable.
    public sealed class NoopJob : JobAsync<NoopJob>
    {
        private readonly DrainCounter _counter;

        public NoopJob(DrainCounter counter)
        {
            _counter = counter;
        }

        public override Task PerformAsync(CancellationToken cancellationToken)
        {
            _counter.Increment();
            return Task.CompletedTask;
        }
    }

    public sealed class DrainCounter
    {
        private int _completed;
        private int _expected;

        private long _firstAt;
        private long _lastAt;

        public TaskCompletionSource<bool> All { get; private set; }

        public TimeSpan Elapsed => TimeSpan.FromSeconds((double)(_lastAt - _firstAt) / Stopwatch.Frequency);

        public int Completed => Volatile.Read(ref _completed);

        public void Reset(int expected)
        {
            _completed = 0;
            _expected = expected;
            All = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Increment()
        {
            var value = Interlocked.Increment(ref _completed);
            if (value == 1) _firstAt = Stopwatch.GetTimestamp();
            if (value == _expected)
            {
                _lastAt = Stopwatch.GetTimestamp();
                All.TrySetResult(true);
            }
        }
    }

    internal sealed class Result
    {
        private readonly int _jobs;
        private readonly TimeSpan _elapsed;
        private readonly TimeSpan _cpu;
        private readonly long _allocated;
        private readonly int _gen0;

        public Result(int jobs, TimeSpan elapsed, TimeSpan cpu, long allocated, int gen0)
        {
            _jobs = jobs;
            _elapsed = elapsed;
            _cpu = cpu;
            _allocated = allocated;
            _gen0 = gen0;
        }

        public double JobsPerSecond => _jobs / _elapsed.TotalSeconds;

        public override string ToString()
        {
            return $"{JobsPerSecond,10:N0} jobs/s  {_elapsed.TotalMilliseconds,8:N0} ms  " +
                   $"CPU {_cpu.TotalMilliseconds * 1000 / _jobs,6:N1} µs/job  " +
                   $"{_allocated / 1024.0 / _jobs,6:N2} KB/job  gen0 {_gen0}";
        }
    }

    internal sealed class Options
    {
        public const string Usage =
            "usage: drain [--jobs N] [--runs N] [--rabbitmq | --redis] [--vhost NAME] [--workers N] [--parallelism N] [--batch-size N]";

        // 100,000 jobs: shorter drains (a few hundred ms) vary 20-30% between runs on RabbitMQ.
        public int Jobs { get; private set; } = 100_000;
        public int Runs { get; private set; } = 3;
        public bool RabbitMq { get; private set; }

        public bool Redis { get; private set; }
        public string VirtualHost { get; private set; } = "massivejobs.tests";
        // The library's defaults (MassiveJobsOptions.ImmediateWorkersCount, MaxDegreeOfParallelismPerWorker).
        public int Workers { get; private set; } = 4;
        public int Parallelism { get; private set; } = 1;
        public int? BatchSize { get; private set; }

        public static Options Parse(string[] args)
        {
            var options = new Options();
            var i = 0;
            if (i < args.Length && args[i] == "drain") i++;

            for (; i < args.Length; i++)
            {
                string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value");

                switch (args[i])
                {
                    case "--jobs": options.Jobs = int.Parse(Next()); break;
                    case "--runs": options.Runs = int.Parse(Next()); break;
                    case "--rabbitmq": options.RabbitMq = true; break;
                    case "--redis": options.Redis = true; break;
                    case "--vhost": options.VirtualHost = Next(); break;
                    case "--workers": options.Workers = int.Parse(Next()); break;
                    case "--parallelism": options.Parallelism = int.Parse(Next()); break;
                    case "--batch-size": options.BatchSize = int.Parse(Next()); break;
                    default: return null;
                }
            }

            return options;
        }
    }

    internal static class BenchmarkOptions
    {
        public static void Apply(MassiveJobsOptions jobs, Options options)
        {
            if (options.BatchSize.HasValue) jobs.BatchSize = (ushort)options.BatchSize.Value;
        }
    }
}
