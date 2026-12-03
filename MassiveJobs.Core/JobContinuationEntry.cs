using System;

namespace MassiveJobs.Core
{
    /// <summary>
    /// A continuation of a job (<see cref="JobInfo.ContinueWith"/>). The publisher turns <see cref="Job"/> into
    /// <see cref="Tag"/> and <see cref="Body"/>, which the message carries; a job read from a message has only those, and
    /// the worker publishes them unchanged.
    /// </summary>
    internal sealed class JobContinuationEntry
    {
        public JobContinuation When { get; set; }

        /// <summary>How long after the job has finished the continuation is delivered; null: at once.</summary>
        public TimeSpan? Delay { get; set; }

        /// <summary>The continuation as it was added; null once read from a message.</summary>
        public JobInfo? Job { get; set; }

        /// <summary>The continuation's job tag: the type of the message it's published as.</summary>
        public string? Tag { get; set; }

        /// <summary>The continuation's envelope, its own continuations included.</summary>
        public byte[]? Body { get; set; }
    }
}
