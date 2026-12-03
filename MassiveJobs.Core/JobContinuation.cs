namespace MassiveJobs.Core
{
    /// <summary>
    /// When a continuation (<see cref="JobInfo.ContinueWith"/>) runs. A job has finished when it succeeded, or failed and
    /// went to the failed queue (out of retries); a failed attempt that will be retried doesn't count.
    /// </summary>
    public enum JobContinuation
    {
        /// <summary>When the job succeeded.</summary>
        OnSuccess = 0,

        /// <summary>When the job failed: it went to the failed queue, or it's a continuation that was skipped.</summary>
        OnFailure = 1,

        /// <summary>When the job finished, whether it succeeded or failed.</summary>
        OnFinish = 2
    }
}
