using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace MassiveJobs.Core.Generated
{
    /// <summary>
    /// Reads what MassiveJobs' source generator wrote into each assembly (<see cref="GeneratedJobsAttribute"/>), once.
    /// </summary>
    internal static class GeneratedJobRegistry
    {
        private static readonly ConcurrentDictionary<Assembly, GeneratedJobsCollector?> Assemblies = new ConcurrentDictionary<Assembly, GeneratedJobsCollector?>();

        /// <summary>The assembly's generated jobs; null if the generator didn't run for it.</summary>
        public static GeneratedJobsCollector? ForAssembly(Assembly assembly) => Assemblies.GetOrAdd(assembly, Load);

        /// <summary>
        /// The invokers generated for a plain-class job: in its own assembly, or in any loaded one (the generator writes
        /// them where <c>WithJob&lt;T&gt;()</c> is called, which may be another assembly than the job's).
        /// </summary>
        public static IReadOnlyList<PlainJobInvoker> FindPlainJob(Type jobType)
        {
            var found = Find(ForAssembly(jobType.Assembly), jobType);
            if (found.Count > 0) return found;

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly == jobType.Assembly || assembly.IsDynamic) continue;

                found = Find(ForAssembly(assembly), jobType);
                if (found.Count > 0) return found;
            }

            return found;
        }

        private static List<PlainJobInvoker> Find(GeneratedJobsCollector? jobs, Type jobType)
        {
            if (jobs == null) return new List<PlainJobInvoker>();

            return jobs.PlainJobs.Where(p => p.JobType == jobType)
                .GroupBy(p => p.ArgsType)
                .Select(g => g.First())
                .ToList();
        }

        private static GeneratedJobsCollector? Load(Assembly assembly)
        {
            var attribute = assembly.GetCustomAttribute<GeneratedJobsAttribute>();
            if (attribute == null) return null;

            var registrar = (IGeneratedJobs)Activator.CreateInstance(attribute.Registrar)!;
            var jobs = new GeneratedJobsCollector();
            registrar.Register(jobs);
            return jobs;
        }
    }
}
