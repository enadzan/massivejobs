using System;
using System.Diagnostics.CodeAnalysis;

using MassiveJobs.Core.Generated;

namespace MassiveJobs.Core
{
    /// <summary>
    /// A periodic job: one <see cref="PeriodicJobAttribute"/> of a registered job. Every app that runs workers keeps the
    /// next run of each of its periodic jobs in the broker; a run publishes the job and the run after it. To stop a
    /// periodic job, remove its attribute: its pending run is dropped when it comes due. Changing the definition (job,
    /// arguments, schedule or timeout) makes a new version, which replaces the old one.
    /// </summary>
    internal sealed class PeriodicJobDefinition
    {
        public PeriodicJobDefinition(string id, Type jobType, Type argsType, object? args, PeriodicSchedule schedule, int? timeoutMs = null,
            Func<JobRegistration>? createRegistration = null)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A periodic job needs an id", nameof(id));

            Id = id;
            JobType = jobType ?? throw new ArgumentNullException(nameof(jobType));
            ArgsType = argsType ?? throw new ArgumentNullException(nameof(argsType));
            Args = args;
            Schedule = schedule ?? throw new ArgumentNullException(nameof(schedule));
            TimeoutMs = timeoutMs;
            CreateRegistration = createRegistration;
        }

        public string Id { get; }
        public Type JobType { get; }
        public Type ArgsType { get; }
        public object? Args { get; }
        public PeriodicSchedule Schedule { get; }
        public int? TimeoutMs { get; }

        /// <summary>
        /// Registers the job, for a definition that isn't one of a registered job's attributes (tests define periodic
        /// jobs without attributes).
        /// </summary>
        public Func<JobRegistration>? CreateRegistration { get; }

        public static PeriodicJobDefinition For<[JobTypeArgument, DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob>(
            string id, PeriodicSchedule schedule, int? timeoutMs = null)
            => new PeriodicJobDefinition(id, typeof(TJob), typeof(VoidArgs), null, schedule, timeoutMs, () => JobRegistration.Create<TJob, VoidArgs>());

        public static PeriodicJobDefinition For<[JobTypeArgument, DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob,
            [JobArgsTypeArgument] TArgs>(string id, PeriodicSchedule schedule, TArgs args, int? timeoutMs = null)
            => new PeriodicJobDefinition(id, typeof(TJob), typeof(TArgs), args, schedule, timeoutMs, () => JobRegistration.Create<TJob, TArgs>());
    }
}
