using Microsoft.Extensions.DependencyInjection;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// Writes the root workflow runs that anchor a workflow's session straight into the host's run store, as a workflow that ran
/// earlier would have left them.
/// </summary>
/// <remarks>
/// A workflow's session has no session record; its root workflow runs are what own it. A test that needs a run in a given
/// state (waiting for input, owned by another user, in another tenant) writes the row here instead of driving a workflow to
/// that state.
/// </remarks>
internal static class WorkflowSessionSeed
{
    /// <summary>Writes one root workflow run of a session.</summary>
    /// <param name="host">The host.</param>
    /// <param name="sessionId">The workflow's session id.</param>
    /// <param name="status">The run's status; a run that ended gets a completion time.</param>
    /// <param name="userId">The user the run belongs to, or <see langword="null"/> for none.</param>
    /// <param name="tenantId">The tenant; the host's default tenant when <see langword="null"/>.</param>
    /// <param name="startedAt">When the run started; now when <see langword="null"/>.</param>
    /// <returns>The run's id.</returns>
    public static async Task<Guid> RunAsync(
        TraconTestHost host,
        string sessionId,
        RunStatus status = RunStatus.Completed,
        string? userId = null,
        string? tenantId = null,
        DateTimeOffset? startedAt = null)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();
        var runId = Guid.NewGuid();
        var started = startedAt ?? DateTimeOffset.UtcNow;
        var ends = status is not (RunStatus.Running or RunStatus.Queued or RunStatus.AwaitingApproval);

        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "seeded-flow",
            Kind = RunKind.Workflow,
            WorkflowName = "seeded-flow",
            StartedAt = started,
            Status = ends ? RunStatus.Running : status,
            TenantId = tenantId ?? host.Services.GetRequiredService<ITenantContext>().TenantId,
            UserId = userId,
            SessionId = sessionId,
        });

        // 🚨 A run waiting for input has a completion time too: a test of a live run in that state has to carry one, or
        // it cannot tell a gate that reads the status from one that reads the completion time.
        if (ends)
        {
            await runs.CompleteRunAsync(new RunCompletion { RunId = runId, Status = status, CompletedAt = started.AddSeconds(1) });
        }

        return runId;
    }
}
