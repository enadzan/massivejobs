using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using static MassiveJobs.Core.Tests.TestUtilities;

namespace MassiveJobs.Core.Tests
{
    /// <summary>
    /// Stopping the workers: running jobs get <see cref="MassiveJobsOptions.ShutdownTimeout"/> to finish, then they're
    /// cancelled and their messages redelivered, without counting a retry.
    /// </summary>
    [TestClass]
    public class ShutdownTests : InMemoryTestBase
    {
        private static readonly TimeSpan OneMs = TimeSpan.FromMilliseconds(1);

        [TestInitialize]
        public void Init()
        {
            ShutdownJob.Reset();

            // One job at a time, so a second job waits in the worker's prefetch.
            Options.MaxDegreeOfParallelismPerWorker = 1;
            UseFakeTime();
            Build();
        }

        [TestCleanup]
        public void Cleanup()
        {
            ShutdownJob.Release.TrySetResult(true);
        }

        private IWorkerCoordinator Workers => Services.GetRequiredService<IWorkerCoordinator>();

        // A timeout longer than the shutdown timeout: the default (5 s) would cancel the job while the test advances the
        // clock. With it the job goes to the long-running queue.
        private static void Publish(string mode)
        {
            ShutdownJob.Publish(mode, 60_000);
        }

        private string Queue => string.Format(Options.LongRunningQueueNameTemplate, 0);

        [TestMethod]
        public void Running_jobs_finish_before_the_workers_stop_and_new_ones_are_not_taken()
        {
            Publish(ShutdownJob.Honour);
            WaitFor(() => ShutdownJob.Started == 1, 2000);
            Publish(ShutdownJob.Honour);

            var stop = Workers.StopAsync();

            Time.Advance(Options.ShutdownTimeout - OneMs);
            Assert.IsFalse(ShutdownJob.Token.IsCancellationRequested, "the job isn't cancelled within the shutdown timeout");
            Assert.IsFalse(stop.IsCompleted, "the stop waits for the running job");

            ShutdownJob.Release.TrySetResult(true);
            Assert.IsTrue(stop.Wait(5000), "stopped once the job finished");

            Assert.AreEqual(1, ShutdownJob.Finished);
            Assert.AreEqual(1, ShutdownJob.Started, "the second job wasn't started");
            Assert.AreEqual(1, Messages.GetCount(Queue), "the finished job is acknowledged, the other one is back in the queue");
            Assert.AreEqual(0, Messages.GetDelayedCount(Queue));
        }

        [TestMethod]
        public void Jobs_still_running_at_the_shutdown_timeout_are_cancelled_and_run_again()
        {
            Publish(ShutdownJob.Honour);
            WaitFor(() => ShutdownJob.Started == 1, 2000);

            var stop = Workers.StopAsync();

            // The fake clock cancels the token inside Advance.
            Time.Advance(Options.ShutdownTimeout);
            Assert.IsTrue(ShutdownJob.Token.IsCancellationRequested, "cancelled at the shutdown timeout");
            Assert.IsTrue(stop.Wait(5000), "stopped once the cancelled job ended");

            AssertRedeliveredWithoutRetry();
        }

        [TestMethod]
        public void The_hosts_token_cancels_running_jobs_before_the_shutdown_timeout()
        {
            Publish(ShutdownJob.Honour);
            WaitFor(() => ShutdownJob.Started == 1, 2000);

            using (var hostShutdown = new CancellationTokenSource())
            {
                var stop = Workers.StopAsync(hostShutdown.Token);
                Assert.IsFalse(ShutdownJob.Token.IsCancellationRequested);

                hostShutdown.Cancel();
                Assert.IsTrue(ShutdownJob.Token.IsCancellationRequested, "cancelled with the host's token");
                Assert.IsTrue(stop.Wait(5000));
            }

            AssertRedeliveredWithoutRetry();
        }

        [TestMethod]
        public void A_job_cancelled_by_the_shutdown_is_not_a_failure_whatever_it_throws()
        {
            // Like a database command cancelled by its token: SqlClient throws a SqlException, not an OperationCanceledException.
            Publish(ShutdownJob.ThrowOther);
            WaitFor(() => ShutdownJob.Started == 1, 2000);

            Assert.IsTrue(Workers.StopAsync(new CancellationToken(canceled: true)).Wait(5000));

            AssertRedeliveredWithoutRetry();
        }

        [TestMethod]
        public void Jobs_ignoring_cancellation_are_waited_for_5_seconds_more()
        {
            Publish(ShutdownJob.Ignore);
            WaitFor(() => ShutdownJob.Started == 1, 2000);

            var stop = Workers.StopAsync(new CancellationToken(canceled: true));
            Assert.IsTrue(ShutdownJob.Token.IsCancellationRequested);

            Time.Advance(Worker.JobCancellationTimeout - OneMs);
            Assert.IsFalse(stop.IsCompleted, "waits for the cancelled job");

            Time.Advance(OneMs);
            Assert.IsTrue(stop.Wait(5000), "stops waiting 5 s after cancelling");
            Assert.AreEqual(0, ShutdownJob.Finished, "the job is still running");

            // The worker still holds the job's message: when the job ends after all, it's acknowledged.
            ShutdownJob.Release.TrySetResult(true);
            WaitFor(() => ShutdownJob.Finished == 1 && Messages.GetCount(Queue) == 0, 2000);
            Assert.AreEqual(1, ShutdownJob.Finished);
            Assert.AreEqual(0, Messages.GetCount(Queue), "acknowledged, not redelivered");
        }

        [TestMethod]
        public async Task A_job_interrupted_by_the_shutdown_publishes_no_continuations_until_it_has_finished()
        {
            // Continuations that would run on any outcome: an interrupted job hasn't finished, so none of them may run yet.
            var job = JobInfo.For<ShutdownJob, string>(ShutdownJob.Honour, jobTimeoutMs: 60_000);
            job.ContinueWith(JobInfo.For<ShutdownJob, string>("on-finish"), JobContinuation.OnFinish);
            job.ContinueWith(JobInfo.For<ShutdownJob, string>("on-failure"), JobContinuation.OnFailure);
            Services.GetRequiredService<IJobPublisher>().Publish(job);
            WaitFor(() => ShutdownJob.Started == 1, 2000);

            Assert.IsTrue(Workers.StopAsync(new CancellationToken(canceled: true)).Wait(5000));

            AssertRedeliveredWithoutRetry();
            Assert.AreEqual(0, Messages.GetCount(ImmediateQueue), "no continuation published");

            // The redelivered message still carries them: when the job runs again and finishes, OnFinish runs, OnFailure doesn't.
            ShutdownJob.Release.TrySetResult(true);
            await Workers.StartAsync();

            WaitFor(() => ShutdownJob.Finished == 2 && Messages.GetCount(Queue) == 0 && Messages.GetCount(ImmediateQueue) == 0, 2000);
            Assert.AreEqual(2, ShutdownJob.Finished, "the job, then its OnFinish continuation");
            Assert.AreEqual(3, ShutdownJob.Started, "the interrupted run, the run that finished, OnFinish; not OnFailure");
        }

        [TestMethod]
        public void Disposing_cancels_running_jobs_at_once()
        {
            Publish(ShutdownJob.Honour);
            WaitFor(() => ShutdownJob.Started == 1, 2000);

            MassiveJobsMediator.Deinitialize();

            Assert.IsTrue(ShutdownJob.Token.IsCancellationRequested);
            AssertRedeliveredWithoutRetry();
        }

        [TestMethod]
        public void A_zero_shutdown_timeout_cancels_running_jobs_at_once()
        {
            Publish(ShutdownJob.Honour);
            WaitFor(() => ShutdownJob.Started == 1, 2000);

            // The app's options instance, which the workers read when they stop.
            Services.GetRequiredService<MassiveJobsOptions>().ShutdownTimeout = TimeSpan.Zero;

            Assert.IsTrue(Workers.StopAsync().Wait(5000));
            AssertRedeliveredWithoutRetry();
        }

        private void AssertRedeliveredWithoutRetry()
        {
            Assert.AreEqual(0, ShutdownJob.Finished);
            Assert.AreEqual(1, Messages.GetCount(Queue), "the message is back in its queue");
            Assert.AreEqual(0, Messages.GetDelayedCount(Queue), "no retry was scheduled");
            Assert.AreEqual(0, Messages.GetCount(Options.FailedQueueName));
        }

        // ReSharper disable once ClassNeverInstantiated.Local
        internal class ShutdownJob : JobAsync<ShutdownJob, string>
        {
            public const string Honour = "honour";
            public const string Ignore = "ignore";
            public const string ThrowOther = "throw-other";

            public static int Started;
            public static int Finished;
            public static CancellationToken Token;
            public static TaskCompletionSource<bool> Release = new TaskCompletionSource<bool>();

            public static void Reset()
            {
                Started = 0;
                Finished = 0;
                Token = default;
                Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public override async Task PerformAsync(string mode, CancellationToken cancellationToken)
            {
                Token = cancellationToken;
                Interlocked.Increment(ref Started);

                if (mode == Ignore)
                {
                    await Release.Task;
                }
                else
                {
                    var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
                    {
                        if (await Task.WhenAny(Release.Task, cancelled.Task) == cancelled.Task)
                        {
                            if (mode == ThrowOther) throw new InvalidOperationException("Operation cancelled by user");
                            cancellationToken.ThrowIfCancellationRequested();
                        }
                    }
                }

                Interlocked.Increment(ref Finished);
            }
        }
    }
}
