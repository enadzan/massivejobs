using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core.Memory;

namespace MassiveJobs.Core.Tests
{
    [TestClass]
    public class JobRegistryTests
    {
        [TestCleanup]
        public void Cleanup()
        {
            JobsBuilder.DisposeJobs();
        }

        [TestMethod]
        public void Tag_is_the_explicit_tag_else_the_attribute_else_the_full_name()
        {
            Assert.AreEqual("explicit", JobRegistration.Create(typeof(TaggedJob), "explicit").Tag);
            Assert.AreEqual("tagged", JobRegistration.Create(typeof(TaggedJob)).Tag);
            Assert.AreEqual(typeof(UntaggedJob).FullName, JobRegistration.Create(typeof(UntaggedJob)).Tag);
        }

        [TestMethod]
        public void Args_type_comes_from_the_job()
        {
            Assert.AreEqual(typeof(int), JobRegistration.Create(typeof(TaggedJob)).ArgsType);
            Assert.AreEqual(typeof(VoidArgs), JobRegistration.Create(typeof(UntaggedJob)).ArgsType);
            Assert.AreEqual(typeof(string), JobRegistration.Create(typeof(PlainJob)).ArgsType);
            Assert.AreEqual(typeof(VoidArgs), JobRegistration.Create(typeof(PlainVoidJob)).ArgsType);
        }

        [TestMethod]
        public void A_class_with_several_perform_methods_needs_the_args_type()
        {
            Assert.ThrowsExactly<ArgumentException>(() => JobRegistration.Create(typeof(TwoPerformsJob)));
            Assert.AreEqual(typeof(long), JobRegistration.Create(typeof(TwoPerformsJob), argsType: typeof(long)).ArgsType);
        }

        [TestMethod]
        public void A_type_that_cannot_be_a_job_is_refused()
        {
            Assert.ThrowsExactly<ArgumentException>(() => JobRegistration.Create(typeof(AbstractJob)));
            Assert.ThrowsExactly<ArgumentException>(() => JobRegistration.Create(typeof(GenericJob<>)));
            Assert.ThrowsExactly<ArgumentException>(() => JobRegistration.Create(typeof(NotAJob)));
            Assert.ThrowsExactly<ArgumentException>(() => JobRegistration.Create(typeof(TaggedJob), " "));
        }

        [TestMethod]
        public void A_tag_belongs_to_one_job_and_a_job_has_one_tag()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => new JobRegistry(new[]
            {
                JobRegistration.Create(typeof(TaggedJob), "same"), JobRegistration.Create(typeof(UntaggedJob), "same")
            }));

            Assert.ThrowsExactly<InvalidOperationException>(() => new JobRegistry(new[]
            {
                JobRegistration.Create(typeof(TaggedJob), "one"), JobRegistration.Create(typeof(TaggedJob), "two")
            }));

            // The same registration twice is fine (e.g. a job registered and also used by a periodic definition).
            var registry = new JobRegistry(new[] { JobRegistration.Create(typeof(TaggedJob)), JobRegistration.Create(typeof(TaggedJob)) });
            Assert.AreEqual(1, registry.Registrations.Count);
        }

        [TestMethod]
        public void Publishing_an_unregistered_job_throws()
        {
            var registry = new JobRegistry(new[] { JobRegistration.Create(typeof(TaggedJob)) });

            Assert.AreEqual("tagged", registry.GetForPublishing(JobInfo.For<TaggedJob, int>(1)).Tag);
            Assert.ThrowsExactly<InvalidOperationException>(() => registry.GetForPublishing(JobInfo.For<UntaggedJob, VoidArgs>(null)));
            Assert.ThrowsExactly<InvalidOperationException>(() => registry.GetForPublishing(JobInfo.For<TaggedJob, long>(1)), "other args");
        }

        [TestMethod]
        public void A_periodic_definition_registers_its_job()
        {
            var registry = new JobRegistry(new JobRegistration[0], new[]
            {
                PeriodicJobDefinition.For<PlainJob, string>("p", PeriodicSchedule.Every(60), "x")
            });

            Assert.IsTrue(registry.TryGetByType(typeof(PlainJob), out var registration));
            Assert.AreEqual(typeof(PlainJob).FullName, registration.Tag);
        }

        [TestMethod]
        public void The_assembly_scan_finds_job_classes_only()
        {
            var registry = new JobRegistry(JobRegistration.FromAssembly(typeof(JobRegistryTests).Assembly));

            Assert.IsTrue(registry.TryGetByTag("tagged", out _));
            Assert.IsTrue(registry.TryGetByType(typeof(UntaggedJob), out _));
            Assert.IsFalse(registry.TryGetByType(typeof(PlainJob), out _), "not derived from Job: register it explicitly");
            Assert.IsFalse(registry.TryGetByType(typeof(AbstractJob), out _));
        }

        [TestMethod]
        public void A_bad_registration_fails_at_startup()
        {
            var services = new ServiceCollection();
            services.AddLogging();

            var builder = JobsBuilder.Configure(services)
                .WithDefaultImplementations(new MassiveJobsSettings())
                .WithInMemoryBroker(new InMemoryMessages())
                .WithJob<TaggedJob>("same")
                .WithJob<UntaggedJob>("same");

            using (var provider = services.BuildServiceProvider())
            {
                Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build(provider, startWorkers: false));
            }
        }

        [JobTag("tagged")]
        public class TaggedJob : Job<TaggedJob, int>
        {
            public override void Perform(int args)
            {
            }
        }

        public class UntaggedJob : JobAsync<UntaggedJob>
        {
            public override Task Perform(CancellationToken cancellationToken) => Task.CompletedTask;
        }

        public class PlainJob
        {
            public void Perform(string args, CancellationToken cancellationToken)
            {
            }
        }

        public class PlainVoidJob
        {
            public void Perform()
            {
            }
        }

        public class TwoPerformsJob
        {
            public void Perform(int args)
            {
            }

            public void Perform(long args)
            {
            }
        }

        public abstract class AbstractJob : Job<AbstractJob>
        {
        }

        public class GenericJob<T> : Job<GenericJob<T>, T>
        {
            public override void Perform(T args)
            {
            }
        }

        public class NotAJob
        {
        }
    }
}
