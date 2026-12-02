using Microsoft.CodeAnalysis;

namespace MassiveJobs.Core.Generators
{
    internal static class Diagnostics
    {
        private const string Category = "MassiveJobs";

        public static readonly DiagnosticDescriptor NotAJob = new DiagnosticDescriptor(
            "MJ0001", "Not a job",
            "{0} can't be a job: {1}",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
            description: "A job is a class derived from Job or JobAsync, or a class with a public Perform method: Perform(), " +
                         "Perform(CancellationToken), Perform(TArgs) or Perform(TArgs, CancellationToken).");

        public static readonly DiagnosticDescriptor SeveralArgsTypes = new DiagnosticDescriptor(
            "MJ0002", "Perform methods for several argument types",
            "{0} has Perform methods for several argument types ({1}): register it with its arguments type, WithJob<{0}, TArgs>()",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor NoPerformForArgs = new DiagnosticDescriptor(
            "MJ0003", "No Perform method for the arguments",
            "{0} has no public Perform method for arguments {1}",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor TypeParameter = new DiagnosticDescriptor(
            "MJ0004", "Job type unknown at compile time",
            "The job type {0} is a type parameter, so MassiveJobs' generator can't generate its invoker. Pass a concrete type, " +
            "or put [JobTypeArgument] (or [JobArgsTypeArgument]) on {0} so that the generator looks at the calls of this method.",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor PrivateJobClass = new DiagnosticDescriptor(
            "MJ0005", "Job class not visible to WithJobsFromAssembly",
            "Job class {0} isn't accessible to generated code (it's private or protected), so WithJobsFromAssembly won't register " +
            "it. Make it internal or public, or register it with WithJob<{0}>().",
            Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor InaccessibleJob = new DiagnosticDescriptor(
            "MJ0006", "Job type not accessible to generated code",
            "{0} isn't accessible to generated code (it's private or protected), so its invoker can't be generated: make it internal or public",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor InferableJobType = new DiagnosticDescriptor(
            "MJ0007", "Job type argument can be inferred",
            "Calls of {1} can leave {0} to type inference, and MassiveJobs' generator only sees calls that name it ({1}<MyJob>(…)): " +
            "a job passed through an inferred call gets no invoker, and registering it fails at startup. Name the type argument in every call.",
            Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);
    }
}
