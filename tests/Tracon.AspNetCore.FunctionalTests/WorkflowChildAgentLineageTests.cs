using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A workflow node written in code (a plain <see cref="FunctionExecutor{TInput, TOutput}"/>) that runs a catalog agent
/// itself, with the workflow's run as the parent: the agent's run is a child of the workflow in the store, in the tree
/// totals the run endpoint returns, on the quota counter and under the workflow's cancel.
/// </summary>
/// <remarks>
/// <para>
/// Before, the run recorder joined only a step's scope. The workflow's own scope was not one, so every agent run a custom
/// executor started was recorded as a root (depth 0, no root id): the workflow's <c>treeUsage</c> and <c>treeCost</c>
/// were empty, the counter counted one run per agent call on top of the workflow, and cancelling the workflow did not
/// cancel the agent.
/// </para>
/// <para>
/// The executor reads the workflow's run id from the ambient run scope, as consumer code does. The cancel case passes no
/// token to the agent on purpose: the only way the cancel can reach it is the tree the run recorder registered it in.
/// </para>
/// </remarks>
public sealed class WorkflowChildAgentLineageTests
{
    private const string Writer = AgentStepHost.Agent;
    private const string Wait = "wait_for_cancel";

    [Fact]
    public async Task An_agent_a_code_node_runs_with_the_workflow_as_its_parent_is_in_the_workflows_tree_and_counter()
    {
        await using var host = await StartAsync(
            AgentStepHost.PricedProvider().RespondsWith("draft", inputTokens: 20, outputTokens: 10),
            static (catalog, parent, token) => RunWriterAsync(catalog, new TraconRunOptions { ParentRunId = parent }, token));

        var workflow = await AgentStepHost.RunAsync(host, Flow);

        workflow.Status.ShouldBe(RunStatus.Completed, workflow.Error?.Message);

        var child = (await AgentStepHost.StepRowsAsync(host, workflow.Id)).ShouldHaveSingleItem();

        child.RootRunId.ShouldBe(workflow.Id);
        child.Depth.ShouldBe(1);

        // What a consumer reads: the run endpoint.
        var body = await host.Client.GetFromJsonAsync<JsonElement>(new Uri($"/tracon/api/runs/{workflow.Id}", UriKind.Relative));

        body.GetProperty("treeUsage").GetProperty("totalTokens").GetInt64().ShouldBe(30);
        body.GetProperty("treeCost").GetProperty("outputCost").GetDecimal().ShouldBe(0.02m);
        body.GetProperty("treeCost").GetProperty("inputCost").GetDecimal().ShouldBe(0.02m);

        var tree = await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(
            new RunQuery { RootRunId = workflow.Id, OnlyRootRuns = false });

        tree.ShouldContain(run => run.Id == child.Id);

        var counters = await CountersAsync(host);

        counters.Single(static counter => string.Equals(counter.AgentName, Flow, StringComparison.Ordinal)).Runs
            .ShouldBe(1, "the workflow is the only run of the tree on the counter");
        counters.Single(static counter => string.Equals(counter.AgentName, Flow, StringComparison.Ordinal)).Tokens.ShouldBe(30);
        counters.ShouldNotContain(static counter => string.Equals(counter.AgentName, Writer, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_agents_a_node_runs_at_once_share_the_workflows_root_budget_and_counter()
    {
        AgentRunBudget? workflowBudget = null;

        await using var host = await StartAsync(
            AgentStepHost.PricedProvider()
                .RespondsWith("first", inputTokens: 20, outputTokens: 10)
                .RespondsWith("second", inputTokens: 40, outputTokens: 20),
            async (catalog, parent, token) =>
            {
                workflowBudget = TraconRunContext.Current?.Budget;

                var answers = await Task.WhenAll(
                    RunWriterAsync(catalog, new TraconRunOptions { ParentRunId = parent }, token),
                    RunWriterAsync(catalog, new TraconRunOptions { ParentRunId = parent }, token)).ConfigureAwait(false);

                return string.Join(" ", answers);
            });

        var workflow = await AgentStepHost.RunAsync(host, Flow);

        workflow.Status.ShouldBe(RunStatus.Completed, workflow.Error?.Message);

        var children = await AgentStepHost.StepRowsAsync(host, workflow.Id);

        children.Count.ShouldBe(2);
        children.ShouldAllBe(child => child.RootRunId == workflow.Id && child.Depth == 1);
        workflowBudget.ShouldNotBeNull().ConsumedTokens.ShouldBe(90, "both children spent against the workflow's one ceiling");

        var read = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(workflow.Id)).ShouldNotBeNull();

        read.TreeUsage.ShouldNotBeNull().TotalTokens.ShouldBe(90);

        var counter = (await CountersAsync(host)).Single(static counter => string.Equals(counter.AgentName, Flow, StringComparison.Ordinal));

        counter.Runs.ShouldBe(1);
        counter.Tokens.ShouldBe(90);
    }

    [Fact]
    public async Task An_agent_a_node_runs_with_no_parent_is_still_a_tree_of_its_own()
    {
        await using var host = await StartAsync(
            AgentStepHost.PricedProvider().RespondsWith("alone", inputTokens: 20, outputTokens: 10),
            static (catalog, _, token) => RunWriterAsync(catalog, options: null, token));

        var workflow = await AgentStepHost.RunAsync(host, Flow);

        workflow.Status.ShouldBe(RunStatus.Completed, workflow.Error?.Message);
        (await AgentStepHost.StepRowsAsync(host, workflow.Id)).ShouldBeEmpty();

        var alone = (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery { AgentName = Writer }))
            .ShouldHaveSingleItem();

        alone.Depth.ShouldBe(0);
        alone.RootRunId.ShouldBeNull();
        (await CountersAsync(host)).Single(static counter => string.Equals(counter.AgentName, Writer, StringComparison.Ordinal)).Runs.ShouldBe(1);
    }

    [Fact]
    public async Task Cancelling_the_workflow_cancels_the_agent_its_node_runs_with_the_workflow_as_the_parent()
    {
        var toolStarted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = await StartAsync(
            AgentStepHost.PricedProvider().CallsTool(Wait).EchoesLastToolResult(),
            static (catalog, parent, _) => RunWriterAsync(catalog, new TraconRunOptions { ParentRunId = parent }, CancellationToken.None),
            agent: AgentStepHost.WriterAgent(format: null, Wait),
            configure: builder => builder.AddTool(AIFunctionFactory.Create(
                async (CancellationToken token) =>
                {
                    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                    await using (token.Register(() => stopped.TrySetResult()))
                    {
                        toolStarted.TrySetResult(TraconRunContext.Current!.RootRunId);
                        await stopped.Task.ConfigureAwait(false);
                    }

                    toolCanceled.TrySetResult();
                    token.ThrowIfCancellationRequested();

                    return "never";
                },
                Wait)));

        var running = AgentStepHost.RunAsync(host, Flow);
        var workflowId = await toolStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        using var cancel = await host.Client.PostAsync(new Uri($"/tracon/api/runs/{workflowId}/cancel", UriKind.Relative), content: null);

        cancel.StatusCode.ShouldBeOneOf(HttpStatusCode.OK, HttpStatusCode.Accepted, HttpStatusCode.NoContent);
        await toolCanceled.Task.WaitAsync(TestContext.Current.CancellationToken);

        var workflow = await running;

        workflow.Id.ShouldBe(workflowId);

        var child = (await AgentStepHost.StepRowsAsync(host, workflowId)).ShouldHaveSingleItem();

        (await host.WaitForTerminalRunAsync(child.Id)).Status.ShouldBe(RunStatus.Canceled);
    }

    [Fact]
    public async Task The_spans_of_an_agent_a_node_runs_below_the_workflow_are_in_the_workflows_trace_and_not_a_trace_of_its_own()
    {
        // The run that opened the trace buffer closes it. A child that closed it too, and finished first, would take the
        // spans of the whole tree and leave the workflow's trace empty.
        var traces = new RecordingTraceStore();

        await using var host = await StartAsync(
            AgentStepHost.PricedProvider().RespondsWith("draft", inputTokens: 20, outputTokens: 10),
            static (catalog, parent, token) => RunWriterAsync(catalog, new TraconRunOptions { ParentRunId = parent }, token),
            configureServices: RecordTraces(traces));

        var workflow = await AgentStepHost.RunAsync(host, Flow);
        var child = (await AgentStepHost.StepRowsAsync(host, workflow.Id)).ShouldHaveSingleItem();

        traces.Batches.ShouldNotContain(batch => batch.RunId == child.Id, "the child does not own the workflow's trace");

        var batch = traces.Batches.Where(batch => batch.RunId == workflow.Id).ShouldHaveSingleItem();
        var childRunId = child.Id.ToString();

        batch.Spans
            .Where(static span => string.Equals(span.Name, TraconDiagnostics.RunActivityName, StringComparison.Ordinal))
            .Select(static span => span.Attributes.GetValueOrDefault(TraconDiagnostics.Tags.RunId))
            .ShouldContain(runId => string.Equals(runId, childRunId, StringComparison.OrdinalIgnoreCase), "the child's run span is in the workflow's trace");
    }

    [Fact]
    public async Task An_agent_run_below_a_parent_named_outside_any_run_keeps_a_trace_of_its_own()
    {
        // Outside the parent's scope the child's spans are not in the parent's buffer; a child that opened none would
        // lose them.
        var traces = new RecordingTraceStore();

        await using var host = await StartAsync(
            AgentStepHost.PricedProvider().RespondsWith("draft", inputTokens: 20, outputTokens: 10),
            static (_, _, _) => Task.FromResult(string.Empty),
            configureServices: RecordTraces(traces));

        var parentId = Guid.CreateVersion7();
        var childId = Guid.CreateVersion7();

        await host.Services.GetRequiredService<IRunStore>().StartRunAsync(new RunStartInfo
        {
            RunId = parentId,
            AgentName = "elsewhere",
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = host.Services.GetRequiredService<ITenantContext>().TenantId,
        });

        await RunWriterAsync(
            host.Services.GetRequiredService<IAgentCatalog>(),
            new TraconRunOptions { RunId = childId, ParentRunId = parentId },
            TestContext.Current.CancellationToken);

        var child = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(childId)).ShouldNotBeNull();

        child.Depth.ShouldBe(1);
        traces.Batches.ShouldContain(batch => batch.RunId == childId);
    }

    private const string Flow = "code-node-flow";

    private static async Task<string> RunWriterAsync(
        IAgentCatalog catalog,
        TraconRunOptions? options,
        CancellationToken token)
    {
        var agent = await catalog.ResolveAsync(Writer, cancellationToken: token).ConfigureAwait(false);
        var response = await agent!.RunAsync(
                [new ChatMessage(ChatRole.User, "Write the draft.")],
                options: options,
                cancellationToken: token)
            .ConfigureAwait(false);

        return response.Text;
    }

    private static async Task<IReadOnlyList<QuotaUsageRecord>> CountersAsync(TraconTestHost host)
        => await host.Services.GetRequiredService<IQuotaStore>().GetUsageAsync(
            new QuotaUsageQuery { TenantId = host.Services.GetRequiredService<ITenantContext>().TenantId, Period = QuotaPeriod.Daily });

    private static Task<TraconTestHost> StartAsync(
        FakeModelProvider provider,
        Func<IAgentCatalog, Guid?, CancellationToken, Task<string>> node,
        AgentDefinition? agent = null,
        Action<ITraconBuilder>? configure = null,
        Action<IServiceCollection>? configureServices = null)
        => AgentStepHost.StartAsync(
            provider,
            agent,
            builder =>
            {
                builder.AddWorkflow(
                    Flow,
                    services =>
                    {
                        var draft = new FunctionExecutor<List<ChatMessage>, string>(
                            "draft",
                            async (_, _, token) => await node(
                                services.GetRequiredService<IAgentCatalog>(),
                                TraconRunContext.CurrentRunId,
                                token).ConfigureAwait(false)).BindExecutor();

                        return new WorkflowBuilder(draft).WithOutputFrom(draft).WithName(Flow).Build();
                    });

                configure?.Invoke(builder);
            },
            configureServices);

    private static Action<IServiceCollection> RecordTraces(RecordingTraceStore store)
        => services =>
        {
            services.AddSingleton<ITraceStore>(store);
            services.Configure<TraconOptions>(static options => options.Observability.SuccessSampleRatio = 1);
        };
}
