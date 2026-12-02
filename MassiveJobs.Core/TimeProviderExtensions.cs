using System;
using System.Threading;
using System.Threading.Tasks;

namespace MassiveJobs.Core
{
    /// <summary>
    /// The <see cref="TimeProvider"/> operations the library uses, the same on .NET 8+ (in-box overloads) and on
    /// netstandard2.0 (Microsoft.Bcl.TimeProvider's extensions).
    /// </summary>
    internal static class TimeProviderExtensions
    {
        public static DateTime UtcNow(this TimeProvider timeProvider) => timeProvider.GetUtcNow().UtcDateTime;

        public static Task DelayAsync(this TimeProvider timeProvider, TimeSpan delay, CancellationToken cancellationToken)
        {
#if NET
            return Task.Delay(delay, timeProvider, cancellationToken);
#else
            return TimeProviderTaskExtensions.Delay(timeProvider, delay, cancellationToken);
#endif
        }

        /// <summary>A token source cancelled after <paramref name="delay"/> on this clock.</summary>
        public static CancellationTokenSource CreateTimeoutSource(this TimeProvider timeProvider, TimeSpan delay)
        {
#if NET
            return new CancellationTokenSource(delay, timeProvider);
#else
            return TimeProviderTaskExtensions.CreateCancellationTokenSource(timeProvider, delay);
#endif
        }

        /// <summary>Whether <paramref name="interval"/> has passed since <paramref name="startTimestamp"/> (<see cref="TimeProvider.GetTimestamp"/>).</summary>
        public static bool HasElapsed(this TimeProvider timeProvider, long startTimestamp, TimeSpan interval)
        {
            return timeProvider.GetElapsedTime(startTimestamp) >= interval;
        }
    }
}
