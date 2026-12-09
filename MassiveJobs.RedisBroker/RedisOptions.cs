using StackExchange.Redis;

namespace MassiveJobs.RedisBroker
{
    /// <summary>
    /// How to connect to Redis, set with <c>.UseRedis(o => …)</c>. Like any <c>IOptions&lt;RedisOptions&gt;</c>, they can
    /// also be bound from configuration, e.g. with <c>services.AddOptions&lt;RedisOptions&gt;().BindConfiguration("Redis")</c>,
    /// and reloaded configuration is followed. They're validated when MassiveJobs starts. MassiveJobs needs Redis 8.8 or later.
    /// </summary>
    public sealed class RedisOptions
    {
        internal const string DefaultConnectionString = "localhost:6379";

        /// <summary>
        /// A StackExchange.Redis configuration string: <c>host:port,password=…,ssl=true</c>, with every option it supports
        /// (several hosts separated by commas, <c>user=</c>, <c>sslHost=</c>, <c>abortConnect=</c>, ...). Default
        /// <c>localhost:6379</c>.
        /// </summary>
        public string? ConnectionString { get; set; }

        /// <summary>The configuration StackExchange.Redis connects with. Validated at startup.</summary>
        internal ConfigurationOptions GetConfiguration() => ConfigurationOptions.Parse(ConnectionString ?? DefaultConnectionString);
    }
}
