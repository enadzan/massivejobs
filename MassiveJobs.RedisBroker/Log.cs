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
    }
}
