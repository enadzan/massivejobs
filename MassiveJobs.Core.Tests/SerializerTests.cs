using System;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Memory;
using MassiveJobs.Core.Serialization;

namespace MassiveJobs.Core.Tests
{
    [TestClass]
    public class SerializerTests
    {
        [TestCleanup]
        public void Cleanup()
        {
            MassiveJobsMediator.Deinitialize();
        }

        [TestMethod]
        public void Args_round_trip_through_a_json_serializer_context()
        {
            var serializer = new DefaultSerializer(SerializerTestsJsonContext.Default);
            var job = JobInfo.For<ContextArgsJob, ContextArgs>(new ContextArgs { Name = "x", Count = 3 }, groupKey: "g", jobTimeoutMs: 100);

            var bytes = serializer.Serialize(job);
            Assert.AreEqual("{\"A\":{\"Name\":\"x\",\"Count\":3},\"T\":100,\"G\":\"g\"}", Encoding.UTF8.GetString(bytes));

            var read = serializer.Deserialize(bytes, typeof(ContextArgsJob), typeof(ContextArgs));
            var args = (ContextArgs)read.Args;
            Assert.AreEqual("x", args.Name);
            Assert.AreEqual(3, args.Count);
            Assert.AreEqual(100, read.TimeoutMs);
            Assert.AreEqual("g", read.GroupKey);
        }

        [TestMethod]
        public void Primitive_args_need_no_metadata()
        {
            var serializer = new DefaultSerializer(SerializerTestsJsonContext.Default);

            var read = serializer.Deserialize(serializer.Serialize(JobInfo.For<StringJob, string>("ščž")), typeof(StringJob), typeof(string));
            Assert.AreEqual("ščž", read.Args);

            read = serializer.Deserialize(serializer.Serialize(JobInfo.For<IntJob, int>(7)), typeof(IntJob), typeof(int));
            Assert.AreEqual(7, read.Args);
        }

        [TestMethod]
        public void A_failed_or_large_serialization_does_not_affect_the_next_one()
        {
            var serializer = new DefaultSerializer(SerializerTestsJsonContext.Default);
            var expected = Encoding.UTF8.GetString(serializer.Serialize(JobInfo.For<IntJob, int>(7)));

            // No metadata for MissingArgs: throws midway through the envelope.
            Assert.ThrowsExactly<NotSupportedException>(() => serializer.Serialize(JobInfo.For<MissingArgsJob, MissingArgs>(new MissingArgs())));
            Assert.AreEqual(expected, Encoding.UTF8.GetString(serializer.Serialize(JobInfo.For<IntJob, int>(7))));

            // Larger than the buffer that's kept for the thread.
            var large = serializer.Serialize(JobInfo.For<StringJob, string>(new string('x', 200_000)));
            Assert.IsTrue(large.Length > 200_000);
            Assert.AreEqual(expected, Encoding.UTF8.GetString(serializer.Serialize(JobInfo.For<IntJob, int>(7))));
        }

        [TestMethod]
        public void Unknown_properties_are_skipped()
        {
            var serializer = new DefaultSerializer();

            var read = serializer.Deserialize(Encoding.UTF8.GetBytes("{\"X\":{\"Y\":[1,2]},\"A\":5,\"R\":2}"), typeof(IntJob), typeof(int));

            Assert.AreEqual(5, read.Args);
            Assert.AreEqual(2, read.Retries);
        }

        [TestMethod]
        public void Args_without_metadata_fail_at_startup()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMassiveJobs(o => o.JsonTypeInfoResolver = SerializerTestsJsonContext.Default)
                .UseInMemoryBroker()
                .WithJob<ContextArgsJob>()
                .WithJob<MissingArgsJob>();

            using (var provider = services.BuildServiceProvider())
            {
                var ex = Assert.ThrowsExactly<InvalidOperationException>(() => MassiveJobsMediator.Initialize(provider));
                StringAssert.Contains(ex.Message, nameof(MissingArgs));
            }
        }

        [TestMethod]
        public void Args_with_metadata_start()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMassiveJobs(o => o.JsonTypeInfoResolver = SerializerTestsJsonContext.Default)
                .UseInMemoryBroker()
                .WithJob<ContextArgsJob>()
                .WithJob<StringJob>();

            using (var provider = services.BuildServiceProvider())
            {
                MassiveJobsMediator.Initialize(provider);
            }
        }

        public class ContextArgs
        {
            public string Name { get; set; }

            public int Count { get; set; }
        }

        public class MissingArgs
        {
            public string Name { get; set; }
        }

        internal class ContextArgsJob
        {
            public void Perform(ContextArgs args, CancellationToken cancellationToken)
            {
            }
        }

        internal class MissingArgsJob
        {
            public void Perform(MissingArgs args)
            {
            }
        }

        internal class StringJob
        {
            public void Perform(string args)
            {
            }
        }

        internal class IntJob
        {
            public void Perform(int args)
            {
            }
        }
    }

    [JsonSerializable(typeof(SerializerTests.ContextArgs))]
    internal partial class SerializerTestsJsonContext : JsonSerializerContext
    {
    }
}
