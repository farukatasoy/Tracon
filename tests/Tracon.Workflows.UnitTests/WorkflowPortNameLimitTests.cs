using System.Globalization;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Tracon.Workflows.UnitTests.Fakes;

namespace Tracon.Workflows.UnitTests;

/// <summary>
/// A port name longer than every store holds fails the run when the graph is built, before a request is published, on
/// every store.
/// </summary>
/// <remarks>
/// <para>
/// The name of a port is stored with each request it publishes and is part of the request's id; SQL Server holds
/// <see cref="ExternalKeyWidth.MaxLength"/> characters. The name is the choice of the code that builds the graph, so a name
/// that is too long is a mistake there, refused where every graph is built: <c>WorkflowCatalog.CompileAsync</c>, for a
/// workflow in code and for a stored one.
/// </para>
/// <para>
/// The host of an agent opens its ports while it runs, and <c>ReflectPorts()</c> does not list them; their names are the
/// executor id and a suffix, and the executor id carries the agent's name. The first case pins that measurement: if the
/// framework starts to list them, the derived check is the one to revisit.
/// </para>
/// </remarks>
public sealed class WorkflowPortNameLimitTests
{
    private const string Flow = "port-flow";

    // Executor id = agent name + "_" + 32 hex digits; the longest port is the id + "_FunctionCall".
    private const int AgentPortOverhead = 33 + 13;

    [Fact]
    public void The_framework_lists_a_request_port_node_but_not_the_ports_an_agent_host_opens()
    {
        var agent = new EchoAgent("asker");
        var hosted = AgentWorkflowBuilder.BuildSequential("hosted", [agent]);

        hosted.ReflectPorts().ShouldBeEmpty();
        hosted.ReflectExecutors().Count(static pair => string.Equals(pair.Value.ExecutorType.Name, "AIAgentHostExecutor", StringComparison.Ordinal)).ShouldBe(1);

        PortWorkflow("approval-port").ReflectPorts().Keys.ShouldBe(["approval-port"]);
    }

    [Fact]
    public async Task A_request_port_name_of_the_limit_runs_and_waits_for_its_answer()
    {
        var (run, events) = await RunCodeWorkflowAsync(_ => PortWorkflow(Name(ExternalKeyWidth.MaxLength)));

        run.Status.ShouldBe(RunStatus.AwaitingInput);
        events.ShouldContain(static runEvent => runEvent.Type == RunEventType.WorkflowRequest);
    }

    [Fact]
    public async Task A_request_port_name_one_character_over_fails_the_run_before_any_request_and_names_both()
    {
        var port = Name(ExternalKeyWidth.MaxLength + 1);

        var (run, events) = await RunCodeWorkflowAsync(_ => PortWorkflow(port));

        run.Status.ShouldBe(RunStatus.Failed);
        events[^1].Type.ShouldBe(RunEventType.RunFailed);
        events.ShouldNotContain(static runEvent => runEvent.Type == RunEventType.WorkflowRequest);

        var message = run.Error.ShouldNotBeNull().Message;

        message.ShouldContain($"Workflow '{Flow}'", Case.Sensitive);
        message.ShouldContain(port, Case.Sensitive);
        message.ShouldContain(ExternalKeyWidth.MaxLength.ToString(CultureInfo.InvariantCulture), Case.Sensitive);
    }

    [Fact]
    public void The_ports_of_an_agent_host_are_held_to_the_limit_through_the_agents_name()
    {
        var fitting = AgentWorkflowBuilder.BuildSequential("hosted", [new EchoAgent(Name(ExternalKeyWidth.MaxLength - AgentPortOverhead))]);
        var tooLong = AgentWorkflowBuilder.BuildSequential("hosted", [new EchoAgent(Name(ExternalKeyWidth.MaxLength - AgentPortOverhead + 1))]);

        WorkflowPortNames.Check("hosted", fitting);

        var refusal = Should.Throw<TraconException>(() => WorkflowPortNames.Check("hosted", tooLong));

        refusal.Message.ShouldContain("Workflow 'hosted'", Case.Sensitive);
        refusal.Message.ShouldContain("_FunctionCall", Case.Sensitive);
        refusal.Message.ShouldContain(ExternalKeyWidth.MaxLength.ToString(CultureInfo.InvariantCulture), Case.Sensitive);
    }

    [Fact]
    public void The_agents_of_a_handoff_are_hosted_by_the_framework_executor_the_check_names()
    {
        var workflow = Handoff(new EchoAgent("first-agent"), new EchoAgent("second-agent"));

        // The check matches the agents of a handoff by this type name; the framework's own name, pinned here.
        workflow.ReflectExecutors().Count(static pair => string.Equals(pair.Value.ExecutorType.Name, "HandoffAgentExecutor", StringComparison.Ordinal)).ShouldBe(2);
        workflow.ReflectPorts().ShouldBeEmpty();
    }

    [Fact]
    public void The_ports_of_a_handoff_agent_are_held_to_the_limit_through_the_agents_name()
    {
        var fitting = Handoff(new EchoAgent("first-agent"), new EchoAgent(Name(ExternalKeyWidth.MaxLength - AgentPortOverhead)));
        var tooLong = Handoff(new EchoAgent("first-agent"), new EchoAgent(Name(ExternalKeyWidth.MaxLength - AgentPortOverhead + 1)));

        WorkflowPortNames.Check("handoff", fitting);

        var refusal = Should.Throw<TraconException>(() => WorkflowPortNames.Check("handoff", tooLong));

        refusal.Message.ShouldContain("Workflow 'handoff'", Case.Sensitive);
        refusal.Message.ShouldContain(WorkflowPortNames.FunctionCallSuffix, Case.Sensitive);
        refusal.Message.ShouldContain(ExternalKeyWidth.MaxLength.ToString(CultureInfo.InvariantCulture), Case.Sensitive);
    }

    [Fact]
    public void A_graph_without_ports_or_agents_is_never_refused()
    {
        var only = ExecutorBindingExtensions.BindAsExecutor<List<ChatMessage>, string>(static _ => "done", id: Name(ExternalKeyWidth.MaxLength * 2));

        WorkflowPortNames.Check("plain", new WorkflowBuilder(only).WithOutputFrom(only).Build());
    }

    [Fact]
    public async Task A_stored_definition_is_checked_where_its_graph_is_built_too()
    {
        var agentName = Name(ExternalKeyWidth.MaxLength - AgentPortOverhead + 1);
        var host = new WorkflowTestHost(agentName);

        await host.SaveAsync(new WorkflowDefinition
        {
            Name = "stored-flow",
            Kind = WorkflowKind.Sequential,
            AgentNames = [agentName],
        });

        var runner = host.CreateRunner();
        var events = await CollectAsync(runner, "stored-flow");
        var run = (await host.RunStore.QueryRunsAsync(new RunQuery { Take = 10 })).Single(static run => run.Kind == RunKind.Workflow);

        run.Status.ShouldBe(RunStatus.Failed);
        events[^1].Type.ShouldBe(RunEventType.RunFailed);
        var message = run.Error.ShouldNotBeNull().Message;

        message.ShouldContain("Workflow 'stored-flow'", Case.Sensitive);
        message.ShouldContain(WorkflowPortNames.FunctionCallSuffix, Case.Sensitive);
        message.ShouldContain(ExternalKeyWidth.MaxLength.ToString(CultureInfo.InvariantCulture), Case.Sensitive);

        // The run failed while its graph was built: no agent step ran.
        (await host.RunStore.QueryRunsAsync(new RunQuery { Take = 10 })).ShouldHaveSingleItem();
    }

    private static Workflow Handoff(AIAgent first, AIAgent second)
        => AgentWorkflowBuilder.CreateHandoffBuilderWith(first).AddParticipants([second]).WithHandoffs(first, [second]).Build();

    private static string Name(int length) => "p" + new string('n', length - 1);

    private static Workflow PortWorkflow(string portId)
    {
        var port = RequestPort.Create<string, bool>(portId).BindAsExecutor(allowWrappedRequests: false);
        var start = ExecutorBindingExtensions.BindAsExecutor<List<ChatMessage>, string>(static _ => "Approve?", id: "start");
        var end = ExecutorBindingExtensions.BindAsExecutor<bool, string>(static approved => approved ? "approved" : "rejected", id: "end");

        return new WorkflowBuilder(start)
            .AddEdge(start, port)
            .AddEdge(port, end)
            .WithOutputFrom(end)
            .Build();
    }

    private static async Task<(RunRecord Run, List<RunEvent> Events)> RunCodeWorkflowAsync(Func<IServiceProvider, Workflow> factory)
    {
        var host = new WorkflowTestHost();
        var runner = host.CreateRunner(codeWorkflows: [new CodeWorkflowRegistration(Flow, "A workflow with one port.", factory)]);
        var events = await CollectAsync(runner, Flow);

        return ((await host.RunStore.QueryRunsAsync(new RunQuery { Take = 10 })).Single(), events);
    }

    private static async Task<List<RunEvent>> CollectAsync(WorkflowRunner runner, string name)
    {
        var events = new List<RunEvent>();

        await foreach (var runEvent in runner.RunStreamingAsync(new WorkflowRunRequest { WorkflowName = name, Message = "go" }))
        {
            events.Add(runEvent);
        }

        return events;
    }
}
