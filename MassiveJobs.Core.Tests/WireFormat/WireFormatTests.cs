using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Serialization;

namespace MassiveJobs.Core.Tests.WireFormat
{
    /// <summary>
    /// Wire-compatibility tests (AGENTS.md rule 1). The fixtures were produced by the published MassiveJobs.Core
    /// packages with the JSON serializer, using the types below (same names, same assembly name). Messages like
    /// these may still sit in users' queues, so the current code must read them, and must keep writing the same
    /// bytes so that workers still on an old version can read messages published by new code.
    /// </summary>
    [TestClass]
    public class WireFormatTests
    {
        private static readonly DateTime RunAt = new DateTime(2021, 7, 12, 8, 0, 0, DateTimeKind.Utc);

        public static IEnumerable<object[]> Messages()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "WireFormat", "v0.45.1.json");
            using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
            {
                return doc.RootElement.EnumerateArray()
                    .Select(e => new object[]
                    {
                        "0.45.1",
                        e.GetProperty("Case").GetString(),
                        e.GetProperty("Serializer").GetString(),
                        e.GetProperty("TypeTag").GetString(),
                        e.GetProperty("Body").GetString()
                    })
                    .ToList();
            }
        }

        private static IJobSerializer GetSerializer(string name)
        {
            Assert.AreEqual("json", name, "only the JSON format is supported since 1.0");
            return new DefaultSerializer();
        }

        [TestMethod]
        [DynamicData(nameof(Messages))]
        public void Published_message_deserializes(string version, string caseName, string serializerName, string typeTag, string body)
        {
            var typeProvider = new DefaultTypeProvider();
            var job = GetSerializer(serializerName).Deserialize(Convert.FromBase64String(body), typeTag, typeProvider);

            Assert.IsNotNull(job, $"{version} {caseName} {serializerName}");

            switch (caseName)
            {
                case "immediate":
                    AssertGoldenArgs(job);
                    Assert.IsNull(job.RunAtUtc);
                    Assert.IsNull(job.TimeoutMs);
                    Assert.IsNull(job.Retries);
                    Assert.IsNull(job.PeriodicRunInfo);
                    break;
                case "scheduled-with-timeout":
                    AssertGoldenArgs(job);
                    Assert.AreEqual(RunAt, job.RunAtUtc);
                    Assert.AreEqual(15000, job.TimeoutMs);
                    break;
                case "retry":
                    AssertGoldenArgs(job);
                    Assert.AreEqual(RunAt, job.RunAtUtc);
                    Assert.AreEqual(3, job.Retries);
                    Assert.AreEqual("System.InvalidOperationException: boom", job.Err);
                    break;
                case "void-args":
                    Assert.AreEqual(typeof(GoldenVoidJob), job.JobType);
                    Assert.AreEqual(typeof(VoidArgs), job.ArgsType);
                    break;
                case "periodic-seconds":
                    AssertGoldenArgs(job);
                    Assert.AreEqual("group-seconds", job.GroupKey);
                    Assert.IsNotNull(job.PeriodicRunInfo);
                    Assert.AreEqual(30, job.PeriodicRunInfo.RepeatSeconds);
                    Assert.AreEqual(RunAt.AddSeconds(30), job.PeriodicRunInfo.NextRunTime);
                    Assert.AreEqual(RunAt, job.PeriodicRunInfo.LastRunTimeUtc);
                    Assert.AreEqual(new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc), job.PeriodicRunInfo.EndAtUtc);
                    break;
                case "periodic-cron":
                    Assert.AreEqual(typeof(GoldenVoidJob), job.JobType);
                    Assert.AreEqual("group-cron", job.GroupKey);
                    Assert.IsNotNull(job.PeriodicRunInfo);
                    Assert.AreEqual("0 0/5 * ? * *", job.PeriodicRunInfo.CronExp);
                    Assert.AreEqual("Europe/Sarajevo", job.PeriodicRunInfo.TzId);
                    Assert.AreEqual(RunAt, job.PeriodicRunInfo.NextRunTime);
                    break;
                default:
                    Assert.Fail($"Unknown case {caseName}");
                    break;
            }
        }

        [TestMethod]
        [DynamicData(nameof(Messages))]
        public void Reserialized_message_has_identical_bytes(string version, string caseName, string serializerName, string typeTag, string body)
        {
            var typeProvider = new DefaultTypeProvider();
            var serializer = GetSerializer(serializerName);
            var job = serializer.Deserialize(Convert.FromBase64String(body), typeTag, typeProvider);

            Assert.AreEqual(typeTag, typeProvider.TypeToTag(job.ArgsType), "type tag");
            Assert.AreEqual(body, Convert.ToBase64String(serializer.Serialize(job, typeProvider)), $"{version} {caseName} {serializerName}");
        }

        private static void AssertGoldenArgs(JobInfo job)
        {
            Assert.AreEqual(typeof(GoldenJob), job.JobType);
            Assert.AreEqual(typeof(GoldenArgs), job.ArgsType);

            var args = (GoldenArgs)job.Args;
            Assert.AreEqual(42, args.Id);
            Assert.AreEqual("golden ščž", args.Name);
            Assert.AreEqual(new DateTime(2021, 7, 11, 10, 20, 30, DateTimeKind.Utc), args.When);
            Assert.IsTrue(args.Flag);
            Assert.AreEqual(1234567890123L, args.Big);
            Assert.AreEqual(0.25, args.Ratio);
        }
    }

    // The names of these types are part of the fixtures. Don't rename or move them.

    public class GoldenArgs
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public DateTime When { get; set; }
        public bool Flag { get; set; }
        public long Big { get; set; }
        public double Ratio { get; set; }
    }

    public class GoldenJob : Job<GoldenJob, GoldenArgs>
    {
        public override void Perform(GoldenArgs args)
        {
        }
    }

    public class GoldenVoidJob : Job<GoldenVoidJob>
    {
        public override void Perform()
        {
        }
    }
}
