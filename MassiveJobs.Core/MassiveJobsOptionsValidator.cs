using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.Extensions.Options;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Checks the options when MassiveJobs starts, and reports every problem at once.
    /// </summary>
    internal sealed class MassiveJobsOptionsValidator : IValidateOptions<MassiveJobsOptions>
    {
        public ValidateOptionsResult Validate(string? name, MassiveJobsOptions options)
        {
            var errors = new List<string>();

            if (options.NamePrefix == null) errors.Add("NamePrefix is null (use \"\" for none)");
            else if (options.NamePrefix.Any(char.IsWhiteSpace)) errors.Add($"NamePrefix '{options.NamePrefix}' contains white space");

            if (options.MaxDegreeOfParallelismPerWorker < 1) errors.Add($"MaxDegreeOfParallelismPerWorker is {options.MaxDegreeOfParallelismPerWorker}: it must be 1 or more");

            // A worker holds at least as many messages as it runs at once, and the prefetch count is a ushort.
            if (options.MaxDegreeOfParallelismPerWorker > ushort.MaxValue)
            {
                errors.Add($"MaxDegreeOfParallelismPerWorker is {options.MaxDegreeOfParallelismPerWorker}: it must be at most {ushort.MaxValue}");
            }
            if (options.ImmediateWorkersCount < 0) errors.Add($"ImmediateWorkersCount is {options.ImmediateWorkersCount}: it must not be negative");
            if (options.LongRunningWorkersCount < 0) errors.Add($"LongRunningWorkersCount is {options.LongRunningWorkersCount}: it must not be negative");
            if (options.PublishBatchSize < 1) errors.Add("PublishBatchSize is 0: it must be 1 or more");

            if (options.MaxQueueLength < 1 && options.MaxQueueLength != QueueLength.NoLimit)
            {
                errors.Add($"MaxQueueLength is {options.MaxQueueLength}: it must be 1 or more, or QueueLength.NoLimit (-1)");
            }

            if (options.PeriodicSeedInterval <= TimeSpan.Zero) errors.Add($"PeriodicSeedInterval is {options.PeriodicSeedInterval}: it must be positive");
            if (options.UnknownJobTimeout < TimeSpan.Zero) errors.Add($"UnknownJobTimeout is {options.UnknownJobTimeout}: it must not be negative");
            if (options.ShutdownTimeout < TimeSpan.Zero) errors.Add($"ShutdownTimeout is {options.ShutdownTimeout}: it must not be negative");
            if (options.MaxRetries < 0) errors.Add($"MaxRetries is {options.MaxRetries}: it must not be negative");
            if (options.LongRunningThreshold <= TimeSpan.Zero) errors.Add($"LongRunningThreshold is {options.LongRunningThreshold}: it must be positive");

            return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
        }
    }
}
