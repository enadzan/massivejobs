using System;

using Microsoft.Extensions.DependencyInjection;

namespace MassiveJobs.Core.Memory
{
    public static class JobsBuilderExtensions
    {
        public static JobsBuilder WithInMemoryBroker(this JobsBuilder jobs, InMemoryMessages messages = null)
        {
            // Without one given, the store uses the app's clock.
            if (messages != null) jobs.ServiceCollection.AddSingleton(messages);
            else jobs.ServiceCollection.AddSingleton(sp => new InMemoryMessages(sp.GetService<TimeProvider>()));
            jobs.ServiceCollection.AddSingleton<IMessagePublisher, InMemoryMessagePublisher>();
            jobs.ServiceCollection.AddSingleton<IMessageConsumer, InMemoryMessageConsumer>();

            return jobs;
        }
    }
}
