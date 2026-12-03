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
    /// The wire format (AGENTS.md rule 1). <c>v1.0.json</c> holds the messages the 1.0 code wrote for the cases below:
    /// the job tag (the message's type) and the body; <c>v1.1.json</c> the ones 1.1 added (a periodic run with
    /// <see cref="PeriodicRunInfo.InFlightUntilUtc"/>, the message that reports a periodic job's job finished, and a job
    /// with continuations, <c>C</c>, nested ones included, and one with a delay, <c>D</c>). The
    /// current code must read them as these cases and write the same bytes. A failure means the format changed: if that
    /// was on purpose, add a fixture file for the new format (don't edit an existing one), and say so in the changelog.
    /// </summary>
    [TestClass]
    public class WireFormatTests
    {
        private static readonly DateTime RunAt = new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);

        private static readonly GoldenArgs Args = new GoldenArgs
        {
            Id = 42,
            Name = "golden ščž",
            When = new DateTime(2026, 11, 30, 10, 20, 30, DateTimeKind.Utc),
            Flag = true,
            Big = 1234567890123L,
            Ratio = 0.25
        };

        private static readonly JobRegistry Registry = new JobRegistry(new[]
        {
            JobRegistration.Create<GoldenJob>(),
            JobRegistration.Create<GoldenVoidJob>()
        });

        private static JobInfo Case(string name)
        {
            switch (name)
            {
                case "immediate":
                    return JobInfo.For<GoldenJob, GoldenArgs>(Args);
                case "scheduled-with-timeout":
                    return JobInfo.For<GoldenJob, GoldenArgs>(Args, RunAt, jobTimeoutMs: 15000);
                case "retry":
                    var retry = JobInfo.For<GoldenJob, GoldenArgs>(Args, RunAt);
                    retry.Retries = 3;
                    retry.Err = "System.InvalidOperationException: boom";
                    return retry;
                case "void-args":
                    return JobInfo.For<GoldenVoidJob, VoidArgs>(null);
                case "periodic-interval":
                    return JobInfo.For<GoldenJob, GoldenArgs>(Args, RunAt, "group-interval", periodicRunInfo: new PeriodicRunInfo
                    {
                        RunTimeUtc = RunAt,
                        Version = "0123456789abcdef",
                        IntervalSeconds = 30
                    });
                case "periodic-in-flight":
                    return JobInfo.For<GoldenVoidJob, VoidArgs>(null, RunAt, "group-in-flight", 60000, new PeriodicRunInfo
                    {
                        RunTimeUtc = RunAt,
                        Version = "00112233aabbccdd",
                        IntervalSeconds = 60,
                        InFlightUntilUtc = new DateTime(2026, 12, 23, 8, 30, 0, DateTimeKind.Utc)
                    });
                case "periodic-cron":
                    return JobInfo.For<GoldenVoidJob, VoidArgs>(null, RunAt, "group-cron", 60000, new PeriodicRunInfo
                    {
                        RunTimeUtc = RunAt,
                        Version = "fedcba9876543210",
                        CronExpression = "0 0/5 * ? * *",
                        TimeZoneId = "Europe/Sarajevo"
                    });
                case "continuations":
                    var parent = JobInfo.For<GoldenJob, GoldenArgs>(Args);
                    var rebuild = parent.ContinueWith(JobInfo.For<GoldenVoidJob>());
                    rebuild.ContinueWith(JobInfo.For<GoldenJob, GoldenArgs>(Args, jobTimeoutMs: 60000), JobContinuation.OnFinish);
                    parent.ContinueWith(JobInfo.For<GoldenVoidJob, VoidArgs>(null, "group-on-failure"), JobContinuation.OnFailure);
                    return Prepare(parent);
                case "continuation-delay":
                    var delayed = JobInfo.For<GoldenVoidJob>();
                    delayed.ContinueWith(JobInfo.For<GoldenJob, GoldenArgs>(Args), JobContinuation.OnFinish, TimeSpan.FromMinutes(90));
                    return Prepare(delayed);
                default:
                    throw new ArgumentOutOfRangeException(nameof(name), name);
            }
        }

        /// <summary>What the publisher does before serializing a job: its continuations become their tag and envelope.</summary>
        private static JobInfo Prepare(JobInfo job)
        {
            foreach (var continuation in job.Continuations ?? new List<JobContinuationEntry>())
            {
                Prepare(continuation.Job);
                continuation.Tag = Registry.GetRegistration(continuation.Job).Tag;
                continuation.Body = new DefaultSerializer().Serialize(continuation.Job);
            }

            return job;
        }

        /// <summary>The jobs and periodic runs of every fixture file.</summary>
        public static IEnumerable<object[]> Messages() => AllMessages().Where(m => (string)m[1] != PeriodicDone.TypeTag).ToList();

        private static List<object[]> AllMessages()
        {
            var messages = new List<object[]>();

            foreach (var path in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "WireFormat"), "v*.json").OrderBy(p => p, StringComparer.Ordinal))
            {
                using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
                {
                    messages.AddRange(doc.RootElement.EnumerateArray()
                        .Select(e => new object[]
                        {
                            e.GetProperty("Case").GetString(),
                            e.GetProperty("TypeTag").GetString(),
                            e.GetProperty("Body").GetString()
                        }));
                }
            }

            return messages;
        }

        [TestMethod]
        public void Periodic_done_message_is_read_and_written_as_in_the_fixture()
        {
            var done = AllMessages().Single(m => (string)m[1] == PeriodicDone.TypeTag);
            var body = Convert.FromBase64String((string)done[2]);

            Assert.AreEqual("group-in-flight", PeriodicDone.ReadId(body));

            var message = PeriodicDone.Create("group-in-flight");
            Assert.AreEqual(PeriodicDone.TypeTag, message.TypeTag);
            Assert.AreEqual((string)done[2], Convert.ToBase64String(message.Body));
        }

        [TestMethod]
        public void Every_fixture_file_is_read()
        {
            CollectionAssert.IsSubsetOf(new[] { "immediate", "periodic-cron", "periodic-in-flight", "periodic-done", "continuations", "continuation-delay" },
                AllMessages().Select(m => (string)m[0]).ToList());
        }

        [TestMethod]
        [DynamicData(nameof(Messages))]
        public void Message_deserializes_as_its_case(string caseName, string typeTag, string body)
        {
            var expected = Case(caseName);

            Assert.IsTrue(Registry.TryGetByTag(typeTag, out var registration), typeTag);
            var job = new DefaultSerializer().Deserialize(Convert.FromBase64String(body), registration.JobType, registration.ArgsType);

            Assert.AreEqual(expected.JobType, job.JobType);
            Assert.AreEqual(expected.ArgsType, job.ArgsType);
            Assert.AreEqual(expected.RunAtUtc, job.RunAtUtc);
            Assert.AreEqual(expected.TimeoutMs, job.TimeoutMs);
            Assert.AreEqual(expected.Retries, job.Retries);
            Assert.AreEqual(expected.Err, job.Err);
            Assert.AreEqual(expected.GroupKey, job.GroupKey);

            if (expected.Args is GoldenArgs) AssertGoldenArgs((GoldenArgs)job.Args);

            AssertContinuations(expected.Continuations, job.Continuations);

            if (expected.PeriodicRunInfo == null)
            {
                Assert.IsNull(job.PeriodicRunInfo);
            }
            else
            {
                Assert.IsNotNull(job.PeriodicRunInfo);
                Assert.AreEqual(expected.PeriodicRunInfo.RunTimeUtc, job.PeriodicRunInfo.RunTimeUtc);
                Assert.AreEqual(expected.PeriodicRunInfo.Version, job.PeriodicRunInfo.Version);
                Assert.AreEqual(expected.PeriodicRunInfo.IntervalSeconds, job.PeriodicRunInfo.IntervalSeconds);
                Assert.AreEqual(expected.PeriodicRunInfo.CronExpression, job.PeriodicRunInfo.CronExpression);
                Assert.AreEqual(expected.PeriodicRunInfo.TimeZoneId, job.PeriodicRunInfo.TimeZoneId);
                Assert.AreEqual(expected.PeriodicRunInfo.InFlightUntilUtc, job.PeriodicRunInfo.InFlightUntilUtc);
            }
        }

        [TestMethod]
        [DynamicData(nameof(Messages))]
        public void Case_serializes_to_identical_bytes(string caseName, string typeTag, string body)
        {
            var job = Case(caseName);

            Assert.AreEqual(typeTag, Registry.GetRegistration(job).Tag, "job tag");
            Assert.AreEqual(body, Convert.ToBase64String(new DefaultSerializer().Serialize(job)), caseName);
        }

        [TestMethod]
        public void Body_names_no_types()
        {
            foreach (var message in Messages())
            {
                var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String((string)message[2]));
                StringAssert.DoesNotMatch(json, new System.Text.RegularExpressions.Regex("MassiveJobs|GoldenJob|GoldenArgs"), json);
            }
        }

        private static void AssertContinuations(List<JobContinuationEntry> expected, List<JobContinuationEntry> actual)
        {
            if (expected == null)
            {
                Assert.IsNull(actual);
                return;
            }

            Assert.IsNotNull(actual);
            Assert.AreEqual(expected.Count, actual.Count);

            for (var i = 0; i < expected.Count; i++)
            {
                Assert.AreEqual(expected[i].When, actual[i].When);
                Assert.AreEqual(expected[i].Delay, actual[i].Delay);
                Assert.AreEqual(expected[i].Tag, actual[i].Tag);
                Assert.AreEqual(Convert.ToBase64String(expected[i].Body), Convert.ToBase64String(actual[i].Body), "the continuation's envelope, unchanged");
                Assert.IsNull(actual[i].Job);
            }
        }

        private static void AssertGoldenArgs(GoldenArgs args)
        {
            Assert.AreEqual(Args.Id, args.Id);
            Assert.AreEqual(Args.Name, args.Name);
            Assert.AreEqual(Args.When, args.When);
            Assert.AreEqual(Args.Flag, args.Flag);
            Assert.AreEqual(Args.Big, args.Big);
            Assert.AreEqual(Args.Ratio, args.Ratio);
        }

        internal static readonly string[] CaseNames =
            { "immediate", "scheduled-with-timeout", "retry", "void-args", "periodic-interval", "periodic-cron", "periodic-in-flight", "continuations", "continuation-delay" };

        internal static IEnumerable<(string Case, string TypeTag, string Body)> Generate()
        {
            return CaseNames.Select(name =>
            {
                var job = Case(name);
                return (name, Registry.GetRegistration(job).Tag, Convert.ToBase64String(new DefaultSerializer().Serialize(job)));
            });
        }
    }

    // The tags of these jobs and the shape of the arguments are part of the fixtures. Their class names aren't.

    public class GoldenArgs
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public DateTime When { get; set; }
        public bool Flag { get; set; }
        public long Big { get; set; }
        public double Ratio { get; set; }
    }

    [JobTag("golden")]
    public class GoldenJob : Job<GoldenJob, GoldenArgs>
    {
        public override void Perform(GoldenArgs args)
        {
        }
    }

    [JobTag("golden-void")]
    public class GoldenVoidJob : Job<GoldenVoidJob>
    {
        public override void Perform()
        {
        }
    }
}
