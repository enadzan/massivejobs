using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using StackExchange.Redis;

using MassiveJobs.Core;

namespace MassiveJobs.RedisBroker.Tests
{
    /// <summary>
    /// The options UseRedis registers, and reloaded ones (rotated credentials, new hosts), as reloaded configuration would
    /// change them: through the options' change token, factory and validation. Like RabbitMqOptionsReloadTest. Needs Redis
    /// 8.8+ on localhost:6379 where a test connects.
    /// </summary>
    [TestClass]
    public class RedisOptionsReloadTest
    {
        private const int Connected = 2002;
        private const int OptionsChanged = 2021;
        private const int InvalidOptionsIgnored = 2022;
        private const int ReconnectingWithNewOptions = 2023;
        private const int ReplacingConnectionFailed = 2024;

        private const string Unreachable = "localhost:1,connectTimeout=200";

        private static readonly RawMessage[] Message = { new RawMessage { TypeTag = "t", Body = new byte[] { 1 } } };

        [TestMethod]
        public async Task New_hosts_apply_once_the_open_connection_is_lost_and_the_new_one_is_reachable()
        {
            await using var admin = await ConnectionMultiplexer.ConnectAsync("localhost:6379");
            using var oldHost = new TcpProxy();
            using var newHost = new TcpProxy(start: false);
            await using var app = new App(Unreachable);

            var refused = await Assert.ThrowsAsync<Exception>(() => app.PublishAsync(), "no server");
            Assert.IsNotInstanceOfType<OptionsValidationException>(refused);

            // Invalid options don't throw into the reload; they're logged at once and ignored, and the last valid ones
            // (still unreachable) stay.
            app.Source.Reload("localhost:6379,nonsense=1");
            Assert.AreEqual(1, app.Logged(InvalidOptionsIgnored), "logged at the reload");
            var stillRefused = await Assert.ThrowsAsync<Exception>(() => app.PublishAsync(), "the last valid options");
            Assert.IsNotInstanceOfType<OptionsValidationException>(stillRefused);

            // A reachable host: the next connection works.
            app.Source.Reload($"127.0.0.1:{oldHost.Port}");
            await app.PublishAsync();
            Assert.AreEqual(1, app.Logged(Connected));

            // Another host (rotated credentials alike), not up yet: the open connection is kept.
            app.Source.Reload($"127.0.0.1:{newHost.Port},connectTimeout=200");
            await app.PublishAsync();

            // The old host goes away for a moment: the connect to the new one fails, and the old connection is kept, so
            // StackExchange.Redis reconnects it once its host is back.
            oldHost.Stop();
            await WaitForAsync(async () => !await app.IsConnectedAsync(), 10000);
            // A use starts the attempt: the use that saw it disconnected may have come just before it was, so keep using it.
            await WaitForAsync(async () =>
            {
                await app.IsConnectedAsync();
                return app.Logged(ReplacingConnectionFailed) == 1;
            }, 10000);
            Assert.AreEqual(1, app.FailingEndPoints, "the old host's failure");

            oldHost.Start();
            await WaitForPublishAsync(app);
            Assert.AreEqual(1, app.Logged(Connected), "the old connection, reconnected");
            Assert.AreEqual(oldHost.Port, await app.PortAsync());

            // Gone for good, and the new host is up: the next use connects to it, and the old connection is closed.
            oldHost.Stop();
            newHost.Start();
            await WaitForPublishAsync(app);
            await WaitForAsync(() => Task.FromResult(app.Logged(Connected) == 2), 10000);
            Assert.AreEqual(newHost.Port, await app.PortAsync());
            Assert.AreEqual(0, app.FailingEndPoints, "a later failure of an endpoint is a warning again");

            await app.DeleteQueueAsync(admin.GetDatabase());
        }

        [TestMethod]
        public async Task Options_reloaded_back_to_the_connected_ones_dont_replace_the_connection()
        {
            await using var admin = await ConnectionMultiplexer.ConnectAsync("localhost:6379");
            using var host = new TcpProxy();
            await using var app = new App($"127.0.0.1:{host.Port}");
            await app.PublishAsync();

            app.Source.Reload(Unreachable);
            app.Source.Reload($"127.0.0.1:{host.Port}"); // equal values, another instance

            host.Stop();
            await WaitForAsync(async () => !await app.IsConnectedAsync(), 10000);
            host.Start();
            await WaitForPublishAsync(app);

            Assert.AreEqual(0, app.Logged(ReconnectingWithNewOptions));
            Assert.AreEqual(1, app.Logged(Connected));
            await app.DeleteQueueAsync(admin.GetDatabase());
        }

        [TestMethod]
        public async Task Reloaded_options_wait_while_the_connection_is_up()
        {
            await using var app = new App("localhost:6379");
            await app.PublishAsync();

            // Same values again (an unrelated configuration reload): nothing changes.
            app.Source.Reload("localhost:6379");
            Assert.AreEqual(0, app.Logged(OptionsChanged));

            // Another host: logged at the reload, and the open connection is kept.
            app.Source.Reload(Unreachable);
            Assert.AreEqual(1, app.Logged(OptionsChanged), "logged at the reload");
            await app.PublishAsync();
            Assert.AreEqual(1, app.Logged(Connected), "the open connection is kept");

            await using var admin = await ConnectionMultiplexer.ConnectAsync("localhost:6379");
            await app.DeleteQueueAsync(admin.GetDatabase());
        }

        [TestMethod]
        public async Task An_app_registered_options_instance_is_used_as_it_is()
        {
            // The configured options are invalid, and never built: the app's own instance is the one used.
            await using var app = new App("localhost:6379,nonsense=1",
                services => services.AddSingleton(new RedisOptions { ConnectionString = Unreachable }));

            var refused = await Assert.ThrowsAsync<Exception>(() => app.PublishAsync(), "the app's instance, unreachable");
            Assert.IsNotInstanceOfType<OptionsValidationException>(refused);
        }

        [TestMethod]
        public async Task An_app_registered_IOptions_is_used_as_it_is()
        {
            await using var app = new App("localhost:6379,nonsense=1",
                services => services.AddSingleton(Options.Create(new RedisOptions { ConnectionString = Unreachable })));

            var refused = await Assert.ThrowsAsync<Exception>(() => app.PublishAsync(), "the app's IOptions, unreachable");
            Assert.IsNotInstanceOfType<OptionsValidationException>(refused);
        }

        [TestMethod]
        public async Task Invalid_options_fail_at_startup()
        {
            await using var app = new App("localhost:6379,nonsense=1");

            var ex = Assert.ThrowsExactly<OptionsValidationException>(() => app.Services.GetRequiredService<IMessagePublisher>());
            StringAssert.Contains(ex.Message, "ConnectionString");
        }

        [TestMethod]
        public async Task UseRedis_builds_the_options_once_for_the_three_brokers()
        {
            await using var app = new App("localhost:6379");
            _ = app.Services.GetRequiredService<IQueueBrowser>();
            _ = app.Services.GetRequiredService<IMessageConsumer>();
            _ = app.Services.GetRequiredService<RedisOptions>();

            Assert.AreEqual(1, app.Source.Builds, "a configure lambda runs once at startup");
        }

        [TestMethod]
        public void The_options_are_built_once_and_again_at_each_reload()
        {
            using var setup = new SourceSetup("localhost:6379,password=old");
            setup.Source.Reload("localhost:6379,password=new");

            // The source builds the initial options itself, after it watches the change tokens: the reload before is in them.
            using var source = setup.Create();
            Assert.AreEqual("localhost:6379,password=new", source.Current.ConnectionString);
            Assert.AreEqual(1, setup.Source.Builds);

            setup.Source.Reload("localhost:6379,password=newer");
            Assert.AreEqual("localhost:6379,password=newer", source.Current.ConnectionString);
            Assert.AreEqual(2, setup.Source.Builds);
        }

        [TestMethod]
        public void A_bad_reload_is_logged_when_it_happens()
        {
            using var setup = new SourceSetup("localhost:6379");
            using var source = setup.Create();

            setup.Source.Reload("localhost:6379,nonsense=1");
            Assert.AreEqual(1, setup.Logged(InvalidOptionsIgnored), "not only at the next connection");
            Assert.AreEqual("localhost:6379", source.Current.ConnectionString, "the last valid options stay");
        }

        private static Task WaitForPublishAsync(App app) => WaitForAsync(async () =>
        {
            try
            {
                await app.PublishAsync();
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }, 30000);

        private static async Task WaitForAsync(Func<Task<bool>> condition, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (!await condition())
            {
                if (watch.ElapsedMilliseconds > timeoutMs) Assert.Fail($"Not true within {timeoutMs} ms");
                await Task.Delay(100);
            }
        }

        private sealed class App : IAsyncDisposable
        {
            private readonly ServiceProvider _provider;
            private readonly LogCollector _log = new LogCollector();

            public App(string initial, Action<IServiceCollection> configure = null)
            {
                Source = new ReloadableOptions(initial);

                var services = new ServiceCollection();
                services.AddLogging(b => b.AddProvider(_log));
                services.AddMassiveJobs(o => o.NamePrefix = $"reload-{Guid.NewGuid():N}.").UseRedis();
                services.AddSingleton<IConfigureOptions<RedisOptions>>(Source);
                services.AddSingleton<IOptionsChangeTokenSource<RedisOptions>>(Source);
                configure?.Invoke(services);

                _provider = services.BuildServiceProvider();
            }

            public ReloadableOptions Source { get; }

            public IServiceProvider Services => _provider;

            private string Queue => string.Format(_provider.GetRequiredService<MassiveJobsOptions>().ImmediateQueueNameTemplate, 0);

            public Task PublishAsync() => _provider.GetRequiredService<IMessagePublisher>().PublishAsync(Queue, Message);

            public int Logged(int eventId) => _log.Events.Count(e => e.Id == eventId);

            private RedisConnection Connection => _provider.GetRequiredService<RedisConnection>();

            public int FailingEndPoints => Connection.FailingEndPointCount;

            public async Task<bool> IsConnectedAsync() => (await Connection.GetDatabaseAsync(default)).Multiplexer.IsConnected;

            /// <summary>The port of the server the connection uses now.</summary>
            public async Task<int> PortAsync()
                => ((System.Net.IPEndPoint)(await Connection.GetDatabaseAsync(default)).Multiplexer.GetServers().Single(x => x.IsConnected).EndPoint).Port;

            public Task DeleteQueueAsync(IDatabase db) => db.KeyDeleteAsync(RedisKeys.Ready(Queue));

            public ValueTask DisposeAsync() => _provider.DisposeAsync();
        }

        /// <summary>The options' registrations as UseRedis makes them, to build an options source without a broker.</summary>
        private sealed class SourceSetup : IDisposable
        {
            private readonly ServiceProvider _provider;
            private readonly LogCollector _log = new LogCollector();

            public SourceSetup(string initial)
            {
                Source = new ReloadableOptions(initial);

                var services = new ServiceCollection();
                services.AddLogging(b => b.AddProvider(_log));
                services.AddMassiveJobs().UseRedis();
                services.AddSingleton<IConfigureOptions<RedisOptions>>(Source);
                services.AddSingleton<IOptionsChangeTokenSource<RedisOptions>>(Source);
                _provider = services.BuildServiceProvider();
            }

            public ReloadableOptions Source { get; }

            public RedisOptionsSource Create()
                => new RedisOptionsSource(_provider.GetRequiredService<IOptionsFactory<RedisOptions>>(),
                    _provider.GetServices<IOptionsChangeTokenSource<RedisOptions>>(),
                    _provider.GetRequiredService<ILogger<RedisOptionsSource>>());

            public int Logged(int eventId) => _log.Events.Count(e => e.Id == eventId);

            public void Dispose() => _provider.Dispose();
        }

        /// <summary>Options that change when the test says so, like reloaded configuration.</summary>
        private sealed class ReloadableOptions : IConfigureOptions<RedisOptions>, IOptionsChangeTokenSource<RedisOptions>
        {
            private string _current;
            private CancellationTokenSource _changed = new CancellationTokenSource();

            public ReloadableOptions(string initial)
            {
                _current = initial;
            }

            public string Name => Options.DefaultName;

            public IChangeToken GetChangeToken() => new CancellationChangeToken(_changed.Token);

            /// <summary>How many times the options were built (a configure lambda would run as often).</summary>
            public int Builds { get; private set; }

            public void Configure(RedisOptions options)
            {
                Builds++;
                options.ConnectionString = _current;
            }

            public void Reload(string connectionString)
            {
                _current = connectionString;
                var changed = _changed;
                _changed = new CancellationTokenSource();
                changed.Cancel();
            }
        }

        /// <summary>A host that can go away and come back: forwards connections to Redis while started.</summary>
        private sealed class TcpProxy : IDisposable
        {
            private readonly ConcurrentBag<System.Net.Sockets.TcpClient> _clients = new ConcurrentBag<System.Net.Sockets.TcpClient>();
            private System.Net.Sockets.TcpListener _listener;

            /// <summary>On a free port; started unless <paramref name="start"/> is false (a host that isn't up yet).</summary>
            public TcpProxy(bool start = true)
            {
                var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                probe.Start();
                Port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();

                if (start) Start();
            }

            public int Port { get; }

            public void Start()
            {
                _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, Port);
                _listener.Start();
                _ = AcceptAsync(_listener);
            }

            private async Task AcceptAsync(System.Net.Sockets.TcpListener listener)
            {
                try
                {
                    while (true)
                    {
                        var client = await listener.AcceptTcpClientAsync();
                        var server = new System.Net.Sockets.TcpClient();
                        await server.ConnectAsync("localhost", 6379);
                        _clients.Add(client);
                        _clients.Add(server);
                        _ = PumpAsync(client, server);
                        _ = PumpAsync(server, client);
                    }
                }
                catch (Exception)
                {
                    // Stopped
                }
            }

            private static async Task PumpAsync(System.Net.Sockets.TcpClient from, System.Net.Sockets.TcpClient to)
            {
                try
                {
                    await from.GetStream().CopyToAsync(to.GetStream());
                }
                catch (Exception)
                {
                }
                finally
                {
                    from.Close();
                    to.Close();
                }
            }

            /// <summary>Stops accepting and closes the open connections.</summary>
            public void Stop()
            {
                _listener?.Stop();
                _listener = null;
                foreach (var client in _clients) client.Close();
            }

            public void Dispose() => Stop();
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
