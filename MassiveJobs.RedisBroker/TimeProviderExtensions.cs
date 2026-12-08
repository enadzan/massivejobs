using System;
using System.Threading;
using System.Threading.Tasks;

namespace MassiveJobs.RedisBroker
{
    /// <summary>Waits on a <see cref="TimeProvider"/>, the same on .NET 8+ and netstandard2.0 (like Core's helper).</summary>
    internal static class TimeProviderExtensions
    {
        public static Task DelayAsync(this TimeProvider timeProvider, TimeSpan delay, CancellationToken cancellationToken)
        {
#if NET
            return Task.Delay(delay, timeProvider, cancellationToken);
#else
            return TimeProviderTaskExtensions.Delay(timeProvider, delay, cancellationToken);
#endif
        }
    }
}
