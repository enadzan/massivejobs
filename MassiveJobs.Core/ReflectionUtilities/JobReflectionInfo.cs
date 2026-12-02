using System;
using System.Reflection;
using System.Threading;

namespace MassiveJobs.Core.ReflectionUtilities
{
    /// <summary>
    /// A job's <c>Perform</c> method as a compiled delegate: <see cref="Perform"/>(job, args, cancellationToken) calls
    /// whichever of the four shapes the job has, and returns what it returns (a task for an async one, else null).
    /// </summary>
    internal sealed class JobReflectionInfo
    {
        /// <summary>
        /// True when Perform returns a <see cref="System.Threading.Tasks.Task"/>.
        /// </summary>
        public bool IsAsync { get; }

        public Func<object, object?, CancellationToken, object?> Perform { get; }

        public JobReflectionInfo(MethodInfo perfMethod, PerformMethodType perfMethodType)
        {
            IsAsync = typeof(System.Threading.Tasks.Task).IsAssignableFrom(perfMethod.ReturnType);

            var jobType = perfMethod.DeclaringType ?? throw new ArgumentException($"{perfMethod} has no declaring type", nameof(perfMethod));

            switch (perfMethodType)
            {
                case PerformMethodType.NoArgs:
                    Perform = CreatePerform(nameof(CreateNoArgs), perfMethod, jobType, perfMethod.ReturnType);
                    break;
                case PerformMethodType.NeedsArgs:
                    Perform = CreatePerform(nameof(CreateArgs), perfMethod, jobType, perfMethod.GetParameters()[0].ParameterType, perfMethod.ReturnType);
                    break;
                case PerformMethodType.NeedsCancellationToken:
                    Perform = CreatePerform(nameof(CreateToken), perfMethod, jobType, perfMethod.ReturnType);
                    break;
                case PerformMethodType.NeedsArgsAndCancellationToken:
                    Perform = CreatePerform(nameof(CreateArgsToken), perfMethod, jobType, perfMethod.GetParameters()[0].ParameterType, perfMethod.ReturnType);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(perfMethodType));
            }
        }

        /// <summary>
        /// Calls the factory <paramref name="name"/> (or its <c>Void</c> variant when Perform returns nothing) with
        /// <paramref name="typeArguments"/>: the job type, the arguments type if any, then the return type.
        /// </summary>
        private static Func<object, object?, CancellationToken, object?> CreatePerform(string name, MethodInfo perfMethod, params Type[] typeArguments)
        {
            if (typeArguments[typeArguments.Length - 1] == typeof(void))
            {
                name += "Void";
                Array.Resize(ref typeArguments, typeArguments.Length - 1);
            }

            var factory = typeof(JobReflectionInfo).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"Cannot find method: {name}");

            return (Func<object, object?, CancellationToken, object?>)factory.MakeGenericMethod(typeArguments).Invoke(null, new object[] { perfMethod })!;
        }

        // The arguments are null for VoidArgs, and may be for a reference type.

        private static Func<object, object?, CancellationToken, object?> CreateNoArgs<TTarget, TReturn>(MethodInfo methodInfo)
        {
            var perform = (Func<TTarget, TReturn>)Delegate.CreateDelegate(typeof(Func<TTarget, TReturn>), methodInfo);
            return (target, args, ct) => perform((TTarget)target);
        }

        private static Func<object, object?, CancellationToken, object?> CreateNoArgsVoid<TTarget>(MethodInfo methodInfo)
        {
            var perform = (Action<TTarget>)Delegate.CreateDelegate(typeof(Action<TTarget>), methodInfo);
            return (target, args, ct) =>
            {
                perform((TTarget)target);
                return null;
            };
        }

        private static Func<object, object?, CancellationToken, object?> CreateArgs<TTarget, TArgs, TReturn>(MethodInfo methodInfo)
        {
            var perform = (Func<TTarget, TArgs, TReturn>)Delegate.CreateDelegate(typeof(Func<TTarget, TArgs, TReturn>), methodInfo);
            return (target, args, ct) => perform((TTarget)target, (TArgs)args!);
        }

        private static Func<object, object?, CancellationToken, object?> CreateArgsVoid<TTarget, TArgs>(MethodInfo methodInfo)
        {
            var perform = (Action<TTarget, TArgs>)Delegate.CreateDelegate(typeof(Action<TTarget, TArgs>), methodInfo);
            return (target, args, ct) =>
            {
                perform((TTarget)target, (TArgs)args!);
                return null;
            };
        }

        private static Func<object, object?, CancellationToken, object?> CreateToken<TTarget, TReturn>(MethodInfo methodInfo)
        {
            var perform = (Func<TTarget, CancellationToken, TReturn>)Delegate.CreateDelegate(typeof(Func<TTarget, CancellationToken, TReturn>), methodInfo);
            return (target, args, ct) => perform((TTarget)target, ct);
        }

        private static Func<object, object?, CancellationToken, object?> CreateTokenVoid<TTarget>(MethodInfo methodInfo)
        {
            var perform = (Action<TTarget, CancellationToken>)Delegate.CreateDelegate(typeof(Action<TTarget, CancellationToken>), methodInfo);
            return (target, args, ct) =>
            {
                perform((TTarget)target, ct);
                return null;
            };
        }

        private static Func<object, object?, CancellationToken, object?> CreateArgsToken<TTarget, TArgs, TReturn>(MethodInfo methodInfo)
        {
            var perform = (Func<TTarget, TArgs, CancellationToken, TReturn>)Delegate.CreateDelegate(typeof(Func<TTarget, TArgs, CancellationToken, TReturn>), methodInfo);
            return (target, args, ct) => perform((TTarget)target, (TArgs)args!, ct);
        }

        private static Func<object, object?, CancellationToken, object?> CreateArgsTokenVoid<TTarget, TArgs>(MethodInfo methodInfo)
        {
            var perform = (Action<TTarget, TArgs, CancellationToken>)Delegate.CreateDelegate(typeof(Action<TTarget, TArgs, CancellationToken>), methodInfo);
            return (target, args, ct) =>
            {
                perform((TTarget)target, (TArgs)args!, ct);
                return null;
            };
        }
    }

    internal enum PerformMethodType
    {
        NoArgs = 0,
        NeedsArgs = 1,
        NeedsCancellationToken = 2,
        NeedsArgsAndCancellationToken = 3
    }
}
