using System;

using Microsoft.Extensions.Logging;

using RabbitMQ.Client;

namespace MassiveJobs.RabbitMqBroker
{
    /// <summary>
    /// The library's log messages, source-generated (no boxing or template parsing per call, and nothing when the level is
    /// off). Event ids are stable: dashboards and filters may use them.
    /// </summary>
    internal static partial class Log
    {
        [LoggerMessage(EventId = 1001, Level = LogLevel.Debug, Message = "Failed closing the RabbitMQ channel for {QueueName}")]
        public static partial void ChannelCloseFailed(ILogger logger, Exception exception, string queueName);

        [LoggerMessage(EventId = 1002, Level = LogLevel.Debug, Message = "Connecting to RabbitMQ")]
        public static partial void Connecting(ILogger logger);

        [LoggerMessage(EventId = 1003, Level = LogLevel.Information, Message = "Connected to RabbitMQ")]
        public static partial void Connected(ILogger logger);

        [LoggerMessage(EventId = 1004, Level = LogLevel.Debug, Message = "RabbitMQ connection closed by the application")]
        public static partial void ConnectionClosedByApplication(ILogger logger);

        [LoggerMessage(EventId = 1005, Level = LogLevel.Warning, Message = "RabbitMQ connection shut down: {Initiator} {ReplyCode} {ReplyText}")]
        public static partial void ConnectionShutDown(ILogger logger, ShutdownInitiator initiator, ushort replyCode, string replyText);

        [LoggerMessage(EventId = 1006, Level = LogLevel.Warning, Message = "RabbitMQ connection blocked: {Reason}")]
        public static partial void ConnectionBlocked(ILogger logger, string reason);

        [LoggerMessage(EventId = 1007, Level = LogLevel.Information, Message = "RabbitMQ connection unblocked")]
        public static partial void ConnectionUnblocked(ILogger logger);

        [LoggerMessage(EventId = 1008, Level = LogLevel.Error, Message = "RabbitMQ callback exception")]
        public static partial void CallbackException(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 1009, Level = LogLevel.Warning, Message = "Failed disposing RabbitMQ connection")]
        public static partial void ConnectionDisposeFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 1010, Level = LogLevel.Warning, Message = "Failed closing the channel that browsed {QueueName}; its held messages return when the connection closes")]
        public static partial void BrowseChannelCloseFailed(ILogger logger, Exception exception, string queueName);

        [LoggerMessage(EventId = 1011, Level = LogLevel.Warning, Message = "Publishing to {Exchange}/{RoutingKey} failed on a closed channel; retrying on a new channel")]
        public static partial void PublishRetrying(ILogger logger, Exception exception, string exchange, string routingKey);

        [LoggerMessage(EventId = 1012, Level = LogLevel.Debug, Message = "Failed disposing a publisher channel")]
        public static partial void PublisherChannelDisposeFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 1013, Level = LogLevel.Information, Message = "RabbitMQ options changed: new connections use them")]
        public static partial void OptionsChanged(ILogger logger);

        [LoggerMessage(EventId = 1014, Level = LogLevel.Error, Message = "Reloaded RabbitMQ options are invalid and were ignored; connecting with the last valid ones")]
        public static partial void InvalidOptionsIgnored(ILogger logger, Exception exception);
    }
}
