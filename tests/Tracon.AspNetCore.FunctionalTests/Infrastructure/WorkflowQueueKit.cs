using Microsoft.Extensions.DependencyInjection;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.QueuedWorkflowHarness;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// What the tests of <see cref="IWorkflowRunQueue"/> share: they call the service from the host's own service provider, the
/// way a domain event handler does, and read the outcome from the stores. None of them sends an HTTP request.
/// </summary>
internal static class WorkflowQueueKit
{
    /// <summary>Saves <see cref="QueuedWorkflowHarness.Recoverable"/> for the host's default tenant, straight into the store.</summary>
    /// <param name="host">The host.</param>
    /// <param name="tenant">The tenant; the host's default when <see langword="null"/>.</param>
    /// <returns>A task that completes when the definition is saved.</returns>
    public static async Task SaveRecoverableInStoreAsync(TraconTestHost host, string? tenant = null)
        => await host.Services.GetRequiredService<IWorkflowDefinitionStore>()
            .SaveAsync(tenant ?? TenantOf(host), RecoverableDefinition().ToDefinition(Recoverable));

    /// <summary>Calls the queue from a new scope, as host code does, under an ambient tenant when one is named.</summary>
    /// <typeparam name="T">What the call returns.</typeparam>
    /// <param name="host">The host.</param>
    /// <param name="call">The call.</param>
    /// <param name="tenant">The tenant to open an ambient scope for; none when <see langword="null"/>.</param>
    /// <returns>What the call returned.</returns>
    public static async Task<T> WithQueueAsync<T>(TraconTestHost host, Func<IWorkflowRunQueue, Task<T>> call, string? tenant = null)
    {
        await using var scope = host.Services.CreateAsyncScope();

        // Opened in this method's own body, around the awaited call, like a host does around its handler.
        using var ambient = tenant is null ? null : AmbientTenantScope.Begin(tenant);

        return await call(scope.ServiceProvider.GetRequiredService<IWorkflowRunQueue>());
    }

    /// <summary>Queues a run from host code.</summary>
    /// <param name="host">The host.</param>
    /// <param name="request">The run.</param>
    /// <param name="tenant">The tenant to open an ambient scope for; none when <see langword="null"/>.</param>
    /// <returns>The queued run.</returns>
    public static Task<WorkflowQueuedRun> EnqueueRunAsync(TraconTestHost host, WorkflowEnqueueRunRequest request, string? tenant = null)
        => WithQueueAsync(host, async queue => await queue.EnqueueRunAsync(request), tenant);

    /// <summary>Reads a run straight from the store.</summary>
    /// <param name="host">The host.</param>
    /// <param name="runId">The run.</param>
    /// <param name="tenant">The tenant to read under; the host's default when <see langword="null"/>.</param>
    /// <returns>The run; <see langword="null"/> when it does not exist for the tenant.</returns>
    public static async Task<RunRecord?> RunAsync(TraconTestHost host, Guid runId, string? tenant = null)
    {
        using var ambient = tenant is null ? null : AmbientTenantScope.Begin(tenant);

        return await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId);
    }

    /// <summary>Waits until a run reaches a status, reading the store and not the HTTP API.</summary>
    /// <param name="host">The host.</param>
    /// <param name="runId">The run.</param>
    /// <param name="status">The status to wait for.</param>
    /// <param name="tenant">The tenant to read under; the host's default when <see langword="null"/>.</param>
    /// <returns>The run as it reached the status.</returns>
    public static async Task<RunRecord> WaitForStatusAsync(TraconTestHost host, Guid runId, RunStatus status, string? tenant = null)
        => (await WaitUntil.ValueAsync(
            async () => await RunAsync(host, runId, tenant),
            run => run is not null && run.Status == status,
            $"run {runId} to reach {status}"))!;

    /// <summary>Reads the job of a queued run.</summary>
    /// <param name="host">The host.</param>
    /// <param name="runId">The run; its job carries the same id.</param>
    /// <param name="tenant">The job's tenant; the host's default when <see langword="null"/>.</param>
    /// <returns>The job; <see langword="null"/> when none exists.</returns>
    public static async Task<JobRecord?> JobAsync(TraconTestHost host, Guid runId, string? tenant = null)
        => await host.Services.GetRequiredService<IJobStore>().GetAsync(tenant ?? TenantOf(host), runId);

    /// <summary>Every job of one tenant, whatever its handler.</summary>
    /// <param name="host">The host.</param>
    /// <param name="tenant">The tenant; the host's default when <see langword="null"/>.</param>
    /// <returns>The jobs.</returns>
    public static async Task<IReadOnlyList<JobRecord>> JobsOfAsync(TraconTestHost host, string? tenant = null)
        => await host.Services.GetRequiredService<IJobStore>().QueryAsync(new JobQuery { TenantId = tenant ?? TenantOf(host), Take = 200 });

    /// <summary>Every workflow run of one tenant, oldest first.</summary>
    /// <param name="host">The host.</param>
    /// <param name="tenant">The tenant; the host's default when <see langword="null"/>.</param>
    /// <returns>The runs.</returns>
    public static async Task<IReadOnlyList<RunRecord>> WorkflowRunsOfAsync(TraconTestHost host, string? tenant = null)
        => [.. (await host.Services.GetRequiredService<IRunStore>()
                .QueryRunsAsync(new RunQuery { TenantId = tenant ?? TenantOf(host), Kind = RunKind.Workflow, OnlyRootRuns = false, Take = 200 }))
            .OrderBy(static run => run.StartedAt)];
}
