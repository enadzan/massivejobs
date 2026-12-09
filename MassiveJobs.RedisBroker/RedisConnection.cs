using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using StackExchange.Redis;

namespace MassiveJobs.RedisBroker
{
    /// <summary>
    /// The connection the publisher, the consumer and the queue browser share (one multiplexer per app, as StackExchange.Redis
    /// recommends). Connects on first use, and checks the server version then; a failed connect throws, and the next use
    /// tries again (also with abortConnect=false, when no server was reached to check). Once connected, StackExchange.Redis
    /// reconnects by itself, with the options it was made with. Reloaded options (<see cref="RedisOptionsSource"/>), like
    /// RabbitMQ's, apply to the next connection, and an open one is kept: once the multiplexer has no server connected
    /// (rotated credentials refuse its reconnects, the old hosts are gone) and the connection string changed, a use starts
    /// one connect with the current options in the background, and the new multiplexer replaces the old one only once it's
    /// connected. Meanwhile the uses get the old one, which StackExchange.Redis goes on reconnecting; a failed attempt is
    /// logged, and a later use starts another. What was in flight on the old one fails (a receiver is lost, and its worker
    /// creates a new one).
    /// </summary>
    internal sealed class RedisConnection : IDisposable, IAsyncDisposable
    {
        /// <summary>
        /// The oldest Redis with what the broker uses: <c>XREADGROUP … CLAIM</c> (8.4) and <c>XNACK</c> (8.8).
        /// </summary>
        public static readonly Version MinimumServerVersion = new Version(8, 8);

        // Null with a fixed configuration
        private readonly RedisOptionsSource? _optionsSource;
        private readonly ConfigurationOptions? _fixedConfiguration;
        private readonly ILogger _logger;
        private readonly SemaphoreSlim _connectLock = new SemaphoreSlim(1, 1);

        // The endpoints whose failure was logged as a warning: StackExchange.Redis reports every failed reconnect attempt,
        // so the repeats are logged at Debug until the endpoint is restored
        private readonly ConcurrentDictionary<string, bool> _failingEndPoints = new ConcurrentDictionary<string, bool>();

        // The multiplexer and the options it was made with, replaced together. Read with Volatile.Read, written with
        // Interlocked (a full fence: see ConnectFirstAsync).
        private Connected? _connected;
        private int _replacing; // 1 while a replacement runs
        private string? _failedReplacement; // the connection string of the last failed replacement, logged as a warning
        private int _disposed;

        /// <summary>A configuration that never changes.</summary>
        public RedisConnection(ConfigurationOptions configuration, ILogger<RedisConnection> logger)
        {
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));

            _fixedConfiguration = WithClientName(configuration.Clone());
            _logger = logger;
        }

        /// <summary>The source's options, also reloaded ones.</summary>
        public RedisConnection(RedisOptionsSource optionsSource, ILogger<RedisConnection> logger)
        {
            _optionsSource = optionsSource ?? throw new ArgumentNullException(nameof(optionsSource));
            _logger = logger;
        }

        /// <summary>For tests: the endpoints whose failure was logged as a warning and that weren't restored yet.</summary>
        internal int FailingEndPointCount => _failingEndPoints.Count;

        // The app's name, e.g. "MassiveJobs.NET/MyApp" in CLIENT LIST, unless the app named the connection
        private static ConfigurationOptions WithClientName(ConfigurationOptions configuration)
        {
            configuration.ClientName ??= $"MassiveJobs.NET/{GetEntryName()}";
            return configuration;
        }

        public async Task<IDatabase> GetDatabaseAsync(CancellationToken cancellationToken)
        {
            var connected = Volatile.Read(ref _connected) ?? await ConnectFirstAsync(cancellationToken).ConfigureAwait(false);

            ReplaceIfChanged(connected);
            return connected.Multiplexer.GetDatabase();
        }

        private async Task<Connected> ConnectFirstAsync(CancellationToken cancellationToken)
        {
            await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(RedisConnection));

                var connected = Volatile.Read(ref _connected);
                if (connected != null) return connected;

                connected = await ConnectAsync(_optionsSource?.Current).ConfigureAwait(false);

                // A full fence: Dispose sets _disposed, then takes the connection. Either it takes this one, or this check
                // sees _disposed (a volatile write followed by a volatile read could be reordered, and both miss it)
                Interlocked.Exchange(ref _connected, connected);

                // Disposed while connecting: Dispose saw no connection, so this one is closed here
                if (Volatile.Read(ref _disposed) != 0)
                {
                    await (Detach()?.DisposeAsync(this) ?? default).ConfigureAwait(false);
                    throw new ObjectDisposedException(nameof(RedisConnection));
                }

                Log.Connected(_logger);
                return connected;
            }
            finally
            {
                _connectLock.Release();
            }
        }

        /// <summary>
        /// Starts a replacement when the multiplexer has no server connected and the connection string changed (by value: a
        /// reload back to the old one changes nothing), unless one runs. Never waits for it.
        /// </summary>
        private void ReplaceIfChanged(Connected connected)
        {
            if (_optionsSource == null || connected.Multiplexer.IsConnected) return;

            var options = _optionsSource.Current;
            if (options.ConnectionString == connected.Options?.ConnectionString) return;

            if (Interlocked.CompareExchange(ref _replacing, 1, 0) != 0) return;

            _ = Task.Run(() => ReplaceAsync(connected, options));
        }

        /// <summary>Connects with the new options, then swaps the multiplexers and closes the old one. Never throws.</summary>
        private async Task ReplaceAsync(Connected old, RedisOptions options)
        {
            try
            {
                Log.ReconnectingWithNewOptions(_logger);

                Connected replacement;
                try
                {
                    replacement = await ConnectAsync(options).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (_failedReplacement != options.ConnectionString)
                    {
                        _failedReplacement = options.ConnectionString;
                        Log.ReplacingConnectionFailed(_logger, ex);
                    }
                    else
                    {
                        Log.ReplacingConnectionStillFailing(_logger, ex);
                    }

                    return;
                }

                // Not when disposed meanwhile (the connection is gone), nor replaced: then the new one is closed
                if (Interlocked.CompareExchange(ref _connected, replacement, old) != old)
                {
                    await replacement.DisposeAsync(this).ConfigureAwait(false);
                    return;
                }

                _failedReplacement = null;

                // The old multiplexer's failures won't be restored: a later failure of the same endpoint is a warning again
                await old.DisposeAsync(this).ConfigureAwait(false);
                _failingEndPoints.Clear();

                // Disposed right after the swap (it took the old one): this one is closed here
                if (Volatile.Read(ref _disposed) != 0)
                {
                    await (Detach()?.DisposeAsync(this) ?? default).ConfigureAwait(false);
                    return;
                }

                Log.Connected(_logger);
            }
            catch (Exception ex)
            {
                Log.ReplacingConnectionFailed(_logger, ex);
            }
            finally
            {
                Volatile.Write(ref _replacing, 0);
            }
        }

        /// <summary>A new multiplexer with the options (null: the fixed configuration), its server version checked.</summary>
        private async Task<Connected> ConnectAsync(RedisOptions? options)
        {
            var configuration = options != null ? WithClientName(options.GetConfiguration()) : _fixedConfiguration ?? throw new InvalidOperationException();

            Log.Connecting(_logger);

            var multiplexer = await ConnectionMultiplexer.ConnectAsync(configuration).ConfigureAwait(false);
            try
            {
                var servers = multiplexer.GetServers().Where(s => s.IsConnected).ToList();

                // abortConnect=false returns before a server is reached: no version to check, so this connect fails
                if (servers.Count == 0)
                {
                    throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None,
                        $"No Redis server reached ({configuration.ToString(includePassword: false)}), so its version can't be checked",
                        null, CommandStatus.Unknown);
                }

                foreach (var server in servers)
                {
                    CheckServerVersion(server.Version, server.EndPoint.ToString() ?? "the server");
                }
            }
            catch
            {
                await multiplexer.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            multiplexer.ConnectionFailed += OnConnectionFailed;
            multiplexer.ConnectionRestored += OnConnectionRestored;

            return new Connected(multiplexer, options);
        }

        /// <summary>Refuses a server older than <see cref="MinimumServerVersion"/> (Valkey reports 7.2).</summary>
        internal static void CheckServerVersion(Version version, string server)
        {
            if (version < MinimumServerVersion)
            {
                throw new NotSupportedException(
                    $"Redis {version} on {server} is too old. MassiveJobs needs Redis {MinimumServerVersion} or later (XREADGROUP CLAIM, XNACK). " +
                    "If the server blocks the INFO command, StackExchange.Redis can't read its version: set it with version= in the connection string.");
            }
        }

        private void OnConnectionFailed(object? sender, ConnectionFailedEventArgs e) => ReportFailed(e.EndPoint, e.FailureType, e.Exception);

        private void OnConnectionRestored(object? sender, ConnectionFailedEventArgs e) => ReportRestored(e.EndPoint);

        internal void ReportFailed(EndPoint? endPoint, ConnectionFailureType failureType, Exception? exception)
        {
            if (_failingEndPoints.TryAdd(EndPointKey(endPoint), true))
            {
                Log.ConnectionFailed(_logger, exception, endPoint, failureType);
            }
            else
            {
                Log.ConnectionStillFailing(_logger, exception, endPoint, failureType);
            }
        }

        internal void ReportRestored(EndPoint? endPoint)
        {
            _failingEndPoints.TryRemove(EndPointKey(endPoint), out _);
            Log.ConnectionRestored(_logger, endPoint);
        }

        private static string EndPointKey(EndPoint? endPoint) => endPoint?.ToString() ?? "";

        // Not Assembly.Location: it's empty in single-file and Native AOT apps.
        private static string GetEntryName() => System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? "unknown";

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            Detach()?.Dispose(this);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            await (Detach()?.DisposeAsync(this) ?? default).ConfigureAwait(false);
        }

        /// <summary>Takes the connection, for closing. A replacement in flight then closes its new one itself.</summary>
        private Connected? Detach() => Interlocked.Exchange(ref _connected, null);

        private sealed class Connected
        {
            public Connected(ConnectionMultiplexer multiplexer, RedisOptions? options)
            {
                Multiplexer = multiplexer;
                Options = options;
            }

            public ConnectionMultiplexer Multiplexer { get; }

            /// <summary>The options it was made with; null with a fixed configuration.</summary>
            public RedisOptions? Options { get; }

            public void Dispose(RedisConnection owner)
            {
                Unsubscribe(owner);
                Multiplexer.Dispose();
            }

            public ValueTask DisposeAsync(RedisConnection owner)
            {
                Unsubscribe(owner);
                return Multiplexer.DisposeAsync();
            }

            private void Unsubscribe(RedisConnection owner)
            {
                Multiplexer.ConnectionFailed -= owner.OnConnectionFailed;
                Multiplexer.ConnectionRestored -= owner.OnConnectionRestored;
            }
        }
    }
}
