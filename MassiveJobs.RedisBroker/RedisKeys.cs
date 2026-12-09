using StackExchange.Redis;

namespace MassiveJobs.RedisBroker
{
    /// <summary>
    /// The keys of a queue: <c>{mj:queue}:ready</c> and so on. They share a hash tag, so a Redis Cluster keeps them on one
    /// node and one script can use all of them. The tag starts with <c>mj:</c>, so it's never empty, whatever braces the
    /// queue name has (an empty tag would hash each whole key).
    /// </summary>
    internal static class RedisKeys
    {
        /// <summary>The stream the workers read: messages to run now.</summary>
        public static RedisKey Ready(string queueName) => "{mj:" + queueName + "}:ready";

        /// <summary>The stream that holds delayed messages until their time; <see cref="Schedule"/> has their ids.</summary>
        public static RedisKey Delayed(string queueName) => "{mj:" + queueName + "}:delayed";

        /// <summary>The sorted set of the delayed messages' ids, by delivery time (Unix milliseconds).</summary>
        public static RedisKey Schedule(string queueName) => "{mj:" + queueName + "}:schedule";

        /// <summary>
        /// The periodic queue's lease: the consumer that reads the queue now, with a time limit. Every copy of a periodic run
        /// must reach the same consumer (it drops copies by what it remembers), like RabbitMQ's single active consumer.
        /// </summary>
        public static RedisKey Lease(string queueName) => "{mj:" + queueName + "}:lease";

        /// <summary>The consumer group of every ready stream: all apps' receivers of a queue share it.</summary>
        public const string ConsumerGroup = "massivejobs";
    }

    /// <summary>The fields of a message in a stream.</summary>
    internal static class RedisFields
    {
        /// <summary>The message type (the job's tag); left out when it has none.</summary>
        public const string TypeTag = "t";

        public const string Body = "b";

        /// <summary>The prefix of a header's field, before its name. Header values are stored as text.</summary>
        public const string HeaderPrefix = "h:";
    }
}
