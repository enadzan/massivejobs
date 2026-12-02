using System;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using RabbitMQ.Client;

using MassiveJobs.Core;

namespace MassiveJobs.RabbitMqBroker.Tests
{
    /// <summary>
    /// Plan defect C4: after the broker closed a publisher channel, publishing used to keep failing because the closed
    /// channel went back into the pool.
    /// </summary>
    [TestClass]
    public class RabbitMqPublisherChannelTest
    {
        [TestMethod]
        public async Task Publishing_works_again_after_the_broker_closed_a_channel()
        {
            var settings = new MassiveJobsSettings("c4.");
            var rabbitMqSettings = new RabbitMqSettings { VirtualHost = "massivejobs.tests" };

            var publisher = new RabbitMqMessagePublisher(rabbitMqSettings, settings, NullLogger<RabbitMqMessagePublisher>.Instance);
            await using (publisher)
            {
                var queue = string.Format(settings.ImmediateQueueNameTemplate, 0);
                var message = new[] { new RawMessage { TypeTag = "t", Body = new byte[] { 1 }, IsPersistent = false } };

                // Connects and declares the topology (including the delay tier exchanges).
                await publisher.PublishAsync(queue, message);

                // Delete a delay exchange behind the publisher's back. Publishing to it makes the broker close the
                // channel (404 NOT_FOUND).
                var factory = new ConnectionFactory { VirtualHost = rabbitMqSettings.VirtualHost };
                var connection = await factory.CreateConnectionAsync();
                await using (connection)
                {
                    var channel = await connection.CreateChannelAsync();
                    await using (channel)
                    {
                        await channel.ExchangeDeleteAsync(DelayTiers.All[0].GetName(settings.NamePrefix));
                        await channel.QueuePurgeAsync(queue);
                    }
                }

                await Assert.ThrowsExactlyAsync<RabbitMQ.Client.Exceptions.AlreadyClosedException>(
                    () => publisher.PublishDelayedAsync(queue, message, TimeSpan.FromMinutes(1)),
                    "publishing to a missing exchange fails");

                // The closed channel must not be reused.
                await publisher.PublishAsync(queue, message);
                await publisher.PublishAsync(queue, message);
            }
        }
    }
}
