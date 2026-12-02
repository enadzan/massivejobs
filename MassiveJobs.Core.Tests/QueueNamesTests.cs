using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MassiveJobs.Core.Tests
{
    [TestClass]
    public class QueueNamesTests
    {
        [TestMethod]
        public void Names_follow_the_options()
        {
            var options = new MassiveJobsOptions { ImmediateWorkersCount = 2, LongRunningWorkersCount = 1 };

            CollectionAssert.AreEqual(new[] { "massivejobs.immediate.00", "massivejobs.immediate.01" }, options.Names.Immediate);
            CollectionAssert.AreEqual(new[] { "massivejobs.long-running.00" }, options.Names.LongRunning);
            Assert.AreEqual(options.PeriodicQueueName, options.Names.Periodic);
            Assert.AreEqual(options.FailedQueueName, options.Names.Failed);
            var names = options.Names;
            Assert.AreSame(names, options.Names, "formatted once");

            options.NamePrefix = "app.";
            options.ImmediateWorkersCount = 3;

            CollectionAssert.AreEqual(new[] { "app.massivejobs.immediate.00", "app.massivejobs.immediate.01", "app.massivejobs.immediate.02" }, options.Names.Immediate);
            Assert.AreEqual("app.massivejobs.failed", options.Names.Failed);
        }
    }
}
