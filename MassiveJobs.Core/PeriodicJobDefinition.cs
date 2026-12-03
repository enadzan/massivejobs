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
            Func<JobRegistration>? createRegistration = null, bool disableConcurrentExecution = false)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A periodic job needs an id", nameof(id));

            if (disableConcurrentExecution && !(timeoutMs > 0))
            {
                throw new ArgumentException("DisableConcurrentExecution needs a TimeoutMs: without one, a job whose report that it finished is lost would block the next runs for good",
                    nameof(timeoutMs));
            }

            Id = id;
            JobType = jobType ?? throw new ArgumentNullException(nameof(jobType));
            ArgsType = argsType ?? throw new ArgumentNullException(nameof(argsType));
            Args = args;
            Schedule = schedule ?? throw new ArgumentNullException(nameof(schedule));
            TimeoutMs = timeoutMs;
            CreateRegistration = createRegistration;
            DisableConcurrentExecution = disableConcurrentExecution;
        }

        public string Id { get; }
        public Type JobType { get; }
        public Type ArgsType { get; }
        public object? Args { get; }
        public PeriodicSchedule Schedule { get; }
        public int? TimeoutMs { get; }

        /// <summary>
        /// A run is skipped while the job of an earlier one hasn't finished (<see cref="PeriodicJobAttribute.DisableConcurrentExecution"/>).
        /// </summary>
        public bool DisableConcurrentExecution { get; }

        /// <summary>
        /// Registers the job, for a definition that isn't one of a registered job's attributes (tests define periodic
        /// jobs without attributes).
        /// </summary>
        public Func<JobRegistration>? CreateRegistration { get; }

        public static PeriodicJobDefinition For<[JobTypeArgument, DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob>(
            string id, PeriodicSchedule schedule, int? timeoutMs = null, bool disableConcurrentExecution = false)
            => new PeriodicJobDefinition(id, typeof(TJob), typeof(VoidArgs), null, schedule, timeoutMs, () => JobRegistration.Create<TJob, VoidArgs>(),
                disableConcurrentExecution);

        public static PeriodicJobDefinition For<[JobTypeArgument, DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob,
            [JobArgsTypeArgument] TArgs>(string id, PeriodicSchedule schedule, TArgs args, int? timeoutMs = null,
            bool disableConcurrentExecution = false)
            => new PeriodicJobDefinition(id, typeof(TJob), typeof(TArgs), args, schedule, timeoutMs, () => JobRegistration.Create<TJob, TArgs>(),
                disableConcurrentExecution);
    }
}
