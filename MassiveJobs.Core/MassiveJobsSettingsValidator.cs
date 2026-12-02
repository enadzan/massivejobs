using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.Extensions.Options;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Checks the settings when MassiveJobs starts, and reports every problem at once.
    /// </summary>
    internal sealed class MassiveJobsSettingsValidator : IValidateOptions<MassiveJobsSettings>
    {
        public ValidateOptionsResult Validate(string name, MassiveJobsSettings settings)
        {
            var errors = new List<string>();

            if (settings.NamePrefix == null) errors.Add("NamePrefix is null (use \"\" for none)");
            else if (settings.NamePrefix.Any(char.IsWhiteSpace)) errors.Add($"NamePrefix '{settings.NamePrefix}' contains white space");

            if (settings.MaxDegreeOfParallelismPerWorker < 1) errors.Add($"MaxDegreeOfParallelismPerWorker is {settings.MaxDegreeOfParallelismPerWorker}: it must be 1 or more");
            if (settings.ImmediateWorkersCount < 0) errors.Add($"ImmediateWorkersCount is {settings.ImmediateWorkersCount}: it must not be negative");
            if (settings.LongRunningWorkersCount < 0) errors.Add($"LongRunningWorkersCount is {settings.LongRunningWorkersCount}: it must not be negative");
            if (settings.PublishBatchSize < 1) errors.Add("PublishBatchSize is 0: it must be 1 or more");

            if (settings.MaxQueueLength < 1 && settings.MaxQueueLength != QueueLength.NoLimit)
            {
                errors.Add($"MaxQueueLength is {settings.MaxQueueLength}: it must be 1 or more, or QueueLength.NoLimit (-1)");
            }

            if (settings.PeriodicSeedInterval <= TimeSpan.Zero) errors.Add($"PeriodicSeedInterval is {settings.PeriodicSeedInterval}: it must be positive");
            if (settings.UnknownJobTimeout < TimeSpan.Zero) errors.Add($"UnknownJobTimeout is {settings.UnknownJobTimeout}: it must not be negative");

            return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
        }
    }
}
