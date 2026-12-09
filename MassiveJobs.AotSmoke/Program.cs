using System;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Serialization;

using Microsoft.Extensions.DependencyInjection;

using MassiveJobs.Core;
using MassiveJobs.RabbitMqBroker;

namespace MassiveJobs.AotSmoke
{
    public static class Program
    {
        internal static readonly CountdownEvent Done = new CountdownEvent(4);

        public static async Task<int> Main(string[] args)
        {
            var rabbitMq = Array.IndexOf(args, "--rabbitmq") >= 0;
            var redis = Array.IndexOf(args, "--redis") >= 0;

            var services = new ServiceCollection();
            services.AddLogging();

            var builder = services.AddMassiveJobs(o =>
                {
                    // On Redis each run has its own prefix: the keys stay, and messages a failed run left would count
                    // as this run's jobs. RabbitMQ keeps one, or each run would leave its queues behind.
                    o.NamePrefix = redis ? "aot-smoke." + Guid.NewGuid().ToString("N") + "." : "aot-smoke.";
                    o.JsonTypeInfoResolver = SmokeJsonContext.Default;
                })
                .WithJobsFromAssembly(typeof(Program).Assembly)
                .WithJob<PlainJob>()
                .WithJob<PlainVoidJob>();

            if (rabbitMq) builder.UseRabbitMq(o => o.VirtualHost = "massivejobs.tests");
            else if (redis) builder.UseRedis();
            else builder.UseInMemoryBroker();

            await using var provider = services.BuildServiceProvider();

            var mediator = MassiveJobsMediator.Initialize(provider);
            mediator.StartJobWorkers();

            using (var scope = provider.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<IJobPublisher>().PublishAsync(new[]
                {
                    JobInfo.For<DerivedJob, SmokeArgs>(new SmokeArgs { Name = "derived", Count = 1 }),
                    JobInfo.For<DerivedVoidJob, VoidArgs>(null),
                    JobInfo.For<PlainJob, SmokeArgs>(new SmokeArgs { Name = "plain", Count = 2 }),
                    JobInfo.For<PlainVoidJob, VoidArgs>(null)
                });
            }

            var ok = Done.Wait(TimeSpan.FromSeconds(30));
            MassiveJobsMediator.Deinitialize();

            Console.WriteLine(ok ? "OK" : $"FAILED: {Done.CurrentCount} of 4 jobs didn't run");
            return ok ? 0 : 1;
        }
    }

    public sealed class SmokeArgs
    {
        public string Name { get; set; } = "";

        public int Count { get; set; }
    }

    [JsonSerializable(typeof(SmokeArgs))]
    internal sealed partial class SmokeJsonContext : JsonSerializerContext
    {
    }

    public sealed class DerivedJob : JobAsync<DerivedJob, SmokeArgs>
    {
        public override Task PerformAsync(SmokeArgs args, CancellationToken cancellationToken)
        {
            if (args.Name == "derived" && args.Count == 1) Program.Done.Signal();
            return Task.CompletedTask;
        }
    }

    public sealed class DerivedVoidJob : Job<DerivedVoidJob>
    {
        public override void Perform() => Program.Done.Signal();
    }

    public sealed class PlainJob
    {
        public ValueTask Perform(SmokeArgs args, CancellationToken cancellationToken)
        {
            if (args.Name == "plain" && args.Count == 2) Program.Done.Signal();
            return default;
        }
    }

    public sealed class PlainVoidJob
    {
        public void Perform() => Program.Done.Signal();
    }
}
