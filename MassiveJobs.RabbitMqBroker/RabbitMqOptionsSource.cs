using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace MassiveJobs.RabbitMqBroker
{
    /// <summary>
    /// The RabbitMqOptions the publisher, consumer and queue browser connect with, shared by the three. With
    /// <c>UseRabbitMq</c>'s registration it follows reloaded configuration: each reload is built and validated at once,
    /// and the brokers use the result from their next connection on. Options that fail are logged and ignored: the last
    /// valid ones stay. Not IOptionsMonitor on purpose: it rebuilds the options inside the change token's callback without
    /// catching, and an invalid value would throw into the configuration provider that reloads.
    /// </summary>
    internal sealed class RabbitMqOptionsSource : IDisposable
    {
        private readonly object _lock = new object();
        private readonly ILogger _logger;
        private readonly List<IDisposable> _registrations = new List<IDisposable>();

        // Null only until the reloadable constructor has built the options.
        private RabbitMqOptions? _current;

        /// <summary>Options that never change (the brokers' public constructors, an app-registered instance).</summary>
        public RabbitMqOptionsSource(RabbitMqOptions options)
        {
            _current = options ?? throw new ArgumentNullException(nameof(options));
            _logger = NullLogger.Instance;
        }

        /// <summary>
        /// Watches the change tokens, then builds the options (invalid ones throw OptionsValidationException: at startup).
        /// A reload before the build is in what it builds; one after it rebuilds them. None is missed.
        /// </summary>
        public RabbitMqOptionsSource(IOptionsFactory<RabbitMqOptions> factory,
            IEnumerable<IOptionsChangeTokenSource<RabbitMqOptions>> changeTokenSources, ILogger<RabbitMqOptionsSource> logger)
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
        public RabbitMqOptions Current => Volatile.Read(ref _current) ?? throw new InvalidOperationException("The options aren't built yet.");

        /// <summary>A change token's callback: never throws into the configuration provider that reloads.</summary>
        private void Rebuild(IOptionsFactory<RabbitMqOptions> factory)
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

        private static bool SameValues(RabbitMqOptions a, RabbitMqOptions b)
            => a.ConnectionString == b.ConnectionString
               && (a.HostNames ?? Array.Empty<string>()).SequenceEqual(b.HostNames ?? Array.Empty<string>())
               && a.Port == b.Port
               && a.VirtualHost == b.VirtualHost
               && a.Username == b.Username
               && a.Password == b.Password
               && a.SslEnabled == b.SslEnabled
               && a.SslServerName == b.SslServerName
               && a.SslClientCertPath == b.SslClientCertPath
               && a.SslClientCertPassPhrase == b.SslClientCertPassPhrase;
    }
}
