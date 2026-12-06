using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

using Microsoft.Extensions.DependencyInjection;

using MassiveJobs.Core.Generated;

namespace MassiveJobs.Core
{
    /// <summary>
    /// A job this app knows: its type, the type of its arguments, and the tag its messages carry.
    /// </summary>
    public sealed class JobRegistration
    {
        private JobRegistration(Type jobType, Type argsType, string tag, JobInvoker invoker, Func<IServiceProvider, object> createJob)
        {
            JobType = jobType;
            ArgsType = argsType;
            Tag = tag;
            Invoker = invoker;
            CreateJob = createJob;
            PeriodicJobs = ReadPeriodicJobs(jobType, argsType);
            (MaxRetries, RetrySeconds) = ReadRetry(jobType);
        }

        public Type JobType { get; }

        /// <summary>The type of the arguments; <see cref="VoidArgs"/> for a job without arguments.</summary>
        public Type ArgsType { get; }

        public string Tag { get; }

        /// <summary>The periodic jobs of the job's <see cref="PeriodicJobAttribute"/>s.</summary>
        internal IReadOnlyList<PeriodicJobDefinition> PeriodicJobs { get; }

        /// <summary>The retries of the job's <see cref="JobRetryAttribute"/>; null without one (<see cref="MassiveJobsOptions.MaxRetries"/>).</summary>
        internal int? MaxRetries { get; }

        /// <summary>The delays of the job's <see cref="JobRetryAttribute"/>; null for the default ones.</summary>
        internal IReadOnlyList<int>? RetrySeconds { get; }

        /// <summary>How many times the job is retried in this app.</summary>
        internal int GetMaxRetries(MassiveJobsOptions options) => MaxRetries ?? options.MaxRetries;

        /// <summary>Calls the job's <c>Perform</c>.</summary>
        internal JobInvoker Invoker { get; }

        /// <summary>
        /// Creates the job in a scope. ActivatorUtilities picks the constructor deterministically and resolves its
        /// parameters from the scope, including a scoped IJobPublisher (M2).
        /// </summary>
        internal Func<IServiceProvider, object> CreateJob { get; }

        /// <summary>
        /// Registers <typeparamref name="TJob"/>. A class derived from <c>Job</c>/<c>JobAsync</c> runs through its base
        /// class; a plain class through the invoker MassiveJobs' source generator generated for it.
        /// <paramref name="argsType"/> is needed only for a plain class with <c>Perform</c> methods for several argument
        /// types. Throws if the type can't be a job.
        /// </summary>
        internal static JobRegistration Create<[JobTypeArgument, DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob>(
            string? tag = null, Type? argsType = null)
        {
            var jobType = typeof(TJob);

            if (!jobType.IsClass || jobType.IsAbstract)
            {
                throw new ArgumentException($"{jobType} can't be a job: it must be a concrete class", nameof(TJob));
            }

            JobInvoker invoker;
            var baseArgsType = GetBaseArgsType(jobType);
            if (baseArgsType != null)
            {
                if (argsType != null && argsType != baseArgsType)
                {
                    throw new ArgumentException($"{jobType} takes {baseArgsType}, not {argsType}", nameof(argsType));
                }

                argsType = baseArgsType;
                invoker = typeof(ISyncJobPerformer).IsAssignableFrom(jobType) ? SyncBaseClassInvoker : AsyncBaseClassInvoker;
            }
            else
            {
                var plain = FindPlainJob(jobType, argsType);
                argsType = plain.ArgsType;
                invoker = plain.Invoker;
            }

            tag = tag ?? jobType.GetCustomAttribute<JobTagAttribute>(false)?.Tag ?? jobType.FullName;

            if (string.IsNullOrWhiteSpace(tag)) throw new ArgumentException($"The tag of job {jobType} is empty", nameof(tag));

            return new JobRegistration(jobType, argsType, tag!, invoker, sp => ActivatorUtilities.CreateInstance<TJob>(sp)!);
        }

        /// <summary>
        /// Registers <typeparamref name="TJob"/> with the arguments <typeparamref name="TArgs"/>: see <see cref="Create{TJob}"/>.
        /// </summary>
        internal static JobRegistration Create<[JobTypeArgument, DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob,
            [JobArgsTypeArgument] TArgs>(string? tag = null)
            => Create<TJob>(tag, typeof(TArgs));

        /// <summary>
        /// The jobs in <paramref name="assembly"/>: concrete classes derived from <c>Job</c> or <c>JobAsync</c>, as MassiveJobs'
        /// source generator listed them when the assembly was compiled.
        /// </summary>
        internal static IEnumerable<JobRegistration> FromAssembly(Assembly assembly)
        {
            if (assembly == null) throw new ArgumentNullException(nameof(assembly));

            var generated = GeneratedJobRegistry.ForAssembly(assembly) ?? throw new InvalidOperationException(
                $"Assembly {assembly.GetName().Name} has no jobs generated by MassiveJobs' source generator. The generator runs in " +
                "projects that reference the MassiveJobs.Core package (with a project reference to MassiveJobs.Core, reference " +
                "MassiveJobs.Core.Generators as an analyzer).");

            return generated.Jobs.Select(create => create()).ToList();
        }

        // A class derived from JobAsync<…> is awaited. One derived from Job<…> is synchronous: the runner runs it on the
        // thread pool, like a plain class's synchronous Perform, so an explicit timeout can abandon it.
        private static readonly JobInvoker AsyncBaseClassInvoker =
            new JobInvoker(true, (job, args, ct) => ((IJobPerformer)job).PerformAsync(args, ct));

        private static readonly JobInvoker SyncBaseClassInvoker =
            new JobInvoker(false, (job, args, ct) => { ((ISyncJobPerformer)job).Perform(args); return null; });

        private static PlainJobInvoker FindPlainJob(Type jobType, Type? argsType)
        {
            var found = GeneratedJobRegistry.FindPlainJob(jobType);

            if (found.Count == 0)
            {
                throw new ArgumentException(
                    $"{jobType} isn't derived from Job or JobAsync, and MassiveJobs' source generator generated no invoker for it. " +
                    $"The generator generates one at each WithJob<{jobType.Name}>() call it compiles: is that call in a project that " +
                    "references the MassiveJobs.Core package?", nameof(jobType));
            }

            if (argsType != null)
            {
                return found.FirstOrDefault(p => p.ArgsType == argsType) ?? throw new ArgumentException(
                    $"{jobType} has no generated invoker for arguments {argsType} (only for {string.Join(", ", found.Select(p => p.ArgsType.Name))}): " +
                    $"register it with WithJob<{jobType.Name}, {argsType.Name}>()", nameof(argsType));
            }

            if (found.Count > 1)
            {
                throw new ArgumentException(
                    $"{jobType} has Perform methods for several argument types: register it with the arguments type (WithJob<TJob, TArgs>)");
            }

            return found[0];
        }

        private static Type? GetBaseArgsType(Type type)
        {
            for (Type? t = type; t != null; t = t.BaseType)
            {
                if (!t.IsGenericType) continue;

                var definition = t.GetGenericTypeDefinition();
                if (definition == typeof(JobBase<,>)) return t.GetGenericArguments()[1];
                if (definition == typeof(JobBase<>)) return typeof(VoidArgs);
            }

            return null;
        }

        private static (int? MaxRetries, IReadOnlyList<int>? RetrySeconds) ReadRetry(Type jobType)
        {
            var attribute = jobType.GetCustomAttribute<JobRetryAttribute>(true);
            if (attribute == null) return (null, null);

            if (attribute.MaxRetries < 0)
            {
                throw new ArgumentException($"Invalid [JobRetry] on {jobType}: the retries can't be negative ({attribute.MaxRetries})");
            }

            if (attribute.RetrySeconds.Any(s => s < 0))
            {
                throw new ArgumentException($"Invalid [JobRetry] on {jobType}: a delay can't be negative");
            }

            return (attribute.MaxRetries, attribute.RetrySeconds.Count > 0 ? attribute.RetrySeconds : null);
        }

        private static IReadOnlyList<PeriodicJobDefinition> ReadPeriodicJobs(Type jobType, Type argsType)
        {
            var attributes = jobType.GetCustomAttributes<PeriodicJobAttribute>(false).ToList();
            if (attributes.Count == 0) return Array.Empty<PeriodicJobDefinition>();

            var definitions = new List<PeriodicJobDefinition>();
            var errors = new List<string>();

            foreach (var attribute in attributes)
            {
                try
                {
                    definitions.Add(ToDefinition(jobType, argsType, attribute));
                }
                catch (Exception ex) when (ex is ArgumentException || ex is TimeZoneNotFoundException || ex is InvalidTimeZoneException)
                {
                    errors.Add($"periodic job '{attribute.Id}': {ex.Message}");
                }
            }

            if (errors.Count > 0)
            {
                throw new ArgumentException($"Invalid [PeriodicJob] attributes on {jobType}:\n- {string.Join("\n- ", errors)}");
            }

            return definitions;
        }

        private static PeriodicJobDefinition ToDefinition(Type jobType, Type argsType, PeriodicJobAttribute attribute)
        {
            if (string.IsNullOrWhiteSpace(attribute.Id)) throw new ArgumentException("the id is empty");

            if (argsType != typeof(VoidArgs) && argsType != typeof(string))
            {
                throw new ArgumentException($"the job takes {argsType.Name}: a periodic job takes no arguments, or a string (its Config)");
            }

            if (attribute.Config != null && argsType != typeof(string))
            {
                throw new ArgumentException("it has a Config, but the job takes no string argument for it");
            }

            if (attribute.TimeoutMs < 0) throw new ArgumentException("the timeout is negative");

            PeriodicSchedule schedule;
            if (attribute.CronExpression != null)
            {
                schedule = PeriodicSchedule.Cron(attribute.CronExpression, attribute.TimeZone);
            }
            else
            {
                if (attribute.TimeZone != null) throw new ArgumentException("a time zone applies to cron expressions only");
                schedule = PeriodicSchedule.Every(attribute.IntervalSeconds);
            }

            return new PeriodicJobDefinition(attribute.Id, jobType, argsType, attribute.Config, schedule,
                attribute.TimeoutMs > 0 ? attribute.TimeoutMs : (int?)null, disableConcurrentExecution: attribute.DisableConcurrentExecution);
        }

        public override string ToString() => $"{Tag} ({JobType})";
    }
}
