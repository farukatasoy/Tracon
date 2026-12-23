using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An agent step of a workflow whose answer was cut off or stopped by the content filter is visible in the workflow's own
/// run: one <see cref="RunEventCustomTypes.WorkflowStepIncomplete"/> event that names the step and the reason. Before, the
/// step's run said so and the workflow did not.
/// </summary>
/// <remarks>
/// <para>
/// The two ways a step reaches its agent are both covered: a ready-made pattern streams the agent, and an agent step of a
/// chain or of a graph built in code asks it for the whole answer. A signal built on the stream alone would miss the second.
/// </para>
/// <para>
/// Each agent has its own scripted provider, so the two agents of a concurrent workflow cannot take each other's turns.
/// </para>
/// </remarks>
public sealed class WorkflowStepIncompleteTests
{
    private const string Cut = "writer";
    private const string Whole = "editor";
    private const string Flow = "episode";
    private const string CodeFlow = "episode-code";

    public enum Shape
    {
        Sequential,
        Concurrent,
        Chain,
        CodeStep,
        GroupChat,
        Handoff,
    }

    [Theory]
    [InlineData(Shape.Sequential)]
    [InlineData(Shape.Concurrent)]
    [InlineData(Shape.Chain)]
    [InlineData(Shape.CodeStep)]
    [InlineData(Shape.GroupChat)]
    [InlineData(Shape.Handoff)]
    public async Task A_step_cut_at_the_output_limit_is_named_once_in_the_workflows_run(Shape shape)
    {
        var rig = new Rig(shape, ChatFinishReason.Length);
        await using var host = await rig.StartAsync();

        var (runId, frames) = await rig.RunAsync(host);

        var notice = (await NoticesAsync(host, runId)).ShouldHaveSingleItem();
        var executorId = Payload(notice, "executorId");

        // A ready-made pattern's executor is the agent's name with an id suffix; a chain step's is the node's name.
        executorId.ShouldStartWith(Cut, Case.Sensitive);
        Payload(notice, "reason").ShouldBe("output_limit");
        notice.ToolName.ShouldBe(executorId);
        notice.Payload.ShouldNotBeNull().ShouldNotContain("cut answer", Case.Sensitive);

        (await RunStatusAsync(host, runId)).ShouldBe(RunStatus.Completed, "a cut plain-text step does not fail the workflow");

        // The live stream of the workflow carries it as the recorded event it is, like every other one.
        frames.ShouldContain(frame =>
            string.Equals(frame.Event, "event", StringComparison.Ordinal) &&
            frame.Data.Contains(RunEventCustomTypes.WorkflowStepIncomplete, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Shape.Sequential)]
    [InlineData(Shape.Chain)]
    public async Task A_step_whose_context_window_filled_up_says_so(Shape shape)
    {
        var rig = new Rig(shape, TraconFinishReasons.ContextWindowExceeded);
        await using var host = await rig.StartAsync();

        var (runId, _) = await rig.RunAsync(host);

        Payload((await NoticesAsync(host, runId)).ShouldHaveSingleItem(), "reason").ShouldBe("context_window");
    }

    [Theory]
    [InlineData(Shape.Sequential)]
    [InlineData(Shape.Chain)]
    public async Task A_step_the_content_filter_stopped_after_it_wrote_says_so(Shape shape)
    {
        var rig = new Rig(shape, ChatFinishReason.ContentFilter);
        await using var host = await rig.StartAsync();

        var (runId, _) = await rig.RunAsync(host);

        Payload((await NoticesAsync(host, runId)).ShouldHaveSingleItem(), "reason").ShouldBe("content_filter");
    }

    [Theory]
    [InlineData(Shape.Sequential)]
    [InlineData(Shape.Concurrent)]
    [InlineData(Shape.Chain)]
    public async Task A_workflow_whose_steps_all_finish_carries_no_notice(Shape shape)
    {
        var rig = new Rig(shape, ChatFinishReason.Stop);
        await using var host = await rig.StartAsync();

        var (runId, frames) = await rig.RunAsync(host);

        (await NoticesAsync(host, runId)).ShouldBeEmpty();
        frames.ShouldNotContain(frame => frame.Data.Contains(RunEventCustomTypes.WorkflowStepIncomplete, StringComparison.Ordinal));
        (await OutputTruncationTests.EventsAsync(host, runId)).ShouldNotContain(static e => e.Type == RunEventType.Custom);
    }

    [Fact]
    public async Task The_notice_is_written_with_message_deltas_and_tool_payloads_off()
    {
        var rig = new Rig(Shape.Sequential, ChatFinishReason.Length);
        await using var host = await rig.StartAsync(static services => services.Configure<TraconOptions>(static options =>
        {
            options.RunRecording.RecordMessageDeltas = false;
            options.RunRecording.RecordToolPayloads = false;
        }));

        var (runId, _) = await rig.RunAsync(host);

        (await OutputTruncationTests.EventsAsync(host, runId)).ShouldNotContain(static e => e.Type == RunEventType.MessageDelta);
        Payload((await NoticesAsync(host, runId)).ShouldHaveSingleItem(), "reason").ShouldBe("output_limit");
    }

    [Fact]
    public async Task A_tool_turn_cut_at_the_limit_does_not_mark_a_step_whose_answer_is_whole()
    {
        // The reason that counts is the last one the step's answer reported: an earlier turn of the tool loop that hit the
        // limit is not the step's answer, and the step's own run writes no truncation notice for it either.
        var writer = new FinishReasonModelProvider(Cut)
            .ToolCall("lookup", ChatFinishReason.Length, inputTokens: 4, outputTokens: 6)
            .Text("the whole answer", ChatFinishReason.Stop, inputTokens: 4, outputTokens: 6);
        var rig = new Rig(Shape.Sequential, writer) { Tools = ["lookup"] };
        await using var host = await rig.StartAsync();

        var (runId, _) = await rig.RunAsync(host);

        writer.Calls.ShouldBe(2, "the tool loop ran its second turn");
        (await NoticesAsync(host, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_step_whose_answer_after_a_tool_turn_is_cut_is_named()
    {
        var writer = new FinishReasonModelProvider(Cut)
            .ToolCall("lookup", ChatFinishReason.ToolCalls, inputTokens: 4, outputTokens: 6)
            .Text("cut answer", ChatFinishReason.Length, inputTokens: 4, outputTokens: 6);
        var rig = new Rig(Shape.Sequential, writer) { Tools = ["lookup"] };
        await using var host = await rig.StartAsync();

        var (runId, _) = await rig.RunAsync(host);

        (await NoticesAsync(host, runId)).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(Shape.Sequential)]
    [InlineData(Shape.Chain)]
    public async Task A_step_that_fails_on_its_cut_answer_fails_the_workflow_and_writes_no_notice(Shape shape)
    {
        // A cut JSON document has no use: the step's run fails as output_truncated and the workflow with it. A streamed
        // step has sent its updates, reason included, before it fails; the failure is what the workflow says about it.
        var rig = new Rig(shape, ChatFinishReason.Length) { StructuredWriter = true };
        await using var host = await rig.StartAsync();

        var (runId, _) = await rig.RunAsync(host);

        (await RunStatusAsync(host, runId)).ShouldBe(RunStatus.Failed);
        (await NoticesAsync(host, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_magentic_participant_is_a_step_and_the_managers_final_answer_is_not()
    {
        // The framework asks the manager for its plan and its final answer itself and keeps the text only, so a cut final
        // answer is said by the manager's own run and not by the workflow's.
        var writer = new FinishReasonModelProvider(Cut)
            .Text("cut answer", ChatFinishReason.Length, inputTokens: 4, outputTokens: 6);
        var manager = new FinishReasonModelProvider("manager")
            .Text("FACTS: a text is wanted.", ChatFinishReason.Stop, inputTokens: 4, outputTokens: 6)
            .Text("PLAN: the writer writes it.", ChatFinishReason.Stop, inputTokens: 4, outputTokens: 6)
            .Text(Ledger(satisfied: false), ChatFinishReason.Stop, inputTokens: 4, outputTokens: 6)
            .Text(Ledger(satisfied: true), ChatFinishReason.Stop, inputTokens: 4, outputTokens: 6)
            .Text("FINAL: cut", ChatFinishReason.Length, inputTokens: 4, outputTokens: 6);

        await using var host = await TraconTestHost.StartAsync(builder =>
        {
            builder.UseWorkflows();
            builder.AddModelProvider(writer).AddModelProvider(manager);

            foreach (var name in new[] { Cut, "manager" })
            {
                builder.AddAgent(new AgentDefinition
                {
                    Name = name,
                    Instructions = "Work.",
                    Model = new ModelBinding { Provider = name, Model = $"{name}-1" },
                    Origin = AgentDefinitionOrigin.Code,
                });
            }
        });

        using (var saved = await host.Client.PutAsJsonAsync(
            $"/tracon/api/workflows/{Flow}",
            new WorkflowSaveRequest { Kind = WorkflowKind.Magentic, ManagerAgentName = "manager", AgentNames = [Cut], MaxIterations = 5 }))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        }

        using var response = await host.Client.PostAsJsonAsync(
            $"/tracon/api/workflows/{Flow}/run",
            new WorkflowRunHttpRequest { Message = "write" });
        var frames = await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync());
        var run = frames.First(static frame => string.Equals(frame.Event, "run", StringComparison.Ordinal));
        var runId = JsonDocument.Parse(run.Data).RootElement.GetProperty("runId").GetGuid();

        (await RunStatusAsync(host, runId)).ShouldBe(RunStatus.Completed);
        manager.Calls.ShouldBe(5, "the manager's final answer was asked for");
        Payload((await NoticesAsync(host, runId)).ShouldHaveSingleItem(), "executorId").ShouldStartWith(Cut, Case.Sensitive);

        // Where the manager's cut answer is said: its own runs.
        var managerNotices = new List<RunEvent>();

        foreach (var step in await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery { ParentRunId = runId, Take = 20 }))
        {
            if (string.Equals(step.AgentName, "manager", StringComparison.Ordinal))
            {
                managerNotices.AddRange((await OutputTruncationTests.EventsAsync(host, step.Id))
                    .Where(static e => string.Equals(e.CustomType, RunEventCustomTypes.OutputTruncated, StringComparison.Ordinal)));
            }
        }

        managerNotices.ShouldHaveSingleItem();
    }

    private static string Ledger(bool satisfied)
        => $$$"""
           {"is_request_satisfied":{"reason":"r","answer":{{{(satisfied ? "true" : "false")}}}},
            "is_in_loop":{"reason":"r","answer":false},
            "is_progress_being_made":{"reason":"r","answer":true},
            "next_speaker":{"reason":"r","answer":"{{{Cut}}}"},
            "instruction_or_question":{"reason":"r","answer":"Write it."}}
           """;

    private static async Task<List<RunEvent>> NoticesAsync(TraconTestHost host, Guid runId)
        => [.. (await OutputTruncationTests.EventsAsync(host, runId))
            .Where(static e => string.Equals(e.CustomType, RunEventCustomTypes.WorkflowStepIncomplete, StringComparison.Ordinal))];

    private static string Payload(RunEvent notice, string property)
    {
        notice.Type.ShouldBe(RunEventType.Custom);

        using var payload = JsonDocument.Parse(notice.Payload.ShouldNotBeNull());

        return payload.RootElement.GetProperty(property).GetString().ShouldNotBeNull();
    }

    private static async Task<RunStatus> RunStatusAsync(TraconTestHost host, Guid runId)
        => (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status;

    /// <summary>A workflow of one shape whose first agent ends its answer with the given reason.</summary>
    private sealed class Rig
    {
        private readonly Shape _shape;
        private readonly FinishReasonModelProvider _writer;
        private readonly FinishReasonModelProvider _editor = new FinishReasonModelProvider(Whole)
            .Text("whole answer", ChatFinishReason.Stop, inputTokens: 4, outputTokens: 6);

        public Rig(Shape shape, ChatFinishReason reason)
            : this(shape, new FinishReasonModelProvider(Cut).Text("cut answer", reason, inputTokens: 4, outputTokens: 6))
        {
            if (shape == Shape.Handoff)
            {
                // A handoff agent that hands off to nobody gets one autonomous turn more; it is a step of its own.
                _writer.Text("whole answer", ChatFinishReason.Stop, inputTokens: 4, outputTokens: 6);
            }
        }

        public Rig(Shape shape, FinishReasonModelProvider writer)
        {
            _shape = shape;
            _writer = writer;
        }

        public string[] Tools { get; init; } = [];

        /// <summary>Gets whether the first agent answers with a JSON schema, which a cut answer cannot fill.</summary>
        public bool StructuredWriter { get; init; }

        public async Task<TraconTestHost> StartAsync(Action<IServiceCollection>? configureServices = null)
        {
            var host = await TraconTestHost.StartAsync(
                configureTracon: builder =>
                {
                    builder.UseWorkflows();
                    builder.AddModelProvider(_writer).AddModelProvider(_editor);
                    builder.AddTool((Func<string>)(static () => "found"), name: "lookup", description: "Looks something up.");
                    builder.AddAgent(Agent(Cut, Tools, StructuredWriter));
                    builder.AddAgent(Agent(Whole, []));

                    if (_shape == Shape.CodeStep)
                    {
                        builder.AddWorkflow(CodeFlow, static services =>
                        {
                            var writer = services.GetWorkflowAgentStep(CodeFlow, Cut);
                            var editor = services.GetWorkflowAgentStep(CodeFlow, Whole);

                            return new Microsoft.Agents.AI.Workflows.WorkflowBuilder(writer)
                                .AddEdge(writer, editor)
                                .WithOutputFrom(editor)
                                .WithName(CodeFlow)
                                .Build();
                        });
                    }
                },
                configureServices: configureServices);

            if (_shape != Shape.CodeStep)
            {
                using var saved = await host.Client.PutAsJsonAsync($"/tracon/api/workflows/{Flow}", Definition());

                saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            }

            return host;
        }

        public async Task<(Guid RunId, List<SseFrame> Frames)> RunAsync(TraconTestHost host)
        {
            var workflow = _shape == Shape.CodeStep ? CodeFlow : Flow;

            using var response = await host.Client.PostAsJsonAsync(
                $"/tracon/api/workflows/{workflow}/run",
                new WorkflowRunHttpRequest { Message = "write the episode" });

            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

            var frames = await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync());
            var run = frames.First(static frame => string.Equals(frame.Event, "run", StringComparison.Ordinal));

            using var document = JsonDocument.Parse(run.Data);

            return (document.RootElement.GetProperty("runId").GetGuid(), frames);
        }

        private WorkflowSaveRequest Definition()
            => _shape switch
            {
                Shape.Chain => new WorkflowSaveRequest
                {
                    Kind = WorkflowKind.Sequential,
                    Nodes =
                    [
                        new WorkflowNodeReference { Name = Cut, Kind = WorkflowNodeKind.Agent },
                        new WorkflowNodeReference { Name = Whole, Kind = WorkflowNodeKind.Agent },
                    ],
                },
                Shape.Concurrent => new WorkflowSaveRequest { Kind = WorkflowKind.Concurrent, AgentNames = [Cut, Whole] },
                Shape.GroupChat => new WorkflowSaveRequest { Kind = WorkflowKind.GroupChat, AgentNames = [Cut, Whole], MaxIterations = 2 },
                Shape.Handoff => new WorkflowSaveRequest { Kind = WorkflowKind.Handoff, AgentNames = [Cut, Whole], MaxIterations = 1 },
                _ => new WorkflowSaveRequest { Kind = WorkflowKind.Sequential, AgentNames = [Cut, Whole] },
            };

        private static AgentDefinition Agent(string name, string[] tools, bool structured = false)
            => new()
            {
                Name = name,
                Instructions = "Write.",
                Model = new ModelBinding
                {
                    Provider = name,
                    Model = $"{name}-1",
                    ResponseFormat = structured
                        ? new AgentResponseFormat
                        {
                            Kind = AgentResponseFormatKind.JsonSchema,
                            Schema = JsonDocument.Parse("{\"type\":\"object\"}").RootElement,
                            SchemaName = "answer",
                        }
                        : null,
                },
                ToolNames = tools,
                Origin = AgentDefinitionOrigin.Code,
            };
    }
}
