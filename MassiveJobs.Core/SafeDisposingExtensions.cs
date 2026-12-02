using Microsoft.Extensions.Logging;
using System;

namespace MassiveJobs.Core
{
    internal static class SafeDisposingExtensions
    {
        public static void SafeDispose(this IDisposable? disposable, ILogger? logger = null)
        {
            try
            {
                if (disposable == null) return;

                if (logger != null) Log.Disposing(logger, disposable.GetType());

                disposable.Dispose();

                if (logger != null) Log.Disposed(logger, disposable.GetType());
            }
            catch (Exception ex)
            {
                if (logger != null) Log.DisposeFailed(logger, ex, disposable!.GetType());
            }
        }
    }
}
