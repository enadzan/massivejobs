using System;
using System.Collections.Generic;
using System.Net;

using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using StackExchange.Redis;

namespace MassiveJobs.RedisBroker.Tests
{
    /// <summary>No Redis needed: the connection's reports, called as its event handlers would.</summary>
    [TestClass]
    public class RedisConnectionLogTest
    {
        [TestMethod]
        public void Only_the_first_failure_of_an_endpoint_is_a_warning_until_it_is_restored()
        {
            var logger = new Collector();
            var connection = new RedisConnection(ConfigurationOptions.Parse("localhost:6379"), logger);
            var a = new DnsEndPoint("redis-a", 6379);
            var b = new DnsEndPoint("redis-b", 6379);
            var error = new Exception("refused");

            connection.ReportFailed(a, ConnectionFailureType.SocketFailure, error);
            connection.ReportFailed(a, ConnectionFailureType.UnableToConnect, error);
            connection.ReportFailed(b, ConnectionFailureType.SocketFailure, error);
            connection.ReportFailed(a, ConnectionFailureType.UnableToConnect, error);
            connection.ReportRestored(a);
            connection.ReportFailed(a, ConnectionFailureType.SocketFailure, error);

            CollectionAssert.AreEqual(new[]
            {
                "Warning 2003", "Debug 2005", "Warning 2003", "Debug 2005", "Information 2004", "Warning 2003"
            }, logger.Entries);
        }

        private sealed class Collector : ILogger<RedisConnection>
        {
            public List<string> Entries { get; } = new List<string>();

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
                => Entries.Add($"{logLevel} {eventId.Id}");
        }
    }
}
