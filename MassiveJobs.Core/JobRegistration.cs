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
        }

        public Type JobType { get; }

        /// <summary>The type of the arguments; <see cref="VoidArgs"/> for a job without arguments.</summary>
        public Type ArgsType { get; }

        public string Tag { get; }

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

        public override string ToString() => $"{Tag} ({JobType})";
    }
}
