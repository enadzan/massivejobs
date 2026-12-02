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
            var settings = new MassiveJobsSettings { NamePrefix = "c4." };
            var rabbitMqSettings = new RabbitMqSettings { VirtualHost = "massivejobs.tests" };

            var publisher = new RabbitMqMessagePublisher(rabbitMqSettings, settings, NullLogger<RabbitMqMessagePublisher>.Instance);
            await using (publisher)
            {
                var queue = string.Format(settings.ImmediateQueueNameTemplate, 0);
                var message = new[] { new RawMessage { TypeTag = "t", Body = new byte[] { 1 }, IsPersistent = false } };

                // Connects and declares the topology.
                await publisher.PublishAsync(queue, message);

                var exchange = settings.NamePrefix + "massivejobs.direct";
                var factory = new ConnectionFactory { VirtualHost = rabbitMqSettings.VirtualHost };
                var connection = await factory.CreateConnectionAsync();
                await using (connection)
                {
                    var channel = await connection.CreateChannelAsync();
                    await using (channel)
                    {
                        // Delete the exchange behind the publisher's back. Publishing to it makes the broker close the
                        // channel (404 NOT_FOUND); the retry on a new channel fails the same way.
                        await channel.ExchangeDeleteAsync(exchange);

                        await Assert.ThrowsAsync<Exception>(() => publisher.PublishAsync(queue, message),
                            "publishing to a missing exchange fails");

                        // Put it back. The publisher's closed channels must not be reused.
                        await channel.ExchangeDeclareAsync(exchange, ExchangeType.Direct, durable: true);
                        await channel.QueueBindAsync(queue, exchange, queue);
                        await channel.QueuePurgeAsync(queue);
                    }
                }

                await publisher.PublishAsync(queue, message);
                await publisher.PublishAsync(queue, message);
            }
        }
    }
}
