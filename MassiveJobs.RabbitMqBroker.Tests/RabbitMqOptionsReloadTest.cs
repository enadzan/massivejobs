using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core;

namespace MassiveJobs.RabbitMqBroker.Tests
{
    /// <summary>
    /// Reloaded RabbitMqOptions (rotated credentials, new hosts), as reloaded configuration would change them: through
    /// the options' change token, factory and validation.
    /// </summary>
    [TestClass]
    public class RabbitMqOptionsReloadTest
    {
        private const string VirtualHost = "massivejobs.tests";

        private const int OptionsChanged = 1013;
        private const int InvalidOptionsIgnored = 1014;
        private const int Connected = 1003;

        private const string Publisher = "MassiveJobs.RabbitMqBroker.RabbitMqMessagePublisher";
        private const string Browser = "MassiveJobs.RabbitMqBroker.RabbitMqQueueBrowser";

        private static readonly RawMessage[] Message = { new RawMessage { TypeTag = "t", Body = new byte[] { 1 }, IsPersistent = false } };

        [TestMethod]
        public async Task New_credentials_apply_to_the_next_connection()
        {
            await using var app = new App(new RabbitMqOptions { VirtualHost = VirtualHost, Password = "wrong" });

            var refused = await Assert.ThrowsAsync<Exception>(() => app.PublishAsync(), "the wrong password");
            Assert.IsNotInstanceOfType<OptionsValidationException>(refused);

            // Invalid options don't throw into the reload; they're logged at once and ignored, and the last valid ones
            // (still the wrong password) stay.
            app.Source.Reload(new RabbitMqOptions { VirtualHost = VirtualHost, HostNames = new[] { " " } });
            var stillRefused = await Assert.ThrowsAsync<Exception>(() => app.PublishAsync(), "the last valid options");
            Assert.IsNotInstanceOfType<OptionsValidationException>(stillRefused);
            await Assert.ThrowsAsync<Exception>(() => app.PublishAsync());
            Assert.AreEqual(1, app.Logged(InvalidOptionsIgnored), "logged at the reload");

            // The right credentials: the next connection works.
            app.Source.Reload(new RabbitMqOptions { VirtualHost = VirtualHost });
            await app.PublishAsync();
            Assert.AreEqual(1, app.Logged(Connected, Publisher));

            // New credentials only: the open connection is kept.
            app.Source.Reload(new RabbitMqOptions { VirtualHost = VirtualHost, Password = "wrong" });
            await app.PublishAsync();
            Assert.AreEqual(1, app.Logged(Connected, Publisher), "the same connection");

            await app.PurgeAsync();
        }

        [TestMethod]
        public async Task Reloaded_hosts_apply_to_the_next_connection()
        {
            await using var app = new App(new RabbitMqOptions { VirtualHost = VirtualHost, HostNames = new[] { "localhost" } });
            await app.PublishAsync();

            // Same values again (an unrelated configuration reload): nothing changes.
            app.Source.Reload(new RabbitMqOptions { VirtualHost = VirtualHost, HostNames = new[] { "localhost" } });
            await app.PublishAsync();
            Assert.AreEqual(0, app.Logged(OptionsChanged));

            // Another host, and another virtual host (one that doesn't exist): the next connection (the queue browser's
            // first) uses them, and is refused. The publisher's open connection is kept.
            app.Source.Reload(new RabbitMqOptions { VirtualHost = "massivejobs.elsewhere", HostNames = new[] { "127.0.0.1" } });
            Assert.AreEqual(1, app.Logged(OptionsChanged), "logged at the reload");
            await Assert.ThrowsAsync<Exception>(() => app.Browser.GetReadyCountAsync(app.Queue));
            await app.PublishAsync();
            Assert.AreEqual(1, app.Logged(Connected, Publisher), "the open connection is kept");

            await app.PurgeAsync();
        }

        [TestMethod]
        public async Task An_app_registered_options_instance_is_used_as_it_is()
        {
            // The configured options are invalid (a connection string and host names), and never built: the app's own
            // instance is the one used.
            await using var app = new App(new RabbitMqOptions { ConnectionString = "amqp://localhost", HostNames = new[] { "localhost" } },
                services => services.AddSingleton(new RabbitMqOptions { VirtualHost = VirtualHost, Password = "wrong" }));

            var refused = await Assert.ThrowsAsync<Exception>(() => app.PublishAsync(), "the app's instance, with the wrong password");
            Assert.IsNotInstanceOfType<OptionsValidationException>(refused);
        }

        [TestMethod]
        public async Task An_app_registered_IOptions_is_used_as_it_is()
        {
            // As in 1.2: UseRabbitMq used IOptions<RabbitMqOptions>.Value, so an app's own IOptions was its options.
            await using var app = new App(new RabbitMqOptions { ConnectionString = "amqp://localhost", HostNames = new[] { "localhost" } },
                services => services.AddSingleton(Options.Create(new RabbitMqOptions { VirtualHost = VirtualHost, Password = "wrong" })));

            var refused = await Assert.ThrowsAsync<Exception>(() => app.PublishAsync(), "the app's IOptions, with the wrong password");
            Assert.IsNotInstanceOfType<OptionsValidationException>(refused);
        }

        [TestMethod]
        public async Task UseRabbitMq_builds_the_options_once_for_the_three_brokers()
        {
            await using var app = new App(new RabbitMqOptions { VirtualHost = VirtualHost });
            _ = app.Browser;
            _ = app.Services.GetRequiredService<IMessageConsumer>();
            _ = app.Services.GetRequiredService<RabbitMqOptions>();

            Assert.AreEqual(1, app.Source.Builds, "a configure lambda runs once at startup");
        }

        [TestMethod]
        public void The_options_are_built_once_and_again_at_each_reload()
        {
            using var setup = new SourceSetup(new RabbitMqOptions { VirtualHost = VirtualHost, Password = "old" });
            setup.Source.Reload(new RabbitMqOptions { VirtualHost = VirtualHost, Password = "new" });

            // The source builds the initial options itself, after it watches the change tokens: the reload before is in them.
            using var source = setup.Create();
            Assert.AreEqual("new", source.Current.Password);
            Assert.AreEqual("new", source.Current.Password);
            Assert.AreEqual(1, setup.Source.Builds);

            setup.Source.Reload(new RabbitMqOptions { VirtualHost = VirtualHost, Password = "newer" });
            Assert.AreEqual("newer", source.Current.Password);
            Assert.AreEqual(2, setup.Source.Builds);
        }

        [TestMethod]
        public void A_bad_reload_is_logged_when_it_happens()
        {
            using var setup = new SourceSetup(new RabbitMqOptions { VirtualHost = VirtualHost });
            using var source = setup.Create();

            setup.Source.Reload(new RabbitMqOptions { VirtualHost = VirtualHost, HostNames = new[] { " " } });
            Assert.AreEqual(1, setup.Logged(InvalidOptionsIgnored), "not only at the next connection");
            Assert.AreEqual(VirtualHost, source.Current.VirtualHost);
            Assert.IsNull(source.Current.HostNames, "the last valid options stay");
        }

        private sealed class App : IAsyncDisposable
        {
            private readonly ServiceProvider _provider;
            private readonly IMessagePublisher _publisher;
            private readonly LogCollector _log = new LogCollector();

            public App(RabbitMqOptions initial, Action<IServiceCollection> configure = null)
            {
                Source = new ReloadableOptions(initial);

                var services = new ServiceCollection();
                services.AddLogging(b => b.AddProvider(_log));
                services.AddMassiveJobs(o => o.NamePrefix = "reload.").UseRabbitMq();
                services.AddSingleton<IConfigureOptions<RabbitMqOptions>>(Source);
                services.AddSingleton<IOptionsChangeTokenSource<RabbitMqOptions>>(Source);
                configure?.Invoke(services);

                _provider = services.BuildServiceProvider();
                _publisher = _provider.GetRequiredService<IMessagePublisher>();
                Queue = string.Format(_provider.GetRequiredService<MassiveJobsOptions>().ImmediateQueueNameTemplate, 0);
            }

            public ReloadableOptions Source { get; }

            public string Queue { get; }

            public IServiceProvider Services => _provider;

            public IQueueBrowser Browser => _provider.GetRequiredService<IQueueBrowser>();

            public Task PublishAsync() => _publisher.PublishAsync(Queue, Message);

            public int Logged(int eventId, string category = null)
                => _log.Events.Count(e => e.Id == eventId && (category == null || e.Category == category));

            public async Task PurgeAsync()
            {
                var connection = await new RabbitMQ.Client.ConnectionFactory { VirtualHost = VirtualHost }.CreateConnectionAsync();
                await using (connection)
                {
                    var channel = await connection.CreateChannelAsync();
                    await using (channel)
                    {
                        await channel.QueuePurgeAsync(Queue);
                    }
                }
            }

            public ValueTask DisposeAsync() => _provider.DisposeAsync();
        }

        /// <summary>The options' registrations as UseRabbitMq makes them, to build an options source without a broker.</summary>
        private sealed class SourceSetup : IDisposable
        {
            private readonly ServiceProvider _provider;
            private readonly LogCollector _log = new LogCollector();

            public SourceSetup(RabbitMqOptions initial)
            {
                Source = new ReloadableOptions(initial);

                var services = new ServiceCollection();
                services.AddLogging(b => b.AddProvider(_log));
                services.AddMassiveJobs().UseRabbitMq();
                services.AddSingleton<IConfigureOptions<RabbitMqOptions>>(Source);
                services.AddSingleton<IOptionsChangeTokenSource<RabbitMqOptions>>(Source);
                _provider = services.BuildServiceProvider();
            }

            public ReloadableOptions Source { get; }

            public RabbitMqOptionsSource Create()
                => new RabbitMqOptionsSource(_provider.GetRequiredService<IOptionsFactory<RabbitMqOptions>>(),
                    _provider.GetServices<IOptionsChangeTokenSource<RabbitMqOptions>>(),
                    _provider.GetRequiredService<ILogger<RabbitMqOptionsSource>>());

            public int Logged(int eventId) => _log.Events.Count(e => e.Id == eventId);

            public void Dispose() => _provider.Dispose();
        }

        /// <summary>Options that change when the test says so, like reloaded configuration.</summary>
        private sealed class ReloadableOptions : IConfigureOptions<RabbitMqOptions>, IOptionsChangeTokenSource<RabbitMqOptions>
        {
            private RabbitMqOptions _current;
            private CancellationTokenSource _changed = new CancellationTokenSource();

            public ReloadableOptions(RabbitMqOptions initial)
            {
                _current = initial;
            }

            public string Name => Options.DefaultName;

            public IChangeToken GetChangeToken() => new CancellationChangeToken(_changed.Token);

            /// <summary>How many times the options were built (a configure lambda would run as often).</summary>
            public int Builds { get; private set; }

            public void Configure(RabbitMqOptions options)
            {
                Builds++;
                options.ConnectionString = _current.ConnectionString;
                options.HostNames = _current.HostNames;
                options.VirtualHost = _current.VirtualHost;
                options.Username = _current.Username;
                options.Password = _current.Password;
            }

            public void Reload(RabbitMqOptions options)
            {
                _current = options;
                var changed = _changed;
                _changed = new CancellationTokenSource();
                changed.Cancel();
            }
        }

        private sealed class LogCollector : ILoggerProvider
        {
            public ConcurrentQueue<(string Category, int Id)> Events { get; } = new ConcurrentQueue<(string, int)>();

            public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

            public void Dispose()
            {
            }

            private sealed class Logger : ILogger
            {
                private readonly LogCollector _collector;
                private readonly string _category;

                public Logger(LogCollector collector, string category)
                {
                    _collector = collector;
                    _category = category;
                }

                public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
                    => _collector.Events.Enqueue((_category, eventId.Id));
            }
        }
    }
}
