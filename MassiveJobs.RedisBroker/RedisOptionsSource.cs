using System;
using System.Collections.Generic;
using System.Threading;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace MassiveJobs.RedisBroker
{
    /// <summary>
    /// The RedisOptions the connection the publisher, consumer and queue browser share connects with. With
    /// <c>UseRedis</c>'s registration it follows reloaded configuration: each reload is built and validated at once, and
    /// the connection uses the result when it next connects (see <see cref="RedisConnection"/>). Options that fail are
    /// logged and ignored: the last valid ones stay. Not IOptionsMonitor on purpose: it rebuilds the options inside the
    /// change token's callback without catching, and an invalid value would throw into the configuration provider that
    /// reloads. Like RabbitMqOptionsSource.
    /// </summary>
    internal sealed class RedisOptionsSource : IDisposable
    {
        private readonly object _lock = new object();
        private readonly ILogger _logger;
        private readonly List<IDisposable> _registrations = new List<IDisposable>();

        // Null only until the reloadable constructor has built the options.
        private RedisOptions? _current;

        /// <summary>Options that never change (an app-registered instance).</summary>
        public RedisOptionsSource(RedisOptions options)
        {
            _current = options ?? throw new ArgumentNullException(nameof(options));
            _logger = NullLogger.Instance;
        }

        /// <summary>
        /// Watches the change tokens, then builds the options (invalid ones throw OptionsValidationException: at startup).
        /// A reload before the build is in what it builds; one after it rebuilds them. None is missed.
        /// </summary>
        public RedisOptionsSource(IOptionsFactory<RedisOptions> factory,
            IEnumerable<IOptionsChangeTokenSource<RedisOptions>> changeTokenSources, ILogger<RedisOptionsSource> logger)
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));

            foreach (var source in changeTokenSources)
            {
                if ((source.Name ?? Options.DefaultName) != Options.DefaultName) continue;
                _registrations.Add(ChangeToken.OnChange(source.GetChangeToken, () => Rebuild(factory)));
            }

            try
            {
                // Under the lock: a reload that fires during the build waits for it, then rebuilds.
                lock (_lock) _current = factory.Create(Options.DefaultName);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>The last valid options.</summary>
        public RedisOptions Current => Volatile.Read(ref _current) ?? throw new InvalidOperationException("The options aren't built yet.");

        /// <summary>A change token's callback: never throws into the configuration provider that reloads.</summary>
        private void Rebuild(IOptionsFactory<RedisOptions> factory)
        {
            lock (_lock)
            {
                // Fired before the constructor built them (also at once, from inside the subscription): it builds them next.
                if (_current == null) return;

                try
                {
                    var options = factory.Create(Options.DefaultName);
                    if (SameValues(options, _current)) return;   // a reload of unrelated configuration

                    Volatile.Write(ref _current, options);
                    Log.OptionsChanged(_logger);
                }
                catch (Exception ex)
                {
                    Log.InvalidOptionsIgnored(_logger, ex);
                }
            }
        }

        public void Dispose()
        {
            foreach (var registration in _registrations) registration.Dispose();
            _registrations.Clear();
        }

        private static bool SameValues(RedisOptions a, RedisOptions b) => a.ConnectionString == b.ConnectionString;
    }
}
