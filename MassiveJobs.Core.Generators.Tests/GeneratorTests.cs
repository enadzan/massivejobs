using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MassiveJobs.Core.Generators.Tests
{
    /// <summary>
    /// Runs the generator on test code and compiles the result. The runtime behaviour of the generated code (registration,
    /// invocation) is covered by MassiveJobs.Core.Tests, which is built with the generator.
    /// </summary>
    [TestClass]
    public class GeneratorTests
    {
        private const string Usings = @"
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using MassiveJobs.Core;
using MassiveJobs.Core.Generated;
";

        [TestMethod]
        public void Lists_the_classes_derived_from_job_bases()
        {
            var result = Run(@"
namespace App
{
    public class A : Job<A> { public override void Perform() { } }
    public class B : JobAsync<B, int> { public override Task PerformAsync(int args, CancellationToken ct) => Task.CompletedTask; }
    public class Outer { internal class C : Job<C, string> { public override void Perform(string args) { } } }
    public abstract class Abstract : Job<Abstract> { }
    public class Generic<T> : Job<Generic<T>, T> { public override void Perform(T args) { } }
    public class Plain { public void Perform() { } }
}");

            result.AssertNoErrors();
            StringAssert.Contains(result.Source, "jobs.Job<global::App.A>();");
            StringAssert.Contains(result.Source, "jobs.Job<global::App.B>();");
            StringAssert.Contains(result.Source, "jobs.Job<global::App.Outer.C>();");
            Assert.IsFalse(result.Source.Contains("Abstract"), "abstract");
            Assert.IsFalse(result.Source.Contains("Generic"), "generic");
            Assert.IsFalse(result.Source.Contains("Plain"), "not registered anywhere");
            StringAssert.Contains(result.Source, "[assembly: global::MassiveJobs.Core.Generated.GeneratedJobsAttribute(typeof(global::MassiveJobsGenerated.Jobs_Test_App))]");
        }

        [TestMethod]
        public void Generates_an_invoker_for_each_perform_shape()
        {
            var result = Run(@"
namespace App
{
    public class Args { }
    public class NoArgs { public void Perform() { } }
    public class Token { public Task Perform(CancellationToken ct) => Task.CompletedTask; }
    public class WithArgs { public ValueTask Perform(Args args) => default; }
    public class Both { public Task<int> Perform(Args args, CancellationToken ct) => Task.FromResult(1); }

    public static class Setup
    {
        public static void Configure(IServiceCollection services) => services.AddMassiveJobs()
            .WithJob<NoArgs>().WithJob<Token>().WithJob<WithArgs>().WithJob<Both>();
    }
}");

            result.AssertNoErrors();
            StringAssert.Contains(result.Source, "jobs.PlainJob<global::App.NoArgs, global::MassiveJobs.Core.VoidArgs>(false, (job, args, cancellationToken) => { ((global::App.NoArgs)job).Perform(); return null; });");
            StringAssert.Contains(result.Source, "jobs.PlainJob<global::App.Token, global::MassiveJobs.Core.VoidArgs>(true, (job, args, cancellationToken) => ((global::App.Token)job).Perform(cancellationToken));");
            StringAssert.Contains(result.Source, "jobs.PlainJob<global::App.WithArgs, global::App.Args>(true, (job, args, cancellationToken) => ((global::App.WithArgs)job).Perform((global::App.Args)args).AsTask());");
            StringAssert.Contains(result.Source, "jobs.PlainJob<global::App.Both, global::App.Args>(true, (job, args, cancellationToken) => ((global::App.Both)job).Perform((global::App.Args)args, cancellationToken));");
        }

        [TestMethod]
        public void Generates_an_invoker_for_perform_async()
        {
            var result = Run(@"
namespace App
{
    public class Args { }
    public class Token { public Task PerformAsync(CancellationToken ct) => Task.CompletedTask; }
    public class WithArgs { public ValueTask PerformAsync(Args args, CancellationToken ct) => default; }
    public class Both { public void Perform(Args args) { } public Task PerformAsync(Args args, CancellationToken ct) => Task.CompletedTask; }
    public class Helper { public void Perform(Args args) { } public Task PerformAsync(string other) => Task.CompletedTask; }

    public static class Setup
    {
        public static void Configure(IServiceCollection services) => services.AddMassiveJobs()
            .WithJob<Token>().WithJob<WithArgs>().WithJob<Both>().WithJob<Helper>();
    }
}");

            result.AssertNoErrors();
            StringAssert.Contains(result.Source, "jobs.PlainJob<global::App.Token, global::MassiveJobs.Core.VoidArgs>(true, (job, args, cancellationToken) => ((global::App.Token)job).PerformAsync(cancellationToken));");
            StringAssert.Contains(result.Source, "jobs.PlainJob<global::App.WithArgs, global::App.Args>(true, (job, args, cancellationToken) => ((global::App.WithArgs)job).PerformAsync((global::App.Args)args, cancellationToken).AsTask());");
            // A class with a Perform runs it, as in 1.1: its PerformAsync methods aren't looked at.
            StringAssert.Contains(result.Source, "jobs.PlainJob<global::App.Both, global::App.Args>(false, (job, args, cancellationToken) => { ((global::App.Both)job).Perform((global::App.Args)args); return null; });");
            StringAssert.Contains(result.Source, "jobs.PlainJob<global::App.Helper, global::App.Args>(false, (job, args, cancellationToken) => { ((global::App.Helper)job).Perform((global::App.Args)args); return null; });");
        }

        [TestMethod]
        public void A_job_async_with_the_obsolete_perform_is_a_job()
        {
            var result = Run(@"
namespace App
{
#pragma warning disable CS0672
    public class Old : JobAsync<Old, int> { public override Task Perform(int args, CancellationToken ct) => Task.CompletedTask; }
    public class OldNoArgs : JobAsync<OldNoArgs> { public override Task Perform(CancellationToken ct) => Task.CompletedTask; }
#pragma warning restore CS0672
    public abstract class Base : JobAsync<Base> { public override Task PerformAsync(CancellationToken ct) => Task.CompletedTask; }
    public class Derived : Base { }
}");

            result.AssertNoErrors();
            StringAssert.Contains(result.Source, "jobs.Job<global::App.Old>();");
            StringAssert.Contains(result.Source, "jobs.Job<global::App.OldNoArgs>();");
            StringAssert.Contains(result.Source, "jobs.Job<global::App.Derived>();");
        }

        [TestMethod]
        public void A_job_async_without_perform_async_is_an_error()
        {
            var result = Run(@"
namespace App
{
    public class Empty : JobAsync<Empty, int> { }
    public abstract class Base : JobAsync<Base> { }
    public class EmptyToo : Base { }
}");

            var diagnostics = result.GeneratorDiagnostics.OrderBy(d => d.GetMessage()).ToList();
            Assert.AreEqual(2, diagnostics.Count, string.Join(", ", diagnostics));
            Assert.IsTrue(diagnostics.All(d => d.Id == "MJ0008" && d.Severity == DiagnosticSeverity.Error), string.Join(", ", diagnostics));
            StringAssert.StartsWith(diagnostics[0].GetMessage(), "Empty derives from JobAsync");
            StringAssert.StartsWith(diagnostics[1].GetMessage(), "EmptyToo derives from JobAsync");
        }

        [TestMethod]
        public void The_generated_code_compiles_as_csharp_7_3()
        {
            var result = Run(@"
namespace App
{
    public class Plain { public void Perform(string args, CancellationToken ct) { } }
    public class Derived : Job<Derived, int> { public override void Perform(int args) { } }

    public static class Setup
    {
        public static void Configure(IServiceCollection services) => services.AddMassiveJobs().WithJob<Plain>().WithJob<Derived>();
    }
}", LanguageVersion.CSharp7_3);

            result.AssertNoErrors();
            StringAssert.Contains(result.Source, "jobs.PlainJob<global::App.Plain, string>");
        }

        [TestMethod]
        public void Picks_the_perform_for_the_given_args_type()
        {
            var result = Run(@"
namespace App
{
    public class Two { public void Perform(int args) { } public void Perform(long args, CancellationToken ct) { } }

    public static class Setup
    {
        public static void Configure(IServiceCollection services) => services.AddMassiveJobs().WithJob<Two, long>().WithJob<Two, int>();
    }
}");

            result.AssertNoErrors();
            StringAssert.Contains(result.Source, "jobs.PlainJob<global::App.Two, int>(false, (job, args, cancellationToken) => { ((global::App.Two)job).Perform((int)args); return null; });");
            StringAssert.Contains(result.Source, "jobs.PlainJob<global::App.Two, long>(false, (job, args, cancellationToken) => { ((global::App.Two)job).Perform((long)args, cancellationToken); return null; });");
        }

        [TestMethod]
        public void A_marked_type_parameter_passes_the_job_on_to_its_callers()
        {
            var result = Run(@"
namespace App
{
    public class Plain { public void Perform() { } }

    public static class Extensions
    {
        public static MassiveJobsBuilder WithMyJob<[JobTypeArgument] T>(this MassiveJobsBuilder builder) where T : class => builder.WithJob<T>();
    }

    public static class Setup
    {
        public static void Configure(IServiceCollection services) => services.AddMassiveJobs().WithMyJob<Plain>();
    }
}");

            // The inner call only warns about trimming (T lacks the DynamicallyAccessedMembers annotation): not an error.
            result.AssertNoErrors();
            StringAssert.Contains(result.Source, "jobs.PlainJob<global::App.Plain, global::MassiveJobs.Core.VoidArgs>");
        }

        [TestMethod]
        public void A_marked_type_parameter_that_calls_can_infer_is_a_warning()
        {
            var result = Run(@"
namespace App
{
    public static class Extensions
    {
        public static MassiveJobsBuilder WithSample<[JobTypeArgument] T>(this MassiveJobsBuilder builder, T sample) where T : class => builder.WithJob<T>();
    }
}");

            // A call that leaves T to inference isn't seen by the generator, so its job would get no invoker.
            var diagnostic = result.GeneratorDiagnostics.Single();
            Assert.AreEqual("MJ0007", diagnostic.Id, diagnostic.ToString());
            Assert.AreEqual(DiagnosticSeverity.Warning, diagnostic.Severity);
        }

        [TestMethod]
        public void A_marked_type_parameter_that_calls_must_name_is_not_a_warning()
        {
            // TArgs could be inferred from args, but TJob can't, so every call names both.
            var result = Run(@"
namespace App
{
    public static class Extensions
    {
        public static MassiveJobsBuilder WithArgs<[JobTypeArgument] TJob, [JobArgsTypeArgument] TArgs>(this MassiveJobsBuilder builder, TArgs args)
            where TJob : class => builder.WithJob<TJob, TArgs>();
    }
}");

            Assert.AreEqual(0, result.GeneratorDiagnostics.Length, string.Join(", ", result.GeneratorDiagnostics));
        }

        [TestMethod]
        public void A_class_without_perform_is_an_error()
        {
            AssertDiagnostic("MJ0001",
                "public class NotAJob { }", "services.AddMassiveJobs().WithJob<NotAJob>();");
        }

        [TestMethod]
        public void Several_args_types_without_one_given_is_an_error()
        {
            AssertDiagnostic("MJ0002",
                "public class Two { public void Perform(int a) { } public void Perform(long a) { } }",
                "services.AddMassiveJobs().WithJob<Two>();");
        }

        [TestMethod]
        public void An_args_type_without_its_perform_is_an_error()
        {
            AssertDiagnostic("MJ0003",
                "public class One { public void Perform(int a) { } }",
                "services.AddMassiveJobs().WithJob<One, string>();");
        }

        [TestMethod]
        public void An_unmarked_type_parameter_is_an_error()
        {
            AssertDiagnostic("MJ0004",
                "public class Plain { public void Perform() { } }",
                "Register<Plain>(services); } static void Register<T>(IServiceCollection s) where T : class { s.AddMassiveJobs().WithJob<T>();");
        }

        [TestMethod]
        public void A_private_job_class_is_a_warning()
        {
            var result = Run(@"
namespace App
{
    public class Outer { private class Hidden : Job<Hidden> { public override void Perform() { } } }
}");

            Assert.AreEqual("MJ0005", result.GeneratorDiagnostics.Single().Id);
            Assert.AreEqual(DiagnosticSeverity.Warning, result.GeneratorDiagnostics.Single().Severity);
            Assert.IsFalse(result.Source.Contains("Hidden"));
        }

        [TestMethod]
        public void A_private_plain_job_is_an_error()
        {
            var result = Run(@"
namespace App
{
    public class Outer
    {
        private class Hidden { public void Perform() { } }

        public static void Configure(IServiceCollection services) => services.AddMassiveJobs().WithJob<Hidden>();
    }
}");

            Assert.AreEqual("MJ0006", result.GeneratorDiagnostics.Single().Id);
        }

        [TestMethod]
        public void Nothing_is_generated_without_massivejobs_core()
        {
            var compilation = CSharpCompilation.Create("NoCore",
                new[] { CSharpSyntaxTree.ParseText("public class A { }") },
                References.Where(r => !r.Display!.EndsWith("MassiveJobs.Core.dll", StringComparison.OrdinalIgnoreCase)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var driver = CSharpGeneratorDriver.Create(new JobsGenerator()).RunGenerators(compilation);

            Assert.AreEqual(0, driver.GetRunResult().GeneratedTrees.Length);
        }

        private static void AssertDiagnostic(string id, string types, string registration)
        {
            var result = Run($@"
namespace App
{{
    {types}

    public static class Setup
    {{
        public static void Configure(IServiceCollection services) {{ {registration} }}
    }}
}}");

            var diagnostic = result.GeneratorDiagnostics.Single();
            Assert.AreEqual(id, diagnostic.Id, diagnostic.ToString());
            Assert.AreEqual(DiagnosticSeverity.Error, diagnostic.Severity);
        }

        // ---- Running the generator ----

        private sealed class Result
        {
            public Result(string source, ImmutableArray<Diagnostic> generatorDiagnostics, ImmutableArray<Diagnostic> compilationErrors)
            {
                Source = source;
                GeneratorDiagnostics = generatorDiagnostics;
                CompilationErrors = compilationErrors;
            }

            public string Source { get; }

            public ImmutableArray<Diagnostic> GeneratorDiagnostics { get; }

            public ImmutableArray<Diagnostic> CompilationErrors { get; }

            public void AssertNoErrors()
            {
                Assert.AreEqual(0, GeneratorDiagnostics.Length, string.Join(Environment.NewLine, GeneratorDiagnostics));
                Assert.AreEqual(0, CompilationErrors.Length, string.Join(Environment.NewLine, CompilationErrors) + Environment.NewLine + Source);
            }
        }

        private static Result Run(string code, LanguageVersion languageVersion = LanguageVersion.Latest)
        {
            var parseOptions = new CSharpParseOptions(languageVersion);
            var compilation = CSharpCompilation.Create("Test.App",
                new[] { CSharpSyntaxTree.ParseText(Usings + code, parseOptions) },
                References,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Disable));

            var driver = CSharpGeneratorDriver.Create(new[] { new JobsGenerator().AsSourceGenerator() }, parseOptions: parseOptions)
                .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

            var run = driver.GetRunResult();
            var source = string.Join(Environment.NewLine, run.GeneratedTrees.Select(t => t.ToString()));
            var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();

            return new Result(source, run.Diagnostics, errors);
        }

        /// <summary>The running runtime's assemblies and the ones next to the tests (MassiveJobs.Core, its dependencies).</summary>
        private static readonly IReadOnlyList<MetadataReference> References = LoadReferences();

        private static IReadOnlyList<MetadataReference> LoadReferences()
        {
            var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Concat(Directory.GetFiles(AppContext.BaseDirectory, "*.dll"))
                .Where(p => !Path.GetFileName(p).StartsWith("MassiveJobs.Core.Generators", StringComparison.OrdinalIgnoreCase))
                .GroupBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First());

            return paths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
        }
    }
}
