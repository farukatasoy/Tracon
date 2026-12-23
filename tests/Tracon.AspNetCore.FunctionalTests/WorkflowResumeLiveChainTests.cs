using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An operator's resume does not join work that is still in progress: a run that is Running or Queued, or a closed run
/// whose chain of continuations ends in one, answers <c>409</c> and opens no run.
/// </summary>
/// <remarks>
/// A queued run that an interruption stopped is continued by its job: the recovery closes the interrupted run and opens a
/// continuation. A resume the operator starts from the interrupted run in the same minutes was taken for the newest link of
/// that chain, which recovery then closed as interrupted while it ran and counted against the attempts the chain has left.
/// The rule is the documented one ("resume a run after its job has ended"), held by the endpoint.
/// </remarks>
public sealed class WorkflowResumeLiveChainTests
{
    private const string Workflow = "approval-flow";

    [Theory]
    [InlineData(RunStatus.Running)]
    [InlineData(RunStatus.Queued)]
    public async Task A_run_that_is_still_in_progress_is_not_resumed(RunStatus status)
    {
        await using var host = await StartAsync();
        var inProgress = await SeedAsync(host, status);
        var rows = await CountRunsAsync(host);

        using var response = await ResumeAsync(host, inProgress);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).ShouldContain(inProgress.ToString(), Case.Insensitive);
        (await CountRunsAsync(host)).ShouldBe(rows, "a refused resume opens no run row");
    }

    [Fact]
    public async Task A_run_closed_as_interrupted_whose_continuation_is_still_running_is_not_resumed()
    {
        await using var host = await StartAsync();
        var interrupted = await SeedAsync(host, RunStatus.Failed);
        var continuation = await SeedAsync(host, RunStatus.Running, continuesFrom: interrupted);
        var rows = await CountRunsAsync(host);

        using var response = await ResumeAsync(host, interrupted);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).ShouldContain(continuation.ToString(), Case.Insensitive);
        (await CountRunsAsync(host)).ShouldBe(rows);
    }

    [Fact]
    public async Task An_older_continuation_that_still_runs_beside_a_newer_stopped_one_is_not_joined()
    {
        await using var host = await StartAsync();
        var interrupted = await SeedAsync(host, RunStatus.Failed);
        var running = await SeedAsync(host, RunStatus.Running, continuesFrom: interrupted);
        _ = await SeedAsync(host, RunStatus.Failed, continuesFrom: interrupted);

        using var response = await ResumeAsync(host, interrupted);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).ShouldContain(running.ToString(), Case.Insensitive);
    }

    [Theory]
    [InlineData(RunStatus.Failed)]
    [InlineData(RunStatus.Canceled)]
    [InlineData(RunStatus.Completed)]
    public async Task A_run_whose_chain_has_ended_passes_the_check_and_meets_the_ones_after_it(RunStatus last)
    {
        await using var host = await StartAsync();
        var interrupted = await SeedAsync(host, RunStatus.Failed);

        _ = await SeedAsync(host, last, continuesFrom: interrupted);

        using var response = await ResumeAsync(host, interrupted);

        // The seeded rows have no checkpoint: the next check says so. The point is that the answer is not the conflict.
        response.StatusCode.ShouldNotBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// A recovery continuation waits as a queued row with no job and no event: the job of the run its chain started from
    /// drives it. Resuming any interrupted link of that chain, the first one or one after it, would do its work twice.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_chain_whose_recovery_continuation_waits_for_the_first_runs_job_is_not_resumed(bool fromTheMiddle)
    {
        await using var host = await StartAsync();
        var first = await SeedAsync(host, RunStatus.Failed);
        var middle = await SeedAsync(host, RunStatus.Failed, continuesFrom: first);
        var waiting = await SeedAsync(host, RunStatus.Queued, continuesFrom: middle);

        await HoldJobAsync(host, first);

        var rows = await CountRunsAsync(host);

        using var response = await ResumeAsync(host, fromTheMiddle ? middle : first);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).ShouldContain(waiting.ToString(), Case.Insensitive);
        (await CountRunsAsync(host)).ShouldBe(rows);
    }

    /// <summary>A streamed resume waiting for a concurrency slot is queued with no job, but it has written its first event.</summary>
    [Fact]
    public async Task A_queued_continuation_that_has_written_an_event_is_not_resumed_past()
    {
        await using var host = await StartAsync();
        var interrupted = await SeedAsync(host, RunStatus.Failed);
        var waiting = await SeedAsync(host, RunStatus.Queued, continuesFrom: interrupted);

        await host.Services.GetRequiredService<IRunStore>().AppendEventAsync(new RunEvent
        {
            RunId = waiting,
            Sequence = 0,
            Type = RunEventType.RunStarted,
            Timestamp = DateTimeOffset.UtcNow,
        });

        using var response = await ResumeAsync(host, interrupted);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).ShouldContain(waiting.ToString(), Case.Insensitive);
    }

    /// <summary>A pending job under the run's id, due in the far future so that no worker takes it.</summary>
    private static async Task HoldJobAsync(TraconTestHost host, Guid runId)
    {
        var now = DateTimeOffset.UtcNow;

        await host.Services.GetRequiredService<IJobStore>().EnqueueAsync(
            new JobRecord
            {
                Id = runId,
                TenantId = "default",
                HandlerKey = JobHandlerKeys.WorkflowRun,
                TargetName = Workflow,
                Status = JobStatus.Pending,
                Payload = System.Text.Json.JsonSerializer.SerializeToElement(new { runId = runId.ToString(), operation = "run" }),
                ScheduledFor = now.AddDays(1),
                CreatedAt = now,
            },
            []);
    }

    private static Task<TraconTestHost> StartAsync()
        => TraconTestHost.StartAsync(static builder => builder.UseWorkflows());

    private static async Task<Guid> SeedAsync(TraconTestHost host, RunStatus status, Guid? continuesFrom = null)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();
        var runId = TraconId.NewId();

        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = Workflow,
            Kind = RunKind.Workflow,
            WorkflowName = Workflow,
            Status = status is RunStatus.Queued ? RunStatus.Queued : RunStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = "default",
            SessionId = "session-" + runId.ToString("N"),
            ContinuedFromRunId = continuesFrom,
        });

        if (status is not (RunStatus.Running or RunStatus.Queued))
        {
            await runs.CompleteRunAsync(new RunCompletion
            {
                RunId = runId,
                Status = status,
                CompletedAt = DateTimeOffset.UtcNow,
                TenantId = "default",
            });
        }

        return runId;
    }

    private static Task<HttpResponseMessage> ResumeAsync(TraconTestHost host, Guid runId)
        => host.Client.PostAsJsonAsync(
            $"/tracon/api/workflows/runs/{runId}/resume",
            new WorkflowResumeHttpRequest());

    private static async Task<int> CountRunsAsync(TraconTestHost host)
        => (await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { OnlyRootRuns = false, Take = 200 })).Count;
}
