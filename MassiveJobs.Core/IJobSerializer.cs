using System;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Turns a job into a message body and back. The body doesn't name the job's type: the message carries the job's
    /// tag, and the worker looks up the types in the <see cref="JobRegistry"/> before deserializing.
    /// </summary>
    public interface IJobSerializer
    {
        byte[] Serialize(JobInfo jobInfo);

        JobInfo Deserialize(ReadOnlySpan<byte> data, Type jobType, Type argsType);
    }
}
