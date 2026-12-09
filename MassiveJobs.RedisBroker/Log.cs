using System;
using System.Net;

using Microsoft.Extensions.Logging;

using StackExchange.Redis;

namespace MassiveJobs.RedisBroker
{
    /// <summary>
    /// The library's log messages, source-generated (no boxing or template parsing per call, and nothing when the level is
    /// off). Event ids are stable: dashboards and filters may use them.
    /// </summary>
    internal static partial class Log
    {
        [LoggerMessage(EventId = 2001, Level = LogLevel.Debug, Message = "Connecting to Redis")]
        public static partial void Connecting(ILogger logger);

        [LoggerMessage(EventId = 2002, Level = LogLevel.Information, Message = "Connected to Redis")]
        public static partial void Connected(ILogger logger);

        [LoggerMessage(EventId = 2003, Level = LogLevel.Warning, Message = "Redis connection to {EndPoint} failed: {FailureType}")]
        public static partial void ConnectionFailed(ILogger logger, Exception? exception, EndPoint? endPoint, ConnectionFailureType failureType);

        [LoggerMessage(EventId = 2004, Level = LogLevel.Information, Message = "Redis connection to {EndPoint} restored")]
        public static partial void ConnectionRestored(ILogger logger, EndPoint? endPoint);

        [LoggerMessage(EventId = 2005, Level = LogLevel.Debug, Message = "Redis connection to {EndPoint} still failing: {FailureType}")]
        public static partial void ConnectionStillFailing(ILogger logger, Exception? exception, EndPoint? endPoint, ConnectionFailureType failureType);

        [LoggerMessage(EventId = 2006, Level = LogLevel.Debug, Message = "Moved {Count} delayed messages to {QueueName}")]
        public static partial void DelayedMoved(ILogger logger, int count, string queueName);

        [LoggerMessage(EventId = 2007, Level = LogLevel.Warning, Message = "Moving the due delayed messages of {QueueName} failed; trying again")]
        public static partial void MoveFailed(ILogger logger, Exception exception, string queueName);

        [LoggerMessage(EventId = 2008, Level = LogLevel.Debug, Message = "Moving the due delayed messages of {QueueName} still fails; trying again")]
        public static partial void MoveStillFailing(ILogger logger, Exception exception, string queueName);

        [LoggerMessage(EventId = 2009, Level = LogLevel.Information, Message = "Moving the due delayed messages of {QueueName} works again")]
        public static partial void MoveRecovered(ILogger logger, string queueName);

        [LoggerMessage(EventId = 2010, Level = LogLevel.Warning, Message = "Message {MessageId} of {QueueName} was delivered {DeliveryCount} times without being acknowledged; moving it to {FailedQueueName}")]
        public static partial void DeliveryLimitReached(ILogger logger, string messageId, string queueName, int deliveryCount, string failedQueueName);

        [LoggerMessage(EventId = 2011, Level = LogLevel.Warning, Message = "The heartbeat of the messages held from {QueueName} failed; other apps claim them after {ClaimIdleTime} without one")]
        public static partial void HeartbeatFailed(ILogger logger, Exception exception, string queueName, TimeSpan claimIdleTime);

        [LoggerMessage(EventId = 2012, Level = LogLevel.Debug, Message = "The heartbeat of the messages held from {QueueName} still fails")]
        public static partial void HeartbeatStillFailing(ILogger logger, Exception exception, string queueName);

        [LoggerMessage(EventId = 2013, Level = LogLevel.Information, Message = "The heartbeat of the messages held from {QueueName} works again")]
        public static partial void HeartbeatRecovered(ILogger logger, string queueName);

        [LoggerMessage(EventId = 2014, Level = LogLevel.Warning, Message = "Returning {Count} unacknowledged messages of {QueueName} failed; other apps claim them after {ClaimIdleTime}")]
        public static partial void ReturningMessagesFailed(ILogger logger, Exception exception, int count, string queueName, TimeSpan claimIdleTime);

        [LoggerMessage(EventId = 2015, Level = LogLevel.Debug, Message = "Removed {Count} idle consumers without messages from {QueueName}")]
        public static partial void IdleConsumersRemoved(ILogger logger, int count, string queueName);

        [LoggerMessage(EventId = 2016, Level = LogLevel.Debug, Message = "Removing the idle consumers of {QueueName} failed")]
        public static partial void RemovingIdleConsumersFailed(ILogger logger, Exception exception, string queueName);

        [LoggerMessage(EventId = 2017, Level = LogLevel.Debug, Message = "Message {MessageId} of {QueueName} was claimed back by its own receiver (a late heartbeat); not delivered again while its job runs")]
        public static partial void ClaimedBackOwnMessage(ILogger logger, string messageId, string queueName);

        [LoggerMessage(EventId = 2018, Level = LogLevel.Information, Message = "This receiver took the lease of {QueueName} and reads it now")]
        public static partial void LeaseTaken(ILogger logger, string queueName);

        [LoggerMessage(EventId = 2019, Level = LogLevel.Warning, Message = "Another receiver holds the lease of {QueueName} now; this one stops reading")]
        public static partial void LeaseLost(ILogger logger, string queueName);

        [LoggerMessage(EventId = 2020, Level = LogLevel.Warning, Message = "Releasing the lease of {QueueName} failed; another receiver takes it after {LeaseTime}")]
        public static partial void ReleasingLeaseFailed(ILogger logger, Exception exception, string queueName, TimeSpan leaseTime);

        [LoggerMessage(EventId = 2021, Level = LogLevel.Information, Message = "Redis options changed: the connection uses them once it's lost and made again")]
        public static partial void OptionsChanged(ILogger logger);

        [LoggerMessage(EventId = 2022, Level = LogLevel.Error, Message = "Reloaded Redis options are invalid and were ignored; connecting with the last valid ones")]
        public static partial void InvalidOptionsIgnored(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 2023, Level = LogLevel.Information, Message = "The Redis connection was lost and the options changed: connecting with the new ones")]
        public static partial void ReconnectingWithNewOptions(ILogger logger);

        [LoggerMessage(EventId = 2024, Level = LogLevel.Warning, Message = "Connecting to Redis with the changed options failed; the old connection is kept, and the next use tries again")]
        public static partial void ReplacingConnectionFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 2025, Level = LogLevel.Debug, Message = "Connecting to Redis with the changed options still fails")]
        public static partial void ReplacingConnectionStillFailing(ILogger logger, Exception exception);
    }
}
