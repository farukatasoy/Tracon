using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.QueuedWorkflowHarness;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A run queued from host code is recovered like one queued over HTTP: the same job, the same chain, the same checkpoint.
/// </summary>
/// <remarks>
/// A host that wrote its own job handler around <c>IJobStore.EnqueueAsync</c> would lose all of this: the chain, the
/// continuation and the attempt limit belong to the job the queue writes. The crash is played in-process
/// (<see cref="QueuedWorkflowHarness.StartDoomedAttemptAsync"/>) and the shutdown with two hosts that share one SQLite
/// database, the way a deploy replaces a process.
/// </remarks>
public sealed class WorkflowRunQueueRecoveryTests
{
    private static readonly TimeSpan DeadLease = TimeSpan.FromMilliseconds(300);

    [Fact]
    public async Task A_run_queued_from_host_code_that_was_interrupted_is_continued_from_its_checkpoint()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Message = "episode 7" });

        await StartDoomedAttemptAsync(host, probe, DeadLease);

        var job = await LeaseAsync(host, "survivor", TimeSpan.FromMinutes(5));

        job.Id.ShouldBe(queued.JobId);
        job.Attempt.ShouldBe(2, "the job carries the attempts a recovery needs: one for the run, one for its continuation");

        await RunAttemptAsync(host, job, "survivor");

        probe.FirstCalls.ShouldBe(1, "the first step finished before the crash; its checkpoint covers it");
        probe.SecondCalls.ShouldBe(2, "the step that was running when the worker died runs again");

        var runs = await WorkflowRunsOfAsync(host);
        var head = runs.Single(run => run.Id == queued.RunId);
        var continuation = runs.Single(run => run.Id != queued.RunId);

        head.Status.ShouldBe(RunStatus.Failed);
        head.Error.ShouldNotBeNull().Type.ShouldBe("interrupted");
        continuation.Status.ShouldBe(RunStatus.Completed, continuation.Error?.Message);
        continuation.ContinuedFromRunId.ShouldBe(queued.RunId);
        continuation.SessionId.ShouldBe(queued.SessionId);
    }

    /// <summary>
    /// The domain labels the host queued the run with are on the continuation too: the chain stays under one domain record
    /// although the process that queued it is gone.
    /// </summary>
    [Fact]
    public async Task The_labels_the_run_was_queued_with_reach_the_continuation()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest
            {
                WorkflowName = Recoverable,
                UserId = "ada",
                Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["episode"] = "7" },
            });

        await StartDoomedAttemptAsync(host, probe, DeadLease);

        var job = await LeaseAsync(host, "survivor", TimeSpan.FromMinutes(5));
        await RunAttemptAsync(host, job, "survivor");

        var continuation = (await WorkflowRunsOfAsync(host)).Single(run => run.Id != queued.RunId);

        continuation.Status.ShouldBe(RunStatus.Completed, continuation.Error?.Message);
        continuation.UserId.ShouldBe("ada");
        continuation.Labels.ShouldNotBeNull().ShouldContainKeyAndValue("episode", "7");
    }

    /// <summary>
    /// A graceful shutdown closes the run it stops as Canceled and leaves the job to its lease; the next host continues it.
    /// </summary>
    [Fact]
    public async Task A_run_queued_from_host_code_that_a_host_shutdown_stopped_is_continued_by_the_next_host()
    {
        using var database = new TempSqliteDatabase("workflow-queue-graceful-resume");
        var probe = new RecoveryProbe();
        await using var lifetime = probe;

        Guid runId;

        await using (var first = await StartOnDatabaseAsync(probe, database))
        {
            await SaveRecoverableInStoreAsync(first);

            var reached = probe.ArmHang(StepBehavior.HangUntilCancelled);

            runId = (await EnqueueRunAsync(first, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Message = "episode 7" })).RunId;

            await reached.WaitAsync(TimeSpan.FromSeconds(30));
            await WaitUntil.TrueAsync(
                async () => (await first.Services.GetRequiredService<IWorkflowCheckpointStore>()
                    .ListByRunAsync(TenantOf(first), runId)).Count > 0,
                "the first super-step's checkpoint");
        }

        // The first host was disposed: IHost.StopAsync ran, and its worker stopped the run mid-step.
        await using var second = await StartOnDatabaseAsync(probe, database);

        (await RunAsync(second, runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled, "a graceful shutdown closes the run it stops");

        var job = await WaitForJobAsync(second, runId);

        job.Status.ShouldBe(JobStatus.Completed, job.ErrorMessage);
        job.Attempt.ShouldBe(2);

        var continuation = (await WorkflowRunsOfAsync(second)).Single(run => run.ContinuedFromRunId == runId);

        continuation.Status.ShouldBe(RunStatus.Completed, continuation.Error?.Message);
        probe.FirstCalls.ShouldBe(1, "the finished first step must not run again");
        probe.SecondCalls.ShouldBe(2);
    }

    /// <summary>
    /// With recovery off the job keeps the attempt limit a queued agent run gets: the flag is the only thing that changes
    /// the queue's behavior.
    /// </summary>
    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 1)]
    public async Task The_jobs_attempt_limit_follows_the_recovery_setting(bool resumeInterruptedRuns, int expectedAttempts)
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, resumeInterruptedRuns: resumeInterruptedRuns, maxResumeAttempts: 1, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });

        (await JobAsync(host, queued.RunId)).ShouldNotBeNull().MaxAttempts.ShouldBe(expectedAttempts);
    }

    private static Task<TraconTestHost> StartOnDatabaseAsync(RecoveryProbe probe, TempSqliteDatabase database)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.UseSqlite(database.ConnectionString);
                Register(builder, probe, resumeInterruptedRuns: true, maxResumeAttempts: 1);
            },
            configureServices: static services => services.Configure<TraconSchedulingOptions>(static options =>
            {
                options.PollInterval = TimeSpan.FromMilliseconds(50);
                options.LeaseDuration = TimeSpan.FromSeconds(2);
            }));
}
