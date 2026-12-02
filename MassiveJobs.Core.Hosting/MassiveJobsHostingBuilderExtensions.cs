using MassiveJobs.Core.Memory;

namespace MassiveJobs.Core.Hosting
{
    public static class MassiveJobsHostingBuilderExtensions
    {
        public static void UseInMemoryBroker(this MassiveJobsHostingBuilder hostingBuilder, InMemoryMessages messages = null)
        {
            JobsBuilder.Configure(hostingBuilder.ServiceCollection).WithInMemoryBroker(messages);
        }
    }
}
