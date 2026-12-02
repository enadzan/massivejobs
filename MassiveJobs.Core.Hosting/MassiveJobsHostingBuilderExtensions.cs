using System.Reflection;

using MassiveJobs.Core.Memory;

namespace MassiveJobs.Core.Hosting
{
    public static class MassiveJobsHostingBuilderExtensions
    {
        public static void UseInMemoryBroker(this MassiveJobsHostingBuilder hostingBuilder, InMemoryMessages messages = null)
        {
            JobsBuilder.Configure(hostingBuilder.ServiceCollection).WithInMemoryBroker(messages);
        }

        /// <inheritdoc cref="JobsBuilder.WithJob{TJob}"/>
        public static MassiveJobsHostingBuilder WithJob<TJob>(this MassiveJobsHostingBuilder hostingBuilder, string tag = null)
        {
            JobsBuilder.Configure(hostingBuilder.ServiceCollection).WithJob<TJob>(tag);
            return hostingBuilder;
        }

        /// <inheritdoc cref="JobsBuilder.WithJob{TJob, TArgs}"/>
        public static MassiveJobsHostingBuilder WithJob<TJob, TArgs>(this MassiveJobsHostingBuilder hostingBuilder, string tag = null)
        {
            JobsBuilder.Configure(hostingBuilder.ServiceCollection).WithJob<TJob, TArgs>(tag);
            return hostingBuilder;
        }

        /// <inheritdoc cref="JobsBuilder.WithJobsFromAssembly"/>
        public static MassiveJobsHostingBuilder WithJobsFromAssembly(this MassiveJobsHostingBuilder hostingBuilder, Assembly assembly)
        {
            JobsBuilder.Configure(hostingBuilder.ServiceCollection).WithJobsFromAssembly(assembly);
            return hostingBuilder;
        }
    }
}
