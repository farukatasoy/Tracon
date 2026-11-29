using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tracon.PostgreSql.IntegrationTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>
/// A code workflow whose node runs a catalog agent with the workflow's run as the parent, and opens a step that runs another:
/// on PostgreSQL both agent runs carry the workflow as their root, and the workflow's tree totals, which the SQL store adds up
/// by the root column, hold both.
/// </summary>
/// <remarks>
/// The recorder wrote such an agent run with no root and a depth of 0, so the root query never found it. The in-memory store
/// adds the tree up in code; this proves the database's own query sees the rows the recorder now writes.
/// </remarks>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class WorkflowChildRunTreeTests(PostgresSchemaFixture schema) : IClassFixture<PostgresSchemaFixture>
{
    private const string Flow = "code-node-flow";
    private const string Writer = "writer";
    private const string Provider = "tree-provider";
    private const string Model = "tree-model";

    [Fact]
    public async Task The_workflows_tree_totals_hold_an_agent_its_node_ran_and_an_agent_a_step_below_it_ran()
    {
        await schema.ResetAsync();

        var services = new ServiceCollection();

        // The workflow options read the host's configuration, as a real host has one.
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddTracon()
            .UsePostgreSql(options =>
            {
                options.ConnectionString = schema.Context.Options.ConnectionString;
                options.SchemaName = schema.Context.SchemaName;
                options.AutoApplyMigrations = false;
            })
            .AddModelProvider(new FakeModelProvider(Provider)
                .WithModel(new ModelDescriptor { Name = Model, InputCostPerMillionTokens = 1_000m, OutputCostPerMillionTokens = 2_000m })
                .RespondsWith("direct", inputTokens: 20, outputTokens: 10)
                .RespondsWith("in a step", inputTokens: 40, outputTokens: 20))
            .AddAgent(new AgentDefinition
            {
                Name = Writer,
                Instructions = "Write.",
                Model = new ModelBinding { Provider = Provider, Model = Model },
                Origin = AgentDefinitionOrigin.Code,
            })
            .UseWorkflows()
            .AddWorkflow(Flow, static provider =>
            {
                var node = new FunctionExecutor<List<ChatMessage>, string>(
                    "draft",
                    async (_, _, token) =>
                    {
                        var catalog = provider.GetRequiredService<IAgentCatalog>();
                        var workflowRunId = TraconRunContext.CurrentRunId;
                        var writer = await catalog.ResolveAsync(Writer, cancellationToken: token).ConfigureAwait(false);

                        var direct = await writer!.RunAsync(
                            "Write.",
                            options: new TraconRunOptions { ParentRunId = workflowRunId },
                            cancellationToken: token).ConfigureAwait(false);

                        var stepped = await provider.GetRequiredService<ITraconStepRunner>().RunAsync(
                            new TraconStepOptions { Name = "polish", ParentRunId = workflowRunId },
                            async stepToken => (await writer.RunAsync(
                                "Polish.",
                                options: new TraconRunOptions { ParentRunId = TraconRunContext.CurrentRunId },
                                cancellationToken: stepToken).ConfigureAwait(false)).Text,
                            token).ConfigureAwait(false);

                        return $"{direct.Text} / {stepped}";
                    }).BindExecutor();

                return new WorkflowBuilder(node).WithOutputFrom(node).WithName(Flow).Build();
            });

        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IWorkflowRunner>();
        Guid? workflowRunId = null;

        await foreach (var runEvent in runner.RunStreamingAsync(new WorkflowRunRequest { WorkflowName = Flow, Message = "Episode 12" }))
        {
            workflowRunId ??= runEvent.RunId;
        }

        var runs = provider.GetRequiredService<IRunStore>();
        var workflow = (await runs.GetRunAsync(workflowRunId!.Value)).ShouldNotBeNull();

        workflow.Status.ShouldBe(RunStatus.Completed, workflow.Error?.Message);

        var tree = await runs.QueryRunsAsync(new RunQuery { RootRunId = workflow.Id, OnlyRootRuns = false, Take = 50 });
        var agents = tree.Where(static run => run.Kind == RunKind.Agent).ToList();

        agents.Count.ShouldBe(2, "the agent the node ran and the one its step ran");
        agents.ShouldContain(static run => run.Depth == 1);
        agents.ShouldContain(static run => run.Depth == 2);
        tree.ShouldContain(static run => run.Kind == RunKind.Step && run.Depth == 1);

        workflow.TreeUsage.ShouldNotBeNull().TotalTokens.ShouldBe(90);
        workflow.TreeCost.ShouldNotBeNull().Total().ShouldBe(0.12m, "(60 x 1000 + 30 x 2000) per million");
    }
}
