using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MassiveJobs.Core.Generators
{
    /// <summary>
    /// Writes one class into every project that references MassiveJobs.Core, so that jobs are registered and run without
    /// reflection (and under trimming and Native AOT):
    /// <list type="bullet">
    /// <item>the project's classes derived from <c>Job</c>/<c>JobAsync</c>, for <c>WithJobsFromAssembly</c>;</item>
    /// <item>an invoker for every plain-class job (one with a <c>PerformAsync</c> or <c>Perform</c> method, not derived from <c>Job</c>/<c>JobAsync</c>)
    /// passed as a type argument marked <c>[JobTypeArgument]</c>, e.g. at <c>WithJob&lt;T&gt;()</c>.</item>
    /// </list>
    /// The generated code compiles as C# 7.3, the default of .NET Framework projects.
    /// </summary>
    [Generator(LanguageNames.CSharp)]
    public sealed class JobsGenerator : IIncrementalGenerator
    {
        private const string CoreNamespace = "MassiveJobs.Core";
        private const string GeneratedJobsAttribute = "MassiveJobs.Core.Generated.GeneratedJobsAttribute";
        private const string JobTypeArgumentAttribute = "MassiveJobs.Core.Generated.JobTypeArgumentAttribute";
        private const string JobArgsTypeArgumentAttribute = "MassiveJobs.Core.Generated.JobArgsTypeArgumentAttribute";
        private const string VoidArgsName = "global::MassiveJobs.Core.VoidArgs";

        private static readonly SymbolDisplayFormat TypeNameFormat = SymbolDisplayFormat.FullyQualifiedFormat
            .WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers | SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var target = context.CompilationProvider.Select((compilation, _) =>
                compilation.GetTypeByMetadataName(GeneratedJobsAttribute) == null ? null : compilation.AssemblyName ?? "Assembly");

            var jobClasses = context.SyntaxProvider.CreateSyntaxProvider(
                    (node, _) => node is ClassDeclarationSyntax c && c.BaseList != null,
                    (ctx, ct) => GetJobClass(ctx, ct))
                .Where(c => c != null)
                .Select((c, _) => c!);

            var jobCalls = context.SyntaxProvider.CreateSyntaxProvider(
                    (node, _) => node is InvocationExpressionSyntax invocation && GetName(invocation.Expression) is GenericNameSyntax,
                    (ctx, ct) => GetJobCall(ctx, ct))
                .Where(c => c != null)
                .Select((c, _) => c!);

            context.RegisterSourceOutput(jobClasses.Collect().Combine(jobCalls.Collect()).Combine(target),
                (spc, input) => Emit(spc, input.Left.Left, input.Left.Right, input.Right));

            // Calls are found by their generic name (cheap), so a call that leaves a marked type parameter to inference
            // isn't seen: warn where such a method is declared instead.
            var inferable = context.SyntaxProvider.CreateSyntaxProvider(
                    (node, _) => node is MethodDeclarationSyntax m && m.TypeParameterList != null && m.ParameterList.Parameters.Count > 0
                                 && m.TypeParameterList.Parameters.Any(p => p.AttributeLists.Count > 0),
                    (ctx, ct) => GetInferableJobTypeParameters(ctx, ct))
                .SelectMany((diagnostics, _) => diagnostics);

            context.RegisterSourceOutput(inferable, (spc, diagnostic) => spc.ReportDiagnostic(diagnostic));
        }

        private static SimpleNameSyntax? GetName(ExpressionSyntax expression)
        {
            switch (expression)
            {
                case SimpleNameSyntax name:
                    return name;
                case MemberAccessExpressionSyntax memberAccess:
                    return memberAccess.Name;
                case MemberBindingExpressionSyntax memberBinding:
                    return memberBinding.Name;
                default:
                    return null;
            }
        }

        // ---- Classes derived from Job / JobAsync ----

        private static JobClass? GetJobClass(GeneratorSyntaxContext ctx, CancellationToken ct)
        {
            if (!(ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) is INamedTypeSymbol type)) return null;
            if (type.IsAbstract || IsGeneric(type) || !DerivesFromJobBase(type)) return null;

            // A partial class is declared more than once: report it at its first declaration only.
            if (type.DeclaringSyntaxReferences.Length > 1 && type.DeclaringSyntaxReferences[0].GetSyntax(ct) != ctx.Node) return null;

            if (IsJobAsyncWithoutPerform(type))
            {
                var location = ((ClassDeclarationSyntax)ctx.Node).Identifier.GetLocation();
                return new JobClass(type.ToDisplayString(TypeNameFormat), Diagnostic.Create(Diagnostics.NoPerformAsync, location, type.Name));
            }

            var name = type.ToDisplayString(TypeNameFormat);

            if (!ctx.SemanticModel.Compilation.IsSymbolAccessibleWithin(type, ctx.SemanticModel.Compilation.Assembly))
            {
                var location = ((ClassDeclarationSyntax)ctx.Node).Identifier.GetLocation();
                return new JobClass(name, Diagnostic.Create(Diagnostics.PrivateJobClass, location, type.Name));
            }

            return new JobClass(name, null);
        }

        private static bool IsGeneric(INamedTypeSymbol type)
        {
            for (var t = type; t != null; t = t.ContainingType)
            {
                if (t.TypeParameters.Length > 0) return true;
            }

            return false;
        }

        /// <summary>
        /// A class derived from <c>JobAsync</c> that overrides neither <c>PerformAsync</c> nor the obsolete <c>Perform</c>
        /// (its 1.0 name): its run would fail with NotImplementedException.
        /// </summary>
        private static bool IsJobAsyncWithoutPerform(INamedTypeSymbol type)
        {
            for (var t = type; t != null; t = t.BaseType)
            {
                if (t.Name == "JobAsync" && t.ContainingNamespace?.ToDisplayString() == CoreNamespace) return true;
                if (t.Name == "JobBase" && t.ContainingNamespace?.ToDisplayString() == CoreNamespace) return false;

                var overrides = t.GetMembers("PerformAsync").Concat(t.GetMembers("Perform"))
                    .OfType<IMethodSymbol>().Any(m => m.IsOverride && !m.IsAbstract);
                if (overrides) return false;
            }

            return false;
        }

        private static bool DerivesFromJobBase(ITypeSymbol type)
        {
            for (var t = type.BaseType; t != null; t = t.BaseType)
            {
                // JobBase<…> is the common base of Job<…> and JobAsync<…> (its constructor is private protected).
                if (t.Name == "JobBase" && t.ContainingNamespace?.ToDisplayString() == CoreNamespace) return true;
            }

            return false;
        }

        // ---- Calls with a job type argument ----

        private static JobCall? GetJobCall(GeneratorSyntaxContext ctx, CancellationToken ct)
        {
            var invocation = (InvocationExpressionSyntax)ctx.Node;
            if (!(ctx.SemanticModel.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol method)) return null;

            GetTypeArguments(method, out var typeParameters, out var typeArguments);

            var jobIndex = IndexOfAttribute(typeParameters, JobTypeArgumentAttribute);
            if (jobIndex < 0) return null;

            var argsIndex = IndexOfAttribute(typeParameters, JobArgsTypeArgumentAttribute);
            var jobType = typeArguments[jobIndex];
            var argsType = argsIndex >= 0 ? typeArguments[argsIndex] : null;
            var location = GetName(invocation.Expression)?.GetLocation() ?? invocation.GetLocation();

            return Analyze(jobType, argsType, location, ctx.SemanticModel.Compilation);
        }

        /// <summary>
        /// The type parameters of the declared method and the call's type arguments. An extension method called as one
        /// (<c>builder.WithMyJob&lt;T&gt;()</c>) is "reduced": the type parameters inferred from the receiver are gone, and
        /// its type parameters don't carry the declared ones' attributes.
        /// </summary>
        private static void GetTypeArguments(IMethodSymbol method, out ImmutableArray<ITypeParameterSymbol> typeParameters, out ITypeSymbol[] typeArguments)
        {
            if (method.ReducedFrom is IMethodSymbol declared)
            {
                typeParameters = declared.TypeParameters;
                typeArguments = new ITypeSymbol[typeParameters.Length];

                var next = 0;
                for (var i = 0; i < typeParameters.Length; i++)
                {
                    var inferred = method.GetTypeInferredDuringReduction(typeParameters[i]);
                    typeArguments[i] = inferred ?? (next < method.TypeArguments.Length ? method.TypeArguments[next++] : typeParameters[i]);
                }

                return;
            }

            typeParameters = method.OriginalDefinition.TypeParameters;
            typeArguments = method.TypeArguments.ToArray();
        }

        private static int IndexOfAttribute(ImmutableArray<ITypeParameterSymbol> typeParameters, string attributeName)
        {
            for (var i = 0; i < typeParameters.Length; i++)
            {
                if (HasAttribute(typeParameters[i], attributeName)) return i;
            }

            return -1;
        }

        private static bool HasAttribute(ISymbol symbol, string attributeName)
            => symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == attributeName);

        // ---- Marked type parameters that calls can infer ----

        // C# infers type arguments only when it can infer all of them: a method with a type parameter that no parameter
        // mentions (WithJob<TJob, TArgs>(TArgs args)) is always called with the type arguments named.
        private static ImmutableArray<Diagnostic> GetInferableJobTypeParameters(GeneratorSyntaxContext ctx, CancellationToken ct)
        {
            if (!(ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) is IMethodSymbol method)) return ImmutableArray<Diagnostic>.Empty;

            var inferable = method.TypeParameters.All(tp => method.Parameters.Any(p => Mentions(p.Type, tp)));
            if (!inferable) return ImmutableArray<Diagnostic>.Empty;

            return method.TypeParameters
                .Where(tp => HasAttribute(tp, JobTypeArgumentAttribute) || HasAttribute(tp, JobArgsTypeArgumentAttribute))
                .Select(tp => Diagnostic.Create(Diagnostics.InferableJobType, tp.Locations.FirstOrDefault(), tp.Name, method.Name))
                .ToImmutableArray();
        }

        private static bool Mentions(ITypeSymbol type, ITypeParameterSymbol typeParameter)
        {
            switch (type)
            {
                case ITypeParameterSymbol t:
                    return SymbolEqualityComparer.Default.Equals(t, typeParameter);
                case IArrayTypeSymbol array:
                    return Mentions(array.ElementType, typeParameter);
                case INamedTypeSymbol named:
                    return named.TypeArguments.Any(a => Mentions(a, typeParameter));
                default:
                    return false;
            }
        }

        private static JobCall? Analyze(ITypeSymbol jobType, ITypeSymbol? argsType, Location location, Compilation compilation)
        {
            // A type parameter that is itself marked: the calls of the enclosing method are looked at instead.
            if (jobType is ITypeParameterSymbol jobTypeParameter)
            {
                return HasAttribute(jobTypeParameter, JobTypeArgumentAttribute)
                    ? null
                    : Error(Diagnostics.TypeParameter, location, jobType.Name);
            }

            if (jobType.TypeKind == TypeKind.Error) return null;

            var jobName = jobType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

            if (jobType.TypeKind != TypeKind.Class) return Error(Diagnostics.NotAJob, location, jobName, "it must be a class");

            // Derived from Job/JobAsync: runs through its base class. Abstract: refused when it's registered.
            if (DerivesFromJobBase(jobType) || jobType.IsAbstract) return null;

            if (argsType is ITypeParameterSymbol argsTypeParameter)
            {
                return HasAttribute(argsTypeParameter, JobArgsTypeArgumentAttribute)
                    ? null
                    : Error(Diagnostics.TypeParameter, location, argsType.Name);
            }

            if (!compilation.IsSymbolAccessibleWithin(jobType, compilation.Assembly)) return Error(Diagnostics.InaccessibleJob, location, jobName);

            var performs = GetPerformMethods(jobType);

            Perform? perform;
            if (argsType != null)
            {
                var isVoid = IsVoidArgs(argsType);
                perform = performs
                    .Where(p => isVoid ? p.ArgsType == null : p.ArgsType != null && SymbolEqualityComparer.Default.Equals(p.ArgsType, argsType))
                    .OrderByDescending(p => p.TakesToken)
                    .FirstOrDefault();

                if (perform == null)
                {
                    return Error(Diagnostics.NoPerformForArgs, location, jobName, argsType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                }
            }
            else
            {
                var argsTypes = new List<ITypeSymbol?>();
                foreach (var p in performs)
                {
                    if (!argsTypes.Any(t => t == null ? p.ArgsType == null : SymbolEqualityComparer.Default.Equals(t, p.ArgsType))) argsTypes.Add(p.ArgsType);
                }

                if (argsTypes.Count == 0) return Error(Diagnostics.NotAJob, location, jobName, "it isn't derived from Job or JobAsync, and it has no public PerformAsync or Perform method");

                if (argsTypes.Count > 1)
                {
                    var names = string.Join(", ", argsTypes.Select(t => t == null ? "none" : t.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                    return Error(Diagnostics.SeveralArgsTypes, location, jobName, names);
                }

                perform = performs.OrderByDescending(p => p.TakesToken).First();
            }

            if (perform.ArgsType != null && !compilation.IsSymbolAccessibleWithin(perform.ArgsType, compilation.Assembly))
            {
                return Error(Diagnostics.InaccessibleJob, location, perform.ArgsType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
            }

            var shape = perform.ArgsType == null
                ? perform.TakesToken ? PerformShape.Token : PerformShape.NoArgs
                : perform.TakesToken ? PerformShape.ArgsAndToken : PerformShape.Args;

            return new JobCall(new PlainJob(
                jobType.ToDisplayString(TypeNameFormat),
                perform.ArgsType?.ToDisplayString(TypeNameFormat) ?? VoidArgsName,
                shape,
                GetResult(perform.Method.ReturnType),
                perform.Method.Name), null);
        }

        private static JobCall Error(DiagnosticDescriptor descriptor, Location location, params object[] args)
            => new JobCall(null, Diagnostic.Create(descriptor, location, args));

        private static bool IsVoidArgs(ITypeSymbol type)
            => type.Name == "VoidArgs" && type.ContainingNamespace?.ToDisplayString() == CoreNamespace;

        private sealed class Perform
        {
            public Perform(IMethodSymbol method, ITypeSymbol? argsType, bool takesToken)
            {
                Method = method;
                ArgsType = argsType;
                TakesToken = takesToken;
            }

            public IMethodSymbol Method { get; }

            /// <summary>Null for a method without arguments (VoidArgs).</summary>
            public ITypeSymbol? ArgsType { get; }

            public bool TakesToken { get; }
        }

        /// <summary>
        /// The public instance Perform methods, the type's own and inherited ones: (), (CancellationToken), (TArgs) and
        /// (TArgs, CancellationToken); the PerformAsync methods instead when it has none. A class with a Perform keeps
        /// running it as in 1.1, whatever PerformAsync methods it has (helpers, say).
        /// </summary>
        private static List<Perform> GetPerformMethods(ITypeSymbol jobType)
        {
            var performs = GetPerformMethods(jobType, "Perform");
            return performs.Count > 0 ? performs : GetPerformMethods(jobType, "PerformAsync");
        }

        private static List<Perform> GetPerformMethods(ITypeSymbol jobType, string name)
        {
            var performs = new List<Perform>();

            for (var t = jobType; t != null; t = t.BaseType)
            {
                foreach (var method in t.GetMembers(name).OfType<IMethodSymbol>())
                {
                    if (method.DeclaredAccessibility != Accessibility.Public || method.IsStatic || method.IsGenericMethod
                        || method.MethodKind != MethodKind.Ordinary || method.Parameters.Any(p => p.RefKind != RefKind.None))
                    {
                        continue;
                    }

                    // An override, or a method hidden by one with the same parameters, is there once.
                    if (performs.Any(p => SameParameters(p.Method, method))) continue;

                    var parameters = method.Parameters;
                    if (parameters.Length == 0)
                    {
                        performs.Add(new Perform(method, null, false));
                    }
                    else if (parameters.Length == 1)
                    {
                        performs.Add(IsCancellationToken(parameters[0].Type)
                            ? new Perform(method, null, true)
                            : new Perform(method, parameters[0].Type, false));
                    }
                    else if (parameters.Length == 2 && IsCancellationToken(parameters[1].Type))
                    {
                        performs.Add(new Perform(method, parameters[0].Type, true));
                    }
                }
            }

            return performs;
        }

        private static bool SameParameters(IMethodSymbol a, IMethodSymbol b)
            => a.Parameters.Length == b.Parameters.Length
               && a.Parameters.Zip(b.Parameters, (x, y) => SymbolEqualityComparer.Default.Equals(x.Type, y.Type)).All(same => same);

        private static bool IsCancellationToken(ITypeSymbol type)
            => type.ToDisplayString() == "System.Threading.CancellationToken";

        private static PerformResult GetResult(ITypeSymbol returnType)
        {
            for (var t = returnType; t != null; t = t.BaseType)
            {
                if (t.ContainingNamespace?.ToDisplayString() != "System.Threading.Tasks") continue;
                if (t.Name == "Task") return PerformResult.Task;
                if (t.Name == "ValueTask") return PerformResult.ValueTask;
            }

            return PerformResult.Sync;
        }

        // ---- The generated class ----

        private static void Emit(SourceProductionContext spc, ImmutableArray<JobClass> jobClasses, ImmutableArray<JobCall> jobCalls, string? assemblyName)
        {
            // Without MassiveJobs.Core there's nothing to register with.
            if (assemblyName == null) return;

            foreach (var diagnostic in jobClasses.Select(c => c.Diagnostic).Concat(jobCalls.Select(c => c.Diagnostic)).Where(d => d != null).Distinct())
            {
                spc.ReportDiagnostic(diagnostic!);
            }

            var jobs = jobClasses.Where(c => c.Diagnostic == null).Select(c => c.FullName).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();

            var plainJobs = jobCalls.Where(c => c.Job != null).Select(c => c.Job!).Distinct()
                .OrderBy(j => j.JobTypeName, StringComparer.Ordinal).ThenBy(j => j.ArgsTypeName, StringComparer.Ordinal).ToList();

            var className = "Jobs_" + ToIdentifier(assemblyName);

            var source = new StringBuilder();
            source.AppendLine("// <auto-generated/>");
            source.AppendLine("// MassiveJobs.Core.Generators: the jobs of this assembly (for WithJobsFromAssembly) and the invokers of its plain-class jobs.");
            source.AppendLine("#pragma warning disable");
            source.AppendLine();
            source.AppendLine($"[assembly: global::MassiveJobs.Core.Generated.GeneratedJobsAttribute(typeof(global::MassiveJobsGenerated.{className}))]");
            source.AppendLine();
            source.AppendLine("namespace MassiveJobsGenerated");
            source.AppendLine("{");
            source.AppendLine("    [global::System.CodeDom.Compiler.GeneratedCode(\"MassiveJobs.Core.Generators\", \"1.0.0\")]");
            source.AppendLine($"    internal sealed class {className} : global::MassiveJobs.Core.Generated.IGeneratedJobs");
            source.AppendLine("    {");
            source.AppendLine("        public void Register(global::MassiveJobs.Core.Generated.GeneratedJobsCollector jobs)");
            source.AppendLine("        {");

            foreach (var job in jobs)
            {
                source.AppendLine($"            jobs.Job<{job}>();");
            }

            foreach (var job in plainJobs)
            {
                source.AppendLine($"            jobs.PlainJob<{job.JobTypeName}, {job.ArgsTypeName}>({(job.Result == PerformResult.Sync ? "false" : "true")}, {Invoker(job)});");
            }

            source.AppendLine("        }");
            source.AppendLine("    }");
            source.AppendLine("}");

            spc.AddSource("MassiveJobs.GeneratedJobs.g.cs", source.ToString());
        }

        private static string Invoker(PlainJob job)
        {
            string arguments;
            switch (job.Shape)
            {
                case PerformShape.NoArgs:
                    arguments = "";
                    break;
                case PerformShape.Token:
                    arguments = "cancellationToken";
                    break;
                case PerformShape.Args:
                    arguments = $"({job.ArgsTypeName})args";
                    break;
                default:
                    arguments = $"({job.ArgsTypeName})args, cancellationToken";
                    break;
            }

            var call = $"(({job.JobTypeName})job).{job.MethodName}({arguments})";

            switch (job.Result)
            {
                case PerformResult.Task:
                    return $"(job, args, cancellationToken) => {call}";
                case PerformResult.ValueTask:
                    return $"(job, args, cancellationToken) => {call}.AsTask()";
                default:
                    return $"(job, args, cancellationToken) => {{ {call}; return null; }}";
            }
        }

        private static string ToIdentifier(string name)
        {
            var identifier = new StringBuilder(name.Length);
            foreach (var c in name) identifier.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            return identifier.ToString();
        }
    }
}
