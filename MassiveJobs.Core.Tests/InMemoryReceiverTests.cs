using System;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Memory;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    [TestClass]
    public class InMemoryReceiverTests : InMemoryTestBase
    {
        [TestMethod]
        public async Task Acks_inside_the_prefetch_window_leave_no_signals_behind()
        {
            Build(startWorkers: false);
            var receiver = new InMemoryMessageReceiver(Messages, ImmediateQueue, 10, NullLogger<InMemoryMessageReceiver>.Instance);
            try
            {
                for (var i = 0; i < 100; i++)
                {
                    Messages.EnqueueMessage(ImmediateQueue, NewMessage(), 0);
                    var message = await receiver.Messages.ReadAsync();
                    await receiver.AckAsync(message.DeliveryTag);
                }

                // One signal per ack used to pile up (and overflow after int.MaxValue acks).
                Assert.IsTrue(receiver.PendingAckSignals <= 1, $"{receiver.PendingAckSignals} signals pending");
            }
            finally
            {
                await receiver.DisposeAsync();
            }
        }

        [TestMethod]
        public async Task A_full_prefetch_window_resumes_after_an_ack()
        {
            Build(startWorkers: false);
            var receiver = new InMemoryMessageReceiver(Messages, ImmediateQueue, 2, NullLogger<InMemoryMessageReceiver>.Instance);
            try
            {
                for (var i = 0; i < 3; i++) Messages.EnqueueMessage(ImmediateQueue, NewMessage(), 0);

                var first = await receiver.Messages.ReadAsync();
                await receiver.Messages.ReadAsync();

                await receiver.AckAsync(first.DeliveryTag);

                var third = receiver.Messages.ReadAsync().AsTask();
                WaitFor(() => third.IsCompleted, 5000);
                Assert.IsTrue(third.IsCompleted, "the third message is delivered once there's room");
            }
            finally
            {
                await receiver.DisposeAsync();
            }
        }

        private static RawMessage NewMessage() => new RawMessage { TypeTag = "test", Body = new byte[] { 1 } };
    }
}
