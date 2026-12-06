using Microsoft.CodeAnalysis;

namespace MassiveJobs.Core.Generators
{
    /// <summary>A class derived from Job or JobAsync (for WithJobsFromAssembly), or the warning why it can't be listed.</summary>
    internal sealed record JobClass(string FullName, Diagnostic? Diagnostic);

    /// <summary>A call with a job type argument: the plain-class job it needs an invoker for, or the error.</summary>
    internal sealed record JobCall(PlainJob? Job, Diagnostic? Diagnostic);

    internal enum PerformShape
    {
        NoArgs,
        Token,
        Args,
        ArgsAndToken
    }

    internal enum PerformResult
    {
        Sync,
        Task,
        ValueTask
    }

    /// <summary>
    /// A plain-class job: the invoker calls <c>((JobTypeName)job).MethodName(…)</c> (<c>PerformAsync</c> or <c>Perform</c>).
    /// Type names are fully qualified, with <c>global::</c>.
    /// </summary>
    internal sealed record PlainJob(string JobTypeName, string ArgsTypeName, PerformShape Shape, PerformResult Result, string MethodName);
}

namespace System.Runtime.CompilerServices
{
    // Records on netstandard2.0.
    internal static class IsExternalInit
    {
    }
}
