using System.Net;
using System.Net.Http.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.VectorData;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.ToolApprovalWorkflowHost;
// Same rationale as AgentExtensionRunTests.cs: the package's Tracon.Testing.TraconTestHost and
// this project's own TraconTestHost share a name.
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

// MAAI001: AgentFileStore is marked "evaluation purposes only" - the same rationale as AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The session workspace of a workflow's agent step: the step keeps files under its workflow's session, a write waits for a
/// person's approval like it does in an agent session, and nothing is kept unless the workflow's root run row is written.
/// </summary>
/// <remarks>
/// The root run row is what anchors the session: session delete and the workflow session retention target find the files
/// through it. A file kept without it could never be deleted, so a step whose root run has no row keeps nothing.
/// </remarks>
public sealed class WorkflowSessionWorkspaceTests
{
    private const string ProviderName = "workflow-files-model";
    private const string Agent = "drafter";
    private const string Workflow = "drafting-chain";
    private const string Collection = "workflow_files_memory";

    [Fact]
    public async Task A_write_in_a_workflow_step_waits_for_approval_and_the_answer_applies_it()
    {
        var provider = new FakeModelProvider(ProviderName)
            .CallsTool("file_access_write", new { fileName = "notes.md", content = "- first" })
            .RespondsWith("Saved.")
            .EchoesUserMessage();

        await using var host = await StartAsync(provider);
        var store = host.Services.GetRequiredService<AgentFileStore>();
        var path = SessionWorkspacePaths.AgentRoot(TenantId(host), "wf-files", Agent) + "/notes.md";

        using var started = await RunWorkflowAsync(host, "wf-files");
        var waiting = await ReadWaitingAsync(host, await ReadRunIdAsync(started));

        waiting.Run.Status.ShouldBe(RunStatus.AwaitingInput, waiting.Run.Error?.Message);
        waiting.Form.ShouldBe("ToolApproval");
        waiting.Prompt.ShouldContain("file_access_write", Case.Sensitive);
        (await store.ReadAsync(path)).ShouldBeNull("the write has not run: it waits for a person");

        using var answer = await RespondAsync(host, waiting, new { approved = true });
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());

        var resumed = (await ReadWaitingAsync(host, await ReadRunIdAsync(answer))).Run;

        resumed.Status.ShouldBe(RunStatus.Completed, resumed.Error?.Message);
        (await store.ReadAsync(path)).ShouldBe("- first");
    }

    [Fact]
    public async Task A_workflow_step_that_writes_leaves_no_session_record()
    {
        var provider = new FakeModelProvider(ProviderName)
            .CallsTool("file_access_write", new { fileName = "notes.md", content = "- first" })
            .RespondsWith("Saved.")
            .EchoesUserMessage();

        await using var host = await StartAsync(provider);

        using var started = await RunWorkflowAsync(host, "wf-files");
        var waiting = await ReadWaitingAsync(host, await ReadRunIdAsync(started));

        using var answer = await RespondAsync(host, waiting, new { approved = true });
        (await ReadWaitingAsync(host, await ReadRunIdAsync(answer))).Run.Status.ShouldBe(RunStatus.Completed);

        // 🚨 The rejected alternative: a session record for the workflow's id would carry a single agent's name and owner for
        // a session every step of every run shares.
        var sessions = host.Services.GetRequiredService<ISessionStore>();
        (await sessions.GetAsync("wf-files")).ShouldBeNull();
        (await sessions.QueryAsync(new SessionQuery())).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_step_writes_nothing_when_the_workflow_run_has_no_row()
    {
        var provider = new FakeModelProvider(ProviderName).EchoesUserMessage();
        var vectors = new InMemoryVectorStore();

        await using var host = await StartAsync(
            provider,
            memory: true,
            configureServices: services =>
            {
                services.AddSingleton<VectorStore>(vectors);
                services.AddSingleton<IRunAttributionContext>(new FixedAttribution("ada"));

                // The workflow's root run row cannot be written; the step's own row can.
                services.Replace(ServiceDescriptor.Singleton<IRunStore>(static provider => new RootWorkflowRowFailingRunStore(
                    new InMemoryRunStore(
                        provider.GetRequiredService<IRunScoreStore>(),
                        provider.GetRequiredService<ITenantContext>(),
                        provider.GetService<TimeProvider>()))));
            });

        using (var response = await RunWorkflowAsync(host, "wf-unanchored"))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            _ = await response.Content.ReadAsStringAsync();
        }

        // The run went on (recording never breaks a run) and the step saw the message, but kept nothing: no root run row
        // anchors the session, so nothing could ever delete what it kept. Memory is the witness; the workspace asks the same
        // question of the run scope (unit tested in SessionWorkspaceFileStoreTests).
        provider.Requests.ShouldNotBeEmpty();
        vectors.Records(Collection).ShouldBeEmpty();

        vectors.Dispose();
    }

    private static Task<HttpResponseMessage> RunWorkflowAsync(TraconTestHost host, string sessionId)
        => host.Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/workflows/{Workflow}/run", UriKind.Relative))
            {
                Content = JsonContent.Create(new WorkflowRunHttpRequest { Message = "Draft the notes.", SessionId = sessionId }),
            },
            HttpCompletionOption.ResponseHeadersRead);

    private static async Task<TraconTestHost> StartAsync(
        FakeModelProvider provider,
        bool memory = false,
        Action<IServiceCollection>? configureServices = null)
    {
        var host = await TraconTestHost.StartAsync(
            builder =>
            {
                if (memory)
                {
                    builder.UseConversationMemory(static options =>
                    {
                        options.CollectionName = Collection;
                        options.VectorDimensions = 8;
                    });
                }

                builder.AddModelProvider(provider);
                builder.AddAgent(new AgentDefinition
                {
                    Name = Agent,
                    Instructions = "Work with files.",
                    Model = new ModelBinding { Provider = ProviderName, Model = "files-1" },
                    Workspace = new WorkspaceSettings { Enabled = true, DisableReadApproval = true },
                    Memory = memory ? new MemorySettings { EnableConversationMemory = true } : null,
                    Origin = AgentDefinitionOrigin.Code,
                });
                builder.UseWorkflows();
                builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
            },
            configureServices: configureServices);

        await SaveAsync(host, Workflow, WorkflowKind.Sequential, [Agent]);

        return host;
    }

    private sealed class FixedAttribution(string userId) : IRunAttributionContext
    {
        public string? UserId => userId;

        public IReadOnlyDictionary<string, string>? Labels => null;
    }

    /// <summary>A run store that fails to write the row of a root workflow run and forwards everything else.</summary>
    private sealed class RootWorkflowRowFailingRunStore(IRunStore inner) : IRunStore
    {
        public ValueTask<RunRecord> StartRunAsync(RunStartInfo info, CancellationToken cancellationToken = default)
            => info is { Kind: RunKind.Workflow, ParentRunId: null }
                ? throw new InvalidOperationException("The run store is down.")
                : inner.StartRunAsync(info, cancellationToken);

        public ValueTask AppendEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default) => inner.AppendEventAsync(runEvent, cancellationToken);

        public ValueTask AppendEventsAsync(IReadOnlyList<RunEvent> events, CancellationToken cancellationToken = default) => inner.AppendEventsAsync(events, cancellationToken);

        public ValueTask<bool> CompleteRunAsync(RunCompletion completion, CancellationToken cancellationToken = default) => inner.CompleteRunAsync(completion, cancellationToken);

        public ValueTask<long?> GetLastEventSequenceAsync(Guid runId, CancellationToken cancellationToken = default) => inner.GetLastEventSequenceAsync(runId, cancellationToken);

        public ValueTask<RunRecord?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default) => inner.GetRunAsync(runId, cancellationToken);

        public ValueTask<IReadOnlyList<RunRecord>> QueryRunsAsync(RunQuery query, CancellationToken cancellationToken = default) => inner.QueryRunsAsync(query, cancellationToken);

        public ValueTask<IReadOnlyList<RunRecord>> ListLatestByLabelAsync(LatestRunQuery query, CancellationToken cancellationToken = default) => inner.ListLatestByLabelAsync(query, cancellationToken);

        public ValueTask<RunStatistics> GetStatisticsAsync(RunStatisticsQuery query, CancellationToken cancellationToken = default) => inner.GetStatisticsAsync(query, cancellationToken);

        public IAsyncEnumerable<RunEvent> ReadEventsAsync(Guid runId, long fromSequence = 0, CancellationToken cancellationToken = default) => inner.ReadEventsAsync(runId, fromSequence, cancellationToken);

        public ValueTask RecordToolInvocationAsync(ToolInvocationRecord invocation, CancellationToken cancellationToken = default) => inner.RecordToolInvocationAsync(invocation, cancellationToken);

        public ValueTask<bool> CompleteLateToolInvocationAsync(LateToolCompletion completion, CancellationToken cancellationToken = default) => inner.CompleteLateToolInvocationAsync(completion, cancellationToken);

        public ValueTask<IReadOnlyList<ToolInvocationRecord>> ListToolInvocationsAsync(Guid runId, CancellationToken cancellationToken = default) => inner.ListToolInvocationsAsync(runId, cancellationToken);

        public ValueTask RecordNonTokenUsageAsync(NonTokenUsageRecord record, CancellationToken cancellationToken = default) => inner.RecordNonTokenUsageAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<NonTokenUsageRecord>> ListNonTokenUsageAsync(Guid runId, CancellationToken cancellationToken = default) => inner.ListNonTokenUsageAsync(runId, cancellationToken);

        public ValueTask<IReadOnlyList<ToolUsage>> GetToolUsageAsync(ToolUsageQuery query, CancellationToken cancellationToken = default) => inner.GetToolUsageAsync(query, cancellationToken);

        public ValueTask<IReadOnlyList<ExperimentVariantResult>> GetExperimentResultsAsync(ExperimentResultsQuery query, CancellationToken cancellationToken = default) => inner.GetExperimentResultsAsync(query, cancellationToken);

        public ValueTask<IReadOnlyList<TimeSeriesPoint>> GetTimeSeriesAsync(RunTimeSeriesQuery query, CancellationToken cancellationToken = default) => inner.GetTimeSeriesAsync(query, cancellationToken);

        public ValueTask UpdateRunCostAsync(Guid runId, RunCost? cost, string? tenantId, CancellationToken cancellationToken = default) => inner.UpdateRunCostAsync(runId, cost, tenantId, cancellationToken);

        public ValueTask<IReadOnlyList<RunCancellationRequest>> TouchHeartbeatAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default) => inner.TouchHeartbeatAsync(runIds, cancellationToken);

        public ValueTask<bool> RequestCancellationAsync(Guid runId, string tenantId, DateTimeOffset at, CancellationToken cancellationToken = default)
            => inner.RequestCancellationAsync(runId, tenantId, at, cancellationToken);

        public ValueTask<IReadOnlyList<RunRecord>> ClaimOrphanedRunsAsync(TimeSpan staleAfter, int max, CancellationToken cancellationToken = default) => inner.ClaimOrphanedRunsAsync(staleAfter, max, cancellationToken);
    }
}
#pragma warning restore MAAI001
