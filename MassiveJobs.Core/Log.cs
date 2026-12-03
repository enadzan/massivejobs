using System;

using Microsoft.Extensions.Logging;

namespace MassiveJobs.Core
{
    /// <summary>
    /// The library's log messages, source-generated (no boxing or template parsing per call, and nothing when the level is
    /// off). Event ids are stable: dashboards and filters may use them.
    /// </summary>
    internal static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "{Count} failed jobs weren't requeued: this app can't read them, and the queue they came from isn't known")]
        public static partial void FailedJobsNotRequeued(ILogger logger, int count);

        [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Requeued {Count} failed jobs")]
        public static partial void FailedJobsRequeued(ILogger logger, int count);

        [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Purged {Count} failed jobs")]
        public static partial void FailedJobsPurged(ILogger logger, long count);

        [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Started {WorkerCount} workers")]
        public static partial void WorkersStarted(ILogger logger, int workerCount);

        [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "Stopping workers: waiting at most {ShutdownTimeout} for the running jobs")]
        public static partial void WorkersStopping(ILogger logger, TimeSpan shutdownTimeout);

        [LoggerMessage(EventId = 6, Level = LogLevel.Information, Message = "Stopped workers")]
        public static partial void WorkersStopped(ILogger logger);

        [LoggerMessage(EventId = 7, Level = LogLevel.Information, Message = "Dropping a periodic run of job tag {JobTag}: it isn't registered in this app")]
        public static partial void PeriodicRunOfUnknownTag(ILogger logger, string? jobTag);

        [LoggerMessage(EventId = 8, Level = LogLevel.Warning, Message = "Dropping a message in {QueueName} that isn't a periodic run ({JobType})")]
        public static partial void NotAPeriodicRun(ILogger logger, string queueName, Type jobType);

        [LoggerMessage(EventId = 9, Level = LogLevel.Information, Message = "Dropping a run of periodic job {PeriodicJobId}: it isn't defined in this app")]
        public static partial void PeriodicRunUndefined(ILogger logger, string periodicJobId);

        [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "Dropping a run of periodic job {PeriodicJobId}: version {RunVersion}, this app has {Version}")]
        public static partial void PeriodicRunOfOtherVersion(ILogger logger, string periodicJobId, string runVersion, string version);

        [LoggerMessage(EventId = 11, Level = LogLevel.Debug, Message = "Dropping a copy of the {RunTime} run of periodic job {PeriodicJobId}")]
        public static partial void PeriodicRunCopy(ILogger logger, DateTime runTime, string periodicJobId);

        [LoggerMessage(EventId = 12, Level = LogLevel.Error, Message = "Failed publishing the next runs of the periodic jobs")]
        public static partial void PeriodicSeedFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 13, Level = LogLevel.Debug, Message = "Published the next run of {Count} periodic jobs")]
        public static partial void PeriodicJobsSeeded(ILogger logger, int count);

        [LoggerMessage(EventId = 14, Level = LogLevel.Warning, Message = "Abandoned job {JobType} failed after its timeout")]
        public static partial void AbandonedJobFailed(ILogger logger, Exception exception, Type jobType);

        [LoggerMessage(EventId = 15, Level = LogLevel.Warning, Message = "Abandoned job {JobType} finished after its timeout")]
        public static partial void AbandonedJobFinished(ILogger logger, Type jobType);

        [LoggerMessage(EventId = 16, Level = LogLevel.Error, Message = "Failed disposing abandoned job {JobType}")]
        public static partial void AbandonedJobDisposeFailed(ILogger logger, Exception exception, Type jobType);

        [LoggerMessage(EventId = 17, Level = LogLevel.Information, Message = "Starting MassiveJobs")]
        public static partial void Starting(ILogger logger);

        [LoggerMessage(EventId = 18, Level = LogLevel.Information, Message = "Stopping MassiveJobs")]
        public static partial void Stopping(ILogger logger);

        [LoggerMessage(EventId = 19, Level = LogLevel.Warning, Message = "Cancelling {JobCount} running jobs of {QueueName}: the shutdown timeout is over; they will run again")]
        public static partial void CancellingRunningJobs(ILogger logger, int jobCount, string queueName);

        [LoggerMessage(EventId = 20, Level = LogLevel.Warning, Message = "Jobs of {QueueName} didn't stop within {Timeout} of being cancelled; not waiting for them. Their messages are redelivered")]
        public static partial void JobsIgnoreCancellation(ILogger logger, string queueName, TimeSpan timeout);

        [LoggerMessage(EventId = 21, Level = LogLevel.Error, Message = "Worker {QueueName} failed while stopping")]
        public static partial void WorkerStopFailed(ILogger logger, Exception exception, string queueName);

        [LoggerMessage(EventId = 22, Level = LogLevel.Warning, Message = "Receiver for {QueueName} stopped delivering messages")]
        public static partial void ReceiverStopped(ILogger logger, string queueName);

        [LoggerMessage(EventId = 23, Level = LogLevel.Error, Message = "Worker {QueueName} failed")]
        public static partial void WorkerFailed(ILogger logger, Exception exception, string queueName);

        [LoggerMessage(EventId = 24, Level = LogLevel.Information, Message = "Restarting worker {QueueName} in {Delay}")]
        public static partial void WorkerRestarting(ILogger logger, string queueName, TimeSpan delay);

        [LoggerMessage(EventId = 25, Level = LogLevel.Warning, Message = "Failed disposing the receiver for {QueueName}")]
        public static partial void ReceiverDisposeFailed(ILogger logger, Exception exception, string queueName);

        [LoggerMessage(EventId = 26, Level = LogLevel.Error, Message = "Moving undeserializable message (type tag {TypeTag}) from {QueueName} to {FailedQueueName}: {Error}")]
        public static partial void MovingUnreadableMessage(ILogger logger, string? typeTag, string queueName, string failedQueueName, string error);

        [LoggerMessage(EventId = 27, Level = LogLevel.Warning, Message = "Failed acknowledging finished jobs of {QueueName}; they will run again")]
        public static partial void AckFailed(ILogger logger, Exception exception, string queueName);

        [LoggerMessage(EventId = 28, Level = LogLevel.Information, Message = "Job {JobType} was cancelled by the shutdown ({Error}); it will run again")]
        public static partial void JobCancelledByShutdown(ILogger logger, Type jobType, string error);

        [LoggerMessage(EventId = 29, Level = LogLevel.Error, Message = "Job {JobType} failed (previous retries: {Retries})")]
        public static partial void JobFailed(ILogger logger, Exception exception, Type jobType, int retries);

        [LoggerMessage(EventId = 30, Level = LogLevel.Warning, Message = "Job tag {JobTag} in {QueueName} isn't registered in this app; delaying its messages for an app that knows it (after {UnknownJobTimeout} they go to {FailedQueueName})")]
        public static partial void UnknownJobTag(ILogger logger, string jobTag, string queueName, TimeSpan unknownJobTimeout, string failedQueueName);

        [LoggerMessage(EventId = 31, Level = LogLevel.Error, Message = "In-memory receiver for {QueueName} failed")]
        public static partial void InMemoryReceiverFailed(ILogger logger, Exception exception, string queueName);

        [LoggerMessage(EventId = 32, Level = LogLevel.Debug, Message = "Disposing {Type}")]
        public static partial void Disposing(ILogger logger, Type type);

        [LoggerMessage(EventId = 33, Level = LogLevel.Debug, Message = "Disposed {Type}")]
        public static partial void Disposed(ILogger logger, Type type);

        [LoggerMessage(EventId = 34, Level = LogLevel.Error, Message = "Failed disposing {Type}")]
        public static partial void DisposeFailed(ILogger logger, Exception exception, Type type);

        [LoggerMessage(EventId = 35, Level = LogLevel.Information, Message = "Skipping the {RunTime} run of periodic job {PeriodicJobId}: the job of an earlier run may run until {InFlightUntil}")]
        public static partial void PeriodicRunSkipped(ILogger logger, DateTime runTime, string periodicJobId, DateTime inFlightUntil);

        [LoggerMessage(EventId = 36, Level = LogLevel.Warning, Message = "Failed reporting that the job of periodic job {PeriodicJobId} finished; its next runs are skipped until the time allowed for all its attempts is over")]
        public static partial void PeriodicDoneFailed(ILogger logger, Exception exception, string periodicJobId);

        [LoggerMessage(EventId = 37, Level = LogLevel.Information, Message = "Skipping continuation {ContinuationTag} of job {JobTag}: it runs {When}, and the job {Outcome}")]
        public static partial void ContinuationSkipped(ILogger logger, string? continuationTag, string? jobTag, JobContinuation when, string outcome);

        [LoggerMessage(EventId = 38, Level = LogLevel.Warning, Message = "Continuation {ContinuationTag} of job {JobTag} can't be read; moving it to {FailedQueue}: {Error}")]
        public static partial void ContinuationUnreadable(ILogger logger, string? continuationTag, string? jobTag, string failedQueue, string error);
    }
}
