using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The graph features of Microsoft Agent Framework that a workflow built in code reaches and a stored workflow does not
/// offer. Each test runs one of them on a real host and pins what the run record holds today.
/// </summary>
/// <remarks>
/// Tracon adds no member for these features: the consumer builds the graph with <see cref="WorkflowBuilder"/> in the
/// factory of <c>AddWorkflow</c>. A test here fails when a change of Tracon, or a framework upgrade, changes what such a
/// graph runs or what its run records. Every graph is built again for each run, as the factory is.
/// </remarks>
public sealed class EscapeHatchWorkflowTests
{
    private const string Flow = "escape-graph";

    [Fact]
    public async Task A_fan_out_edge_runs_and_records_every_branch()
    {
        var (run, events) = await RunGraphAsync(
            static _ =>
            {
                var start = Start();
                var upper = Step("upper", static text => text.ToUpperInvariant());
                var lower = Step("lower", static text => text.ToLowerInvariant());

                return new WorkflowBuilder(start)
                    .AddFanOutEdge(start, [upper, lower])
                    .WithOutputFrom(upper, lower)
                    .WithName(Flow)
                    .Build();
            },
            "Go");

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        Completed(events).ShouldContain("upper", StringComparer.Ordinal);
        Completed(events).ShouldContain("lower", StringComparer.Ordinal);
        Outputs(events).Order(StringComparer.Ordinal).ToList().ShouldBe(["GO", "go"]);
    }

    /// <summary>The target of a barrier edge starts only after every source of the barrier has sent.</summary>
    [Fact]
    public async Task A_fan_in_barrier_edge_holds_the_target_until_every_source_has_sent()
    {
        var (run, events) = await RunGraphAsync(
            static _ =>
            {
                var start = Start();
                var first = Step("first", static text => text + "-1");
                var second = Step("second", static text => text + "-2");
                var third = Step("third", static text => text + "-3");
                var fourth = Step("fourth", static text => text + "-4");
                var seen = new List<string>();
                var join = ((Func<string, string>)(text =>
                {
                    lock (seen)
                    {
                        seen.Add(text);
                        return string.Join(" & ", seen.Order(StringComparer.Ordinal));
                    }
                })).BindAsExecutor("join", threadsafe: true);

                // "fourth" is two edges further from the start than "first", so without a barrier "join" would run with
                // one message a super step before "fourth" runs.
                return new WorkflowBuilder(start)
                    .AddFanOutEdge(start, [first, second])
                    .AddEdge(second, third)
                    .AddEdge(third, fourth)
                    .AddFanInBarrierEdge([first, fourth], join)
                    .WithOutputFrom(join)
                    .WithName(Flow)
                    .Build();
            },
            "go");

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        Outputs(events).Last().ShouldBe("go-1 & go-2-3-4");

        var steps = events.Where(static e => e.Type is RunEventType.ExecutorInvoked or RunEventType.ExecutorCompleted)
            .Select(static e => $"{e.Type} {e.Text}")
            .ToList();
        steps.IndexOf("ExecutorInvoked join").ShouldBeGreaterThan(steps.IndexOf("ExecutorCompleted fourth"));
    }

    [Theory]
    [InlineData("invoice 7", "billing", "legal")]
    [InlineData("contract 9", "legal", "billing")]
    public async Task A_switch_runs_only_the_case_that_matches_and_records_it(string message, string taken, string skipped)
    {
        var (run, events) = await RunGraphAsync(
            static _ =>
            {
                var route = Start();
                var billing = Step("billing", static text => "billing: " + text);
                var legal = Step("legal", static text => "legal: " + text);

                return new WorkflowBuilder(route)
                    .AddSwitch(route, choose => choose
                        .AddCase<string>(static text => text!.StartsWith("invoice", StringComparison.Ordinal), billing)
                        .WithDefault(legal))
                    .WithOutputFrom(billing, legal)
                    .WithName(Flow)
                    .Build();
            },
            message);

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        Completed(events).ShouldContain(taken, StringComparer.Ordinal);
        Completed(events).ShouldNotContain(skipped, StringComparer.Ordinal);
        Outputs(events).ShouldBe([$"{taken}: {message}"]);
    }

    [Fact]
    public async Task A_chain_runs_its_steps_in_order_and_records_each()
    {
        var (run, events) = await RunGraphAsync(
            static _ =>
            {
                var start = Start();
                var first = Step("first", static text => text + "-1");
                var second = Step("second", static text => text + "-2");

                return new WorkflowBuilder(start)
                    .AddChain(start, [first, second])
                    .WithOutputFrom(second)
                    .WithName(Flow)
                    .Build();
            },
            "go");

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        Completed(events).ShouldBe(["start", "first", "second"]);
        Outputs(events).ShouldBe(["go-1-2"]);
    }

    [Theory]
    [InlineData("go", "words", "words: go")]
    [InlineData("42", "numbers", "numbers: 42")]
    public async Task A_forwarded_message_type_reaches_only_the_target_of_that_type(string message, string taken, string output)
    {
        var (run, events) = await RunGraphAsync(
            static _ =>
            {
                var source = ((Func<List<ChatMessage>, object>)(static messages =>
                    int.TryParse(messages[^1].Text, System.Globalization.CultureInfo.InvariantCulture, out var number)
                        ? number
                        : messages[^1].Text)).BindAsExecutor("source", threadsafe: true);
                var words = Step("words", static text => "words: " + text);
                var numbers = ((Func<int, string>)(static number => $"numbers: {number}")).BindAsExecutor("numbers", threadsafe: true);

                return new WorkflowBuilder(source)
                    .ForwardMessage<string>(source, words)
                    .ForwardMessage<int>(source, numbers)
                    .WithOutputFrom(words, numbers)
                    .WithName(Flow)
                    .Build();
            },
            message);

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        Completed(events).ShouldBe(["source", taken]);
        Outputs(events).ShouldBe([output]);
    }

    [Fact]
    public async Task A_cancelled_run_of_a_code_graph_is_recorded_as_cancelled()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = await StartAsync(_ =>
        {
            var start = Start();
            var hang = ((Func<string, CancellationToken, ValueTask<string>>)(async (text, cancellationToken) =>
            {
                reached.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false); // delay: simulated

                return text;
            })).BindAsExecutor("hang", threadsafe: true);

            return new WorkflowBuilder(start).AddEdge(start, hang).WithOutputFrom(hang).WithName(Flow).Build();
        });

        var running = NodeUsageHost.RunAsync(host, Flow);
        await reached.Task.WaitAsync(TestContext.Current.CancellationToken);

        var run = (await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        using var cancelled = await host.Client.PostAsync(
            new Uri($"/tracon/api/runs/{run.Id}/cancel", UriKind.Relative), content: null, TestContext.Current.CancellationToken);
        cancelled.IsSuccessStatusCode.ShouldBeTrue(await cancelled.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        (await running).ShouldBe(run.Id);
        (await host.WaitForTerminalRunAsync(run.Id)).Status.ShouldBe(RunStatus.Canceled);
    }

    // --- A workflow as a step of another ---

    [Fact]
    public async Task A_sub_workflow_runs_as_a_step_and_the_run_records_its_inner_steps_too()
    {
        var (run, events) = await RunGraphAsync(
            static _ => Parent(Child(static text => text.ToUpperInvariant())),
            "go");

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        Completed(events).ShouldBe(["start", "sub", "child-step", "finish"]);
        Outputs(events).ShouldBe(["done: GO"]);
    }

    [Fact]
    public async Task A_failure_in_a_sub_workflow_fails_the_run_and_records_a_failed_step()
    {
        var (run, events) = await RunGraphAsync(
            static _ => Parent(Child(static _ => throw new InvalidOperationException("The child step broke."))),
            "go");

        run.Status.ShouldBe(RunStatus.Failed);
        events.ShouldContain(static e => e.Type == RunEventType.ExecutorFailed);
        Completed(events).ShouldNotContain("finish", StringComparer.Ordinal);
        Outputs(events).ShouldBeEmpty();
    }

    // --- Tagged and intermediate outputs ---

    /// <summary>The run records every output the graph yields; it does not say which one was intermediate.</summary>
    [Fact]
    public async Task Intermediate_and_tagged_outputs_are_recorded_as_ordinary_outputs()
    {
        var (run, events) = await RunGraphAsync(
            static _ =>
            {
                var start = Start();
                var draft = Step("draft", static text => "draft: " + text);
                var review = Step("review", static text => "review: " + text);
                var final = Step("final", static text => "final: " + text);

                return new WorkflowBuilder(start)
                    .AddChain(start, [draft, review, final])
                    .WithIntermediateOutputFrom([draft])
                    .WithOutputFrom([review], OutputTag.Intermediate)
                    .WithOutputFrom(final)
                    .WithName(Flow)
                    .Build();
            },
            "go");

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        Outputs(events).ShouldBe(["draft: go", "review: draft: go", "final: review: draft: go"]);
        events.Where(static e => e.Type == RunEventType.WorkflowOutput).ShouldAllBe(static e => e.Payload == null);
    }

    // --- An orchestration setting of a ready-made pattern ---

    [Fact]
    public async Task A_concurrent_orchestration_with_its_own_aggregator_records_the_aggregated_output()
    {
        var (run, events) = await RunGraphAsync(
            static _ => AgentWorkflowBuilder.BuildConcurrent(
                Flow,
                [Voice("alpha", "alpha view"), Voice("beta", "beta view")],
                static results => [new ChatMessage(
                    ChatRole.Assistant,
                    string.Join(" + ", results.Select(static result => result[^1].Text).Order(StringComparer.Ordinal)))]),
            "views?");

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        Outputs(events).ShouldBe(["alpha view + beta view"]);
    }

    private static ChatClientAgent Voice(string name, string answer)
        => new(new FakeModelProvider(name).RespondsWith(answer).CreateChatClient(new ModelBinding { Provider = name, Model = name }), name: name);

    private static ExecutorBinding Start()
        => ((Func<List<ChatMessage>, string>)(static messages => messages[^1].Text)).BindAsExecutor("start", threadsafe: true);

    private static ExecutorBinding Step(string id, Func<string, string> map) => map.BindAsExecutor(id, threadsafe: true);

    private static Workflow Child(Func<string, string> map)
    {
        var step = Step("child-step", map);

        return new WorkflowBuilder(step).WithOutputFrom(step).WithName("child").Build();
    }

    private static Workflow Parent(Workflow child)
    {
        var start = Start();
        var sub = child.BindAsExecutor("sub");
        var finish = Step("finish", static text => "done: " + text);

        return new WorkflowBuilder(start).AddEdge(start, sub).AddEdge(sub, finish).WithOutputFrom(finish).WithName(Flow).Build();
    }

    private static Task<TraconTestHost> StartAsync(Func<IServiceProvider, Workflow> graph)
        => NodeUsageHost.StartAsync(builder => builder.AddWorkflow(Flow, graph));

    private static async Task<(RunRecord Run, IReadOnlyList<RunEvent> Events)> RunGraphAsync(
        Func<IServiceProvider, Workflow> graph,
        string message)
    {
        await using var host = await StartAsync(graph);

        var runId = await NodeUsageHost.RunAsync(host, Flow, message);

        return (await NodeUsageHost.RecordAsync(host, runId), await OutputTruncationTests.EventsAsync(host, runId));
    }

    private static List<string?> Completed(IReadOnlyList<RunEvent> events)
        => [.. events.Where(static e => e.Type == RunEventType.ExecutorCompleted).Select(static e => e.Text)];

    private static List<string?> Outputs(IReadOnlyList<RunEvent> events)
        => [.. events.Where(static e => e.Type == RunEventType.WorkflowOutput).Select(static e => e.Text)];
}
