using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;

namespace MassiveJobs.Core
{
    public interface IJobRunner
    {
        /// <summary>
        /// Creates the job in <paramref name="scope"/>, runs it, and disposes it. Throws if the job fails or times out;
        /// the worker then reschedules it. Acknowledging the message is the worker's job, not the runner's.
        /// </summary>
        Task RunJobAsync(JobInfo job, IServiceScope scope, CancellationToken cancellationToken);
    }
}
