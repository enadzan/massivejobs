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
    /// reconnects by itself.
    /// </summary>
    internal sealed class RedisConnection : IDisposable, IAsyncDisposable
    {
        /// <summary>
        /// The oldest Redis with what the broker uses: <c>XREADGROUP … CLAIM</c> (8.4) and <c>XNACK</c> (8.8).
        /// </summary>
        public static readonly Version MinimumServerVersion = new Version(8, 8);

        private readonly ConfigurationOptions _configuration;
        private readonly ILogger _logger;
        private readonly SemaphoreSlim _connectLock = new SemaphoreSlim(1, 1);

        // The endpoints whose failure was logged as a warning: StackExchange.Redis reports every failed reconnect attempt,
        // so the repeats are logged at Debug until the endpoint is restored
        private readonly ConcurrentDictionary<string, bool> _failingEndPoints = new ConcurrentDictionary<string, bool>();

        // Read with Volatile.Read, written with Interlocked.Exchange (a full fence: see GetDatabaseAsync)
        private ConnectionMultiplexer? _multiplexer;
        private int _disposed;

        public RedisConnection(ConfigurationOptions configuration, ILogger<RedisConnection> logger)
        {
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));

            _configuration = configuration.Clone();
            // The app's name, e.g. "MassiveJobs.NET/MyApp" in CLIENT LIST, unless the app named the connection
            _configuration.ClientName ??= $"MassiveJobs.NET/{GetEntryName()}";
            _logger = logger;
        }

        public async Task<IDatabase> GetDatabaseAsync(CancellationToken cancellationToken)
        {
            var multiplexer = Volatile.Read(ref _multiplexer);
            if (multiplexer != null) return multiplexer.GetDatabase();

            await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(RedisConnection));

                multiplexer = Volatile.Read(ref _multiplexer);
                if (multiplexer != null) return multiplexer.GetDatabase();

                Log.Connecting(_logger);

                multiplexer = await ConnectionMultiplexer.ConnectAsync(_configuration).ConfigureAwait(false);
                try
                {
                    var servers = multiplexer.GetServers().Where(s => s.IsConnected).ToList();

                    // abortConnect=false returns before a server is reached: no version to check, so this connect fails
                    if (servers.Count == 0)
                    {
                        throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None,
                            $"No Redis server reached ({_configuration.ToString(includePassword: false)}), so its version can't be checked",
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

                // A full fence: Dispose sets _disposed, then takes the multiplexer. Either it takes this one, or this check
                // sees _disposed (a volatile write followed by a volatile read could be reordered, and both miss it)
                Interlocked.Exchange(ref _multiplexer, multiplexer);

                // Disposed while connecting: Dispose saw no multiplexer, so this one is closed here
                if (Volatile.Read(ref _disposed) != 0)
                {
                    await (Detach()?.DisposeAsync() ?? default).ConfigureAwait(false);
                    throw new ObjectDisposedException(nameof(RedisConnection));
                }

                Log.Connected(_logger);

                return multiplexer.GetDatabase();
            }
            finally
            {
                _connectLock.Release();
            }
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

            var multiplexer = Detach();
            multiplexer?.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            var multiplexer = Detach();
            if (multiplexer != null) await multiplexer.DisposeAsync().ConfigureAwait(false);
        }

        private ConnectionMultiplexer? Detach()
        {
            var multiplexer = Interlocked.Exchange(ref _multiplexer, null);

            if (multiplexer != null)
            {
                multiplexer.ConnectionFailed -= OnConnectionFailed;
                multiplexer.ConnectionRestored -= OnConnectionRestored;
            }

            return multiplexer;
        }
    }
}
