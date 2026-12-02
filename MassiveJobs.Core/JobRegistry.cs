using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace MassiveJobs.Core
{
    /// <summary>
    /// The jobs this app knows, registered in code at startup (<see cref="MassiveJobsBuilder.WithJob{TJob}"/>,
    /// <see cref="MassiveJobsBuilder.WithJobsFromAssembly"/>). A message names its job by
    /// tag; a worker runs only registered jobs, so a message can't make it run any other type (H5).
    /// <para>
    /// Every app keeps its own registry: nothing is stored in the broker. Apps that publish a job and apps that run it
    /// must register it under the same tag.
    /// </para>
    /// </summary>
    public sealed class JobRegistry
    {
        private readonly Dictionary<string, JobRegistration> _byTag = new Dictionary<string, JobRegistration>(StringComparer.Ordinal);
        private readonly Dictionary<Type, JobRegistration> _byType = new Dictionary<Type, JobRegistration>();

        internal JobRegistry(IEnumerable<JobRegistration> registrations, IEnumerable<PeriodicJobDefinition>? periodicJobs = null)
        {
            foreach (var registration in registrations) Add(registration);

            if (periodicJobs == null) return;

            foreach (var definition in periodicJobs)
            {
                if (_byType.TryGetValue(definition.JobType, out var existing))
                {
                    if (existing.ArgsType != definition.ArgsType)
                    {
                        throw new InvalidOperationException(
                            $"Periodic job '{definition.Id}' runs {definition.JobType} with {definition.ArgsType}, but the job is registered with {existing.ArgsType}");
                    }

                    continue;
                }

                var create = definition.CreateRegistration ?? throw new InvalidOperationException(
                    $"Periodic job '{definition.Id}' runs {definition.JobType}, which isn't registered");
                Add(create());
            }
        }

        public IReadOnlyCollection<JobRegistration> Registrations => _byTag.Values;

        public bool TryGetByTag(string? tag, [NotNullWhen(true)] out JobRegistration? registration)
        {
            registration = null;
            return tag != null && _byTag.TryGetValue(tag, out registration);
        }

        public bool TryGetByType(Type? jobType, [NotNullWhen(true)] out JobRegistration? registration)
        {
            registration = null;
            return jobType != null && _byType.TryGetValue(jobType, out registration);
        }

        /// <summary>
        /// The registration of a job to publish or run. Throws if the job isn't registered, or is registered with other
        /// arguments.
        /// </summary>
        internal JobRegistration GetRegistration(JobInfo job)
        {
            if (!TryGetByType(job.JobType, out var registration))
            {
                throw new InvalidOperationException(
                    $"Job {job.JobType} isn't registered. Register it with WithJob<{job.JobType?.Name}>() or WithJobsFromAssembly(...).");
            }

            if (registration.ArgsType != job.ArgsType)
            {
                throw new InvalidOperationException(
                    $"Job {job.JobType} is registered with arguments {registration.ArgsType}, not {job.ArgsType}");
            }

            return registration;
        }

        private void Add(JobRegistration registration)
        {
            if (_byType.TryGetValue(registration.JobType, out var sameType))
            {
                if (sameType.Tag == registration.Tag && sameType.ArgsType == registration.ArgsType) return;

                throw new InvalidOperationException($"Job {registration.JobType} is registered twice: as {sameType} and as {registration}");
            }

            if (_byTag.TryGetValue(registration.Tag, out var sameTag))
            {
                throw new InvalidOperationException($"Job tag '{registration.Tag}' is registered for {sameTag.JobType} and for {registration.JobType}");
            }

            _byTag.Add(registration.Tag, registration);
            _byType.Add(registration.JobType, registration);
        }
    }
}
