using MassiveJobs.Core.Memory;

namespace MassiveJobs.Core.Hosting
{
    public static class MassiveJobsHostingBuilderExtensions
    {
        public static void UseInMemoryBroker(this MassiveJobsHostingBuilder hostingBuilder, InMemoryMessages messages = null)
        {
            JobsBuilder.Configure(hostingBuilder.ServiceCollection).WithInMemoryBroker(messages);
        }

        /// <inheritdoc cref="JobsBuilder.WithPeriodicJob{TJob}"/>
        public static MassiveJobsHostingBuilder WithPeriodicJob<TJob>(this MassiveJobsHostingBuilder hostingBuilder, string id,
            PeriodicSchedule schedule, int? timeoutMs = null)
        {
            JobsBuilder.Configure(hostingBuilder.ServiceCollection).WithPeriodicJob<TJob>(id, schedule, timeoutMs);
            return hostingBuilder;
        }

        /// <inheritdoc cref="JobsBuilder.WithPeriodicJob{TJob}"/>
        public static MassiveJobsHostingBuilder WithPeriodicJob<TJob, TArgs>(this MassiveJobsHostingBuilder hostingBuilder, string id,
            PeriodicSchedule schedule, TArgs args, int? timeoutMs = null)
        {
            JobsBuilder.Configure(hostingBuilder.ServiceCollection).WithPeriodicJob<TJob, TArgs>(id, schedule, args, timeoutMs);
            return hostingBuilder;
        }
    }
}
