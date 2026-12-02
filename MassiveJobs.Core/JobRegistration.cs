using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

using MassiveJobs.Core.ReflectionUtilities;

namespace MassiveJobs.Core
{
    /// <summary>
    /// A job this app knows: its type, the type of its arguments, and the tag its messages carry.
    /// </summary>
    public sealed class JobRegistration
    {
        private JobRegistration(Type jobType, Type argsType, string tag)
        {
            JobType = jobType;
            ArgsType = argsType;
            Tag = tag;
            PeriodicJobs = ReadPeriodicJobs(jobType, argsType);
        }

        public Type JobType { get; }

        /// <summary>The type of the arguments; <see cref="VoidArgs"/> for a job without arguments.</summary>
        public Type ArgsType { get; }

        public string Tag { get; }

        /// <summary>The periodic jobs of the job's <see cref="PeriodicJobAttribute"/>s.</summary>
        internal IReadOnlyList<PeriodicJobDefinition> PeriodicJobs { get; }

        /// <summary>
        /// Registers <paramref name="jobType"/>. <paramref name="argsType"/> is needed only for a class that isn't a
        /// <c>Job</c>/<c>JobAsync</c> and has more than one <c>Perform</c> method. Throws if the type can't be a job.
        /// </summary>
        internal static JobRegistration Create(Type jobType, string tag = null, Type argsType = null)
        {
            if (jobType == null) throw new ArgumentNullException(nameof(jobType));

            if (jobType.IsAbstract || jobType.IsInterface || jobType.ContainsGenericParameters)
            {
                throw new ArgumentException($"{jobType} can't be a job: it must be a concrete, closed class", nameof(jobType));
            }

            argsType = argsType ?? InferArgsType(jobType);

            // Throws if there's no Perform method for these arguments.
            ReflectionCache.GetJobReflectionInfo(jobType, argsType);

            tag = tag ?? jobType.GetCustomAttribute<JobTagAttribute>(false)?.Tag ?? jobType.FullName;

            if (string.IsNullOrWhiteSpace(tag)) throw new ArgumentException($"The tag of job {jobType} is empty", nameof(tag));

            return new JobRegistration(jobType, argsType, tag);
        }

        /// <summary>
        /// The jobs in <paramref name="assembly"/>: concrete classes derived from <c>Job</c> or <c>JobAsync</c>.
        /// </summary>
        internal static IEnumerable<JobRegistration> FromAssembly(Assembly assembly)
        {
            if (assembly == null) throw new ArgumentNullException(nameof(assembly));

            return assembly.GetTypes()
                .Where(t => t.IsClass && !t.IsAbstract && !t.ContainsGenericParameters && GetBaseArgsType(t) != null)
                .Select(t => Create(t));
        }

        private static Type InferArgsType(Type jobType)
        {
            var fromBase = GetBaseArgsType(jobType);
            if (fromBase != null) return fromBase;

            // A plain class with Perform(), Perform(CancellationToken), Perform(TArgs) or Perform(TArgs, CancellationToken).
            var argsTypes = jobType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == "Perform")
                .Select(m => GetPerformArgsType(m.GetParameters()))
                .Where(t => t != null)
                .Distinct()
                .ToList();

            if (argsTypes.Count == 1) return argsTypes[0];

            throw new ArgumentException(argsTypes.Count == 0
                ? $"{jobType} can't be a job: it has no Perform method"
                : $"{jobType} has Perform methods for several argument types: register it with the arguments type (WithJob<TJob, TArgs>)");
        }

        private static Type GetBaseArgsType(Type type)
        {
            for (var t = type; t != null; t = t.BaseType)
            {
                if (!t.IsGenericType) continue;

                var definition = t.GetGenericTypeDefinition();
                if (definition == typeof(JobAsync<,>)) return t.GetGenericArguments()[1];
                if (definition == typeof(JobAsync<>)) return typeof(VoidArgs);
            }

            return null;
        }

        private static Type GetPerformArgsType(ParameterInfo[] parameters)
        {
            switch (parameters.Length)
            {
                case 0:
                    return typeof(VoidArgs);
                case 1:
                    return parameters[0].ParameterType == typeof(CancellationToken) ? typeof(VoidArgs) : parameters[0].ParameterType;
                case 2:
                    return parameters[1].ParameterType == typeof(CancellationToken) ? parameters[0].ParameterType : null;
                default:
                    return null;
            }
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
                attribute.TimeoutMs > 0 ? attribute.TimeoutMs : (int?)null);
        }

        public override string ToString() => $"{Tag} ({JobType})";
    }
}
