#if !NET
using System.Threading;
using System.Threading.Tasks;

namespace MassiveJobs.Core
{
    /// <summary>
    /// The async cancellation methods of .NET 8+ on netstandard2.0, so library code awaits them on every target: there they
    /// run synchronously, as the only way that target has.
    /// </summary>
    internal static class CancellationPolyfills
    {
        public static Task CancelAsync(this CancellationTokenSource source)
        {
            source.Cancel();
            return Task.CompletedTask;
        }

        public static ValueTask DisposeAsync(this CancellationTokenRegistration registration)
        {
            registration.Dispose();
            return default;
        }
    }
}
#endif
