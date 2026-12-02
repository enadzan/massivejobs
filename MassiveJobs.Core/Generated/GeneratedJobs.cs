using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace MassiveJobs.Core.Generated
{
    // The types in this namespace are for the code MassiveJobs' source generator writes into the projects that reference
    // MassiveJobs.Core. They're public because that code is in other assemblies; apps don't use them.

    /// <summary>
    /// Points to the class MassiveJobs' source generator wrote into this assembly: its jobs derived from <c>Job</c> or
    /// <c>JobAsync</c> (for <see cref="MassiveJobsBuilder.WithJobsFromAssembly"/>), and the invokers of the plain-class
    /// jobs it registers.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
    public sealed class GeneratedJobsAttribute : Attribute
    {
        public GeneratedJobsAttribute([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type registrar)
        {
            Registrar = registrar;
        }

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
        public Type Registrar { get; }
    }

    /// <summary>Implemented by the class MassiveJobs' source generator writes into an assembly.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface IGeneratedJobs
    {
        void Register(GeneratedJobsCollector jobs);
    }

    /// <summary>
    /// On a type parameter: its type argument is a job. MassiveJobs' source generator generates the invoker of a
    /// plain-class job (one not derived from <c>Job</c> or <c>JobAsync</c>) at every call that passes a concrete type
    /// for it. Put it on the type parameter of your own generic method that passes its type argument on.
    /// </summary>
    [AttributeUsage(AttributeTargets.GenericParameter)]
    public sealed class JobTypeArgumentAttribute : Attribute
    {
    }

    /// <summary>On a type parameter next to a <see cref="JobTypeArgumentAttribute"/> one: the job's arguments type.</summary>
    [AttributeUsage(AttributeTargets.GenericParameter)]
    public sealed class JobArgsTypeArgumentAttribute : Attribute
    {
    }

    /// <summary>What an assembly's generated class registers.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class GeneratedJobsCollector
    {
        internal GeneratedJobsCollector()
        {
        }

        internal List<Func<JobRegistration>> Jobs { get; } = new List<Func<JobRegistration>>();

        internal List<PlainJobInvoker> PlainJobs { get; } = new List<PlainJobInvoker>();

        /// <summary>A class derived from <c>Job</c> or <c>JobAsync</c>.</summary>
        public void Job<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob>()
            where TJob : class
        {
            Jobs.Add(() => JobRegistration.Create<TJob>());
        }

        /// <summary>
        /// A plain class with a <c>Perform</c> method for <typeparamref name="TArgs"/> (<see cref="VoidArgs"/> for none).
        /// <paramref name="perform"/> calls it: it returns the method's task, or null for a synchronous one.
        /// </summary>
        public void PlainJob<TJob, TArgs>(bool isAsync, Func<object, object, CancellationToken, object> perform)
            where TJob : class
        {
            if (perform == null) throw new ArgumentNullException(nameof(perform));

            PlainJobs.Add(new PlainJobInvoker(typeof(TJob), typeof(TArgs), new JobInvoker(isAsync, (job, args, ct) => perform(job, args!, ct))));
        }
    }

    /// <summary>How to call a job's <c>Perform</c>: it returns the task of an async one, null otherwise.</summary>
    internal sealed class JobInvoker
    {
        public JobInvoker(bool isAsync, Func<object, object?, CancellationToken, object?> perform)
        {
            IsAsync = isAsync;
            Perform = perform;
        }

        public bool IsAsync { get; }

        public Func<object, object?, CancellationToken, object?> Perform { get; }
    }

    internal sealed class PlainJobInvoker
    {
        public PlainJobInvoker(Type jobType, Type argsType, JobInvoker invoker)
        {
            JobType = jobType;
            ArgsType = argsType;
            Invoker = invoker;
        }

        public Type JobType { get; }

        public Type ArgsType { get; }

        public JobInvoker Invoker { get; }
    }
}
