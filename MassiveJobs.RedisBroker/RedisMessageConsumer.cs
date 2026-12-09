using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using StackExchange.Redis;

using MassiveJobs.Core;

namespace MassiveJobs.RedisBroker
{
    /// <summary>
    /// Creates the receivers of the queues' ready streams. Each queue has one consumer group (<see cref="RedisKeys.ConsumerGroup"/>),
    /// which every app's receivers join, so each message goes to one of them.
    /// </summary>
    internal sealed class RedisMessageConsumer : IMessageConsumer
    {
        private readonly RedisConnection _connection;
        private readonly IMessagePublisher _publisher;
        private readonly MassiveJobsOptions _jobsOptions;
        private readonly TimeProvider _timeProvider;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger _logger;

        public RedisMessageConsumer(RedisConnection connection, IMessagePublisher publisher, MassiveJobsOptions jobsOptions,
            TimeProvider timeProvider, ILoggerFactory loggerFactory)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
            _jobsOptions = jobsOptions ?? throw new ArgumentNullException(nameof(jobsOptions));
            _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
            _logger = loggerFactory.CreateLogger<RedisMessageConsumer>();
        }

        /// <summary>The receivers' timings; tests shorten them.</summary>
        internal RedisReceiverSettings Settings { get; set; } = new RedisReceiverSettings();

        public async Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            await _connection.GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<IMessageReceiver> CreateReceiverAsync(string queueName, ReceiverOptions options, CancellationToken cancellationToken = default)
        {
            var database = await _connection.GetDatabaseAsync(cancellationToken).ConfigureAwait(false);

            await CreateGroupAsync(database, queueName).ConfigureAwait(false);

            // Consumers of crashed apps stay in the group; the receivers remove them once they have no messages
            await RedisMessageReceiver.RemoveIdleConsumersAsync(database, queueName, Settings.IdleConsumerTimeout, null, _logger)
                .ConfigureAwait(false);

            var mover = new RedisDelayedMover(_connection, _timeProvider, _loggerFactory.CreateLogger<RedisDelayedMover>());

            // Only one receiver of all apps reads the periodic queue at a time (see RedisKeys.Lease)
            var leased = queueName == _jobsOptions.PeriodicQueueName;

            var receiver = new RedisMessageReceiver(_connection, _publisher, mover, queueName, _jobsOptions.FailedQueueName,
                options?.PrefetchCount ?? 0, leased, Settings, _timeProvider, _loggerFactory.CreateLogger<RedisMessageReceiver>());

            receiver.Start();

            return receiver;
        }

        /// <summary>
        /// Creates the queue's group (and its stream, if there is none) from the first entry, so messages published before
        /// any app read the queue are delivered too. A group that exists is kept as it is.
        /// </summary>
        internal static async Task CreateGroupAsync(IDatabase database, string queueName)
        {
            try
            {
                await database.StreamCreateConsumerGroupAsync(RedisKeys.Ready(queueName), RedisKeys.ConsumerGroup, "0", createStream: true)
                    .ConfigureAwait(false);
            }
            catch (RedisServerException ex) when (ex.Message.StartsWith("BUSYGROUP", StringComparison.Ordinal))
            {
            }
        }

        /// <summary>Nothing to release: the connection is shared, and each receiver is disposed by its worker.</summary>
        public void Dispose()
        {
        }
    }

    /// <summary>How a receiver holds and claims messages, and how often it polls.</summary>
    internal sealed class RedisReceiverSettings
    {
        /// <summary>
        /// A message held this long without a heartbeat (its receiver's app crashed or lost Redis) is claimed by the next
        /// receiver that reads the queue.
        /// </summary>
        public TimeSpan ClaimIdleTime { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>How often a receiver resets the idle time of the messages it holds: well under <see cref="ClaimIdleTime"/>.</summary>
        public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>The first wait after a read found nothing; each further empty read doubles it, up to <see cref="MaxPollDelay"/>.</summary>
        public TimeSpan MinPollDelay { get; set; } = TimeSpan.FromMilliseconds(100);

        /// <summary>The longest wait between reads of an empty queue: a message published then waits at most this long.</summary>
        public TimeSpan MaxPollDelay { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// How long the periodic queue's lease lasts without a renewal: a crashed holder's standby takes over after this long.
        /// The holder renews it at each read and heartbeat, so it must be well over <see cref="HeartbeatInterval"/>.
        /// </summary>
        public TimeSpan LeaseTime { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>A consumer without messages that hasn't read for this long (its app is gone) is removed from the group.</summary>
        public TimeSpan IdleConsumerTimeout { get; set; } = TimeSpan.FromHours(1);
    }
}
