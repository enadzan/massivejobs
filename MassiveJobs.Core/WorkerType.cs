namespace MassiveJobs.Core
{
    internal enum WorkerType
    {
        Immediate,
        LongRunning,
        Scheduled,
        Periodic,
        Error,
    }
}
