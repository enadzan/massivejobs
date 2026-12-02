using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Memory;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// <see cref="MassiveJobsHealthCheck"/>: healthy while every worker consumes, degraded while one reconnects, unhealthy
    /// once it has been down for a minute.
    /// </summary>
    [TestClass]
    public class HealthCheckTests : InMemoryTestBase
    {
        private BreakableConsumer _consumer;

        [TestInitialize]
        public void Init()
        {
            UseFakeTime();
        }

        private void BuildWithBreakableConsumer(bool broken, bool startWorkers = true)
        {
            Build(services => services.AddSingleton<IMessageConsumer>(sp =>
            {
                var inner = new InMemoryMessageConsumer(sp.GetRequiredService<MassiveJobsOptions>(), Messages, sp.GetRequiredService<ILoggerFactory>());
                return _consumer = new BreakableConsumer(inner, ImmediateQueue) { Broken = broken };
            }), startWorkers);
        }

        private HealthCheckResult Check(HealthStatus failureStatus = HealthStatus.Unhealthy)
        {
            var check = ActivatorUtilities.CreateInstance<MassiveJobsHealthCheck>(Services);
            var context = new HealthCheckContext { Registration = new HealthCheckRegistration("massivejobs", check, failureStatus, null) };
            return check.CheckHealthAsync(context).GetAwaiter().GetResult();
        }

        [TestMethod]
        public void Healthy_when_every_worker_consumes()
        {
            BuildWithBreakableConsumer(broken: false);

            WaitFor(() => Check().Status == HealthStatus.Healthy, 2000);
            var result = Check();

            Assert.AreEqual(HealthStatus.Healthy, result.Status);
            Assert.AreEqual("consuming", result.Data[ImmediateQueue]);
        }

        [TestMethod]
        public void Healthy_when_the_app_runs_no_workers()
        {
            BuildWithBreakableConsumer(broken: true, startWorkers: false);

            var result = Check();
            Assert.AreEqual(HealthStatus.Healthy, result.Status);
            StringAssert.Contains(result.Description, "aren't running");
        }

        [TestMethod]
        public void Degraded_while_a_worker_reconnects_unhealthy_after_a_minute_healthy_again_once_it_consumes()
        {
            BuildWithBreakableConsumer(broken: true);
            var longRunningQueue = string.Format(Options.LongRunningQueueNameTemplate, 0);
            WaitFor(() => _consumer.Failures > 0 && (string)Check().Data[longRunningQueue] == "consuming", 2000);

            var result = Check();
            Assert.AreEqual(HealthStatus.Degraded, result.Status);
            StringAssert.Contains(result.Description, ImmediateQueue);
            Assert.AreEqual("consuming", result.Data[longRunningQueue], "the other workers are fine");

            Time.Advance(MassiveJobsHealthCheck.UnhealthyAfter - TimeSpan.FromSeconds(1));
            Assert.AreEqual(HealthStatus.Degraded, Check().Status);

            Time.Advance(TimeSpan.FromSeconds(1));
            Assert.AreEqual(HealthStatus.Unhealthy, Check().Status);
            Assert.AreEqual(HealthStatus.Degraded, Check(HealthStatus.Degraded).Status, "the registration's failure status");

            // The broker is back: the worker reconnects at its next attempt (backoff up to 1 min).
            _consumer.Broken = false;
            for (var i = 0; i < 10 && Check().Status != HealthStatus.Healthy; i++)
            {
                Time.Advance(TimeSpan.FromMinutes(1));
                WaitFor(() => Check().Status == HealthStatus.Healthy, 200);
            }

            Assert.AreEqual(HealthStatus.Healthy, Check().Status);
        }

        [TestMethod]
        public async Task Registered_with_AddHealthChecks()
        {
            Build(services => services.AddHealthChecks().AddCheck<MassiveJobsHealthCheck>("massivejobs"));

            var healthChecks = Services.GetRequiredService<HealthCheckService>();
            WaitFor(() => healthChecks.CheckHealthAsync().GetAwaiter().GetResult().Status == HealthStatus.Healthy, 2000);

            var report = await healthChecks.CheckHealthAsync();
            Assert.AreEqual(HealthStatus.Healthy, report.Entries["massivejobs"].Status);
        }

        internal sealed class BreakableConsumer : IMessageConsumer
        {
            private readonly IMessageConsumer _inner;
            private readonly string _queueName;

            public volatile bool Broken;
            public int Failures;

            public BreakableConsumer(IMessageConsumer inner, string queueName)
            {
                _inner = inner;
                _queueName = queueName;
            }

            public Task ConnectAsync(CancellationToken cancellationToken = default) => _inner.ConnectAsync(cancellationToken);

            public Task<IMessageReceiver> CreateReceiverAsync(string queueName, ReceiverOptions options, CancellationToken cancellationToken = default)
            {
                if (Broken && queueName == _queueName)
                {
                    Interlocked.Increment(ref Failures);
                    throw new InvalidOperationException("The broker is down");
                }

                return _inner.CreateReceiverAsync(queueName, options, cancellationToken);
            }

            public void Dispose() => _inner.Dispose();
        }
    }
}
