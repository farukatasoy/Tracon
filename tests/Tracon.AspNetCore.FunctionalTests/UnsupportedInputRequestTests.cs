using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A response that asks for input Tracon cannot carry back fails its run on every path, and nothing keeps the turn.
/// </summary>
/// <remarks>
/// <para>
/// Microsoft.Extensions.AI lets a client ask for input with any subclass of <see cref="InputRequestContent"/>.
/// Tracon carries one of them to a caller and back, the tool approval request. Each test puts another subclass into a
/// real host, through a model provider or an agent extension, and reads what the caller, the run record, the session
/// and the queue say.
/// </para>
/// <para>
/// No real provider produces such a content today, so a scripted model is the only way to reach the behavior.
/// </para>
/// </remarks>
public sealed class UnsupportedInputRequestTests
{
    private const string ProviderName = "survey";
    private const string AgentName = "survey-agent";
    private const string RequestId = "survey-1";
    private const string Question = "which colour do you like";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_run_whose_model_asks_for_input_fails_and_the_session_keeps_nothing_of_the_turn(bool streaming, bool sqlSession)
    {
        using var database = new TempSqliteDatabase("unsupported-input");
        var model = new ScriptedModel([new TextContent("before "), Survey()], [new TextContent("second answer")]);

        await using var host = await TraconTestHost.StartAsync(builder =>
        {
            if (sqlSession)
            {
                builder.UseSqlite(database.ConnectionString);
            }

            builder.AddModelProvider(model).AddAgent(Agent());
        });

        using (var first = await PostRunAsync(host, "first question", streaming, "s-survey"))
        {
            var body = await first.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            if (streaming)
            {
                first.StatusCode.ShouldBe(HttpStatusCode.OK, body);

                var frames = await SseFramesAsync(body);

                frames.Where(static frame => string.Equals(frame.Event, "update", StringComparison.Ordinal)).ShouldHaveSingleItem().Data.ShouldContain("before", Case.Sensitive);
                frames[^1].Event.ShouldBe("error");
                frames[^1].Data.ShouldContain(TraconInputRequestException.InputRequestUnsupportedErrorType, Case.Sensitive);
                frames.ShouldNotContain(static frame => string.Equals(frame.Event, "done", StringComparison.Ordinal));
            }
            else
            {
                first.StatusCode.ShouldBe(HttpStatusCode.BadGateway, body);
                body.ShouldContain(RequestId, Case.Sensitive);
            }

            body.ShouldNotContain(Question, Case.Sensitive);
        }

        var run = await SingleRootRunAsync(host);

        AssertRefused(run);

        var events = await EventsAsync(host, run.Id);

        AssertInputRequestEvent(events);
        events.ShouldNotContain(static runEvent => runEvent.Type == RunEventType.RunCompleted);
        events[^1].Type.ShouldBe(RunEventType.RunFailed);

        var served = await host.Client.GetFromJsonAsync<JsonElement>(
            new Uri($"/tracon/api/runs/{run.Id}", UriKind.Relative), TestContext.Current.CancellationToken);

        served.GetProperty("status").GetString().ShouldBe("Failed");
        served.GetProperty("error").GetProperty("class").GetString().ShouldBe(nameof(RunErrorClass.InputRequestUnsupported));
        served.GetProperty("error").GetProperty("type").GetString().ShouldBe(TraconInputRequestException.InputRequestUnsupportedErrorType);

        // The next turn of the session meets neither the refused question nor the request.
        using var second = await PostRunAsync(host, "second question", streaming, "s-survey");

        (await second.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldContain("second answer", Case.Sensitive);

        var seen = model.Calls[^1];

        seen.ShouldNotContain(static message => message.Text.Contains("first question", StringComparison.Ordinal));
        seen.SelectMany(static message => message.Contents).ShouldNotContain(static content => content is SurveyRequestContent);
    }

    [Fact]
    public async Task An_agent_on_its_own_client_keeps_nothing_of_the_refused_turn_in_SQL_history()
    {
        // Tracon's model client does not wrap an agent the host builds on its own client, so the history provider
        // receives the turn before the run recording refuses it.
        using var database = new TempSqliteDatabase("unsupported-input-own-client");
        var model = new ScriptedModel([Survey()], [new TextContent("second answer")]);

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .UseSqlite(database.ConnectionString)
            .AddAgent(AgentName, services => new ChatClientAgent(
                model.CreateChatClient(new ModelBinding { Provider = ProviderName, Model = ScriptedModel.ModelName }),
                new ChatClientAgentOptions
                {
                    Name = AgentName,
                    ChatHistoryProvider = services.GetRequiredService<ChatHistoryProvider>(),
                })));

        using (var first = await PostRunAsync(host, "first question", streaming: false, "s-own"))
        {
            first.StatusCode.ShouldBe(HttpStatusCode.BadGateway, await first.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        AssertRefused(await SingleRootRunAsync(host));

        using var second = await PostRunAsync(host, "second question", streaming: false, "s-own");

        (await second.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldContain("second answer", Case.Sensitive);
        model.Calls[^1].ShouldNotContain(static message => message.Text.Contains("first question", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_session_a_code_caller_keeps_never_receives_the_refused_turn(bool factory)
    {
        // The model client Tracon builds refuses before the framework's history provider is given the turn, for a
        // definition agent and for a factory agent that declares its model.
        var model = new ScriptedModel([Survey()], [new TextContent("second answer")]);

        await using var host = await TraconTestHost.StartAsync(builder =>
        {
            builder.AddModelProvider(model);

            if (factory)
            {
                builder.AddAgent(
                    AgentName,
                    new ModelBinding { Provider = ProviderName, Model = ScriptedModel.ModelName },
                    static context => context.ChatClient.AsAIAgent(name: context.AgentName));
            }
            else
            {
                builder.AddAgent(Agent());
            }
        });

        var agent = await ResolveAsync(host, AgentName);
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);

        await Should.ThrowAsync<TraconInputRequestException>(
            () => agent.RunAsync("first question", session, cancellationToken: TestContext.Current.CancellationToken));

        var second = await agent.RunAsync("second question", session, cancellationToken: TestContext.Current.CancellationToken);

        second.Text.ShouldBe("second answer");
        model.Calls[^1].ShouldNotContain(static message => message.Text.Contains("first question", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_code_caller_reads_the_text_before_the_request_and_never_the_request()
    {
        var model = new ScriptedModel([new TextContent("before "), Survey()]);

        await using var host = await StartAsync(model);

        var agent = await ResolveAsync(host, AgentName);
        var updates = new List<AgentResponseUpdate>();

        var refusal = await Should.ThrowAsync<TraconInputRequestException>(async () =>
        {
            await foreach (var update in agent.RunStreamingAsync("hello", cancellationToken: TestContext.Current.CancellationToken))
            {
                updates.Add(update);
            }
        });

        refusal.RequestId.ShouldBe(RequestId);
        refusal.ContentType.ShouldBe(typeof(SurveyRequestContent).FullName);
        refusal.Message.ShouldNotContain(Question, Case.Sensitive);
        updates.SelectMany(static update => update.Contents).ShouldNotContain(static content => content is InputRequestContent);
        string.Concat(updates.Select(static update => update.Text)).ShouldBe("before ");

        AssertRefused(await SingleRootRunAsync(host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_request_next_to_an_approval_request_fails_the_run_and_leaves_no_pending_approval(bool queued)
    {
        // The tool loop turns the call into an approval request; the other request in the same answer wins.
        var model = new ScriptedModel(
        [
            new FunctionCallContent("call-1", "refund_order", new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = "7" }),
            Survey(),
        ]);

        await using var host = await TraconTestHost.StartAsync(builder =>
        {
            builder
                .AddTool(
                    (Func<string, string>)(static orderId => $"refunded {orderId}"),
                    name: "refund_order",
                    description: "Refunds an order.",
                    configure: static options => options.RequiresApproval = true)
                .AddModelProvider(model)
                .AddAgent(Agent() with { ToolNames = ["refund_order"] });
            builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
        });

        await RunToEndAsync(host, queued, "s-both");

        var run = await SingleRootRunAsync(host);

        AssertRefused(run);
        await AssertNoPendingApprovalAsync(host);
        (await EventsAsync(host, run.Id)).ShouldNotContain(static runEvent => runEvent.Type == RunEventType.RunAwaitingInput);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_approval_request_an_extension_adds_next_to_it_leaves_no_pending_approval(bool queued)
    {
        // The content arrives above the model pipeline, so the run recording itself has to refuse it.
        var model = new ScriptedModel([new TextContent("answer")]);
        var approval = new ToolApprovalRequestContent(
            "approval-1", new FunctionCallContent("call-1", "refund_order", new Dictionary<string, object?>(StringComparer.Ordinal)));

        await using var host = await TraconTestHost.StartAsync(builder =>
        {
            builder
                .AddModelProvider(model)
                .AddAgentExtension("appender", context => context.Use(agent => new AppendingAgent(agent, [approval, Survey()])))
                .AddAgent(Agent() with { ExtensionNames = ["appender"] });
            builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
        });

        await RunToEndAsync(host, queued, "s-extension-both");

        var run = await SingleRootRunAsync(host);

        AssertRefused(run);
        await AssertNoPendingApprovalAsync(host);
        AssertInputRequestEvent(await EventsAsync(host, run.Id));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_request_an_agent_extension_adds_fails_the_run_also_for_a_structured_answer(bool streaming, bool structured)
    {
        // The answer is not the structured response asked for. The request is the reason the run fails, not the answer.
        var model = new ScriptedModel([new TextContent("not json")]);
        var definition = Agent() with { ExtensionNames = ["appender"] };

        if (structured)
        {
            definition = definition with { Model = definition.Model with { ResponseFormat = AnswerSchema() } };
        }

        await using var host = await TraconTestHost.StartAsync(
            builder => builder
                .AddModelProvider(model)
                .AddAgentExtension("appender", context => context.Use(agent => new AppendingAgent(agent, [Survey()])))
                .AddAgent(definition),
            configureServices: static services => services.Configure<TraconStructuredResponseOptions>(static options =>
            {
                options.Enabled = true;
                options.MaxRepairAttempts = 2;
            }));

        using (await PostRunAsync(host, "hello", streaming, sessionId: null))
        {
        }

        var run = await SingleRootRunAsync(host);

        AssertRefused(run);
        AssertInputRequestEvent(await EventsAsync(host, run.Id));
        model.Calls.Count.ShouldBe(1, "a request is not an answer to repair");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_structured_agent_whose_model_asks_for_input_fails_for_the_request_and_asks_once(bool streaming)
    {
        var model = new ScriptedModel([Survey()]);
        var definition = Agent() with { Model = Agent().Model with { ResponseFormat = AnswerSchema() } };

        await using var host = await TraconTestHost.StartAsync(
            builder => builder.AddModelProvider(model).AddAgent(definition),
            configureServices: static services => services.Configure<TraconStructuredResponseOptions>(static options =>
            {
                options.Enabled = true;
                options.MaxRepairAttempts = 2;
            }));

        using (await PostRunAsync(host, "hello", streaming, sessionId: null))
        {
        }

        AssertRefused(await SingleRootRunAsync(host));
        model.Calls.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_loop_agent_does_not_start_another_turn_after_the_request(bool streaming)
    {
        // The marker never appears: without the refusal the loop would ask again, and a later turn without the request
        // would end the run as completed.
        var model = new ScriptedModel([new TextContent("still working "), Survey()], [new TextContent("ALL DONE")]);
        var definition = Agent() with
        {
            Harness = new HarnessSettings
            {
                Loop = new LoopSettings
                {
                    Criteria = [new LoopCriterion { Kind = "completionMarker", Marker = "ALL DONE" }],
                    MaxIterations = 4,
                },
            },
        };

        await using var host = await TraconTestHost.StartAsync(builder => builder.AddModelProvider(model).AddAgent(definition));

        using (await PostRunAsync(host, "hello", streaming, sessionId: null))
        {
        }

        AssertRefused(await SingleRootRunAsync(host));
        model.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_sub_agent_that_asks_for_input_fails_its_run_and_its_caller_is_told_the_call_failed()
    {
        var model = new ScriptedModel([Survey()]);
        var parent = new FakeModelProvider("parent-model")
            .ForModel("parent-1", static cfg => cfg.CallsTool("survey_child", new { query = "ask" }).EchoesLastToolResult());

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .AddModelProvider(model)
            .AddModelProvider(parent)
            .AddAgent(Agent("survey-child"))
            .AddAgent(new AgentDefinition
            {
                Name = "front-agent",
                Instructions = "Delegate.",
                Model = new ModelBinding { Provider = "parent-model", Model = "parent-1" },
                CallableAgents = ["survey-child"],
                SubAgents = new SubAgentSettings { CallMode = SubAgentCallMode.Tool },
                Origin = AgentDefinitionOrigin.Code,
            }));

        var front = await ResolveAsync(host, "front-agent");

        await front.RunAsync("go", cancellationToken: TestContext.Current.CancellationToken);

        var runs = await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { OnlyRootRuns = false }, TestContext.Current.CancellationToken);

        AssertRefused(runs.Single(static run => run.Depth == 1));

        var root = runs.Single(static run => run.Depth == 0);

        // The caller is told the call failed, as for any other failed sub-agent, and never that it completed.
        (await EventsAsync(host, root.Id))
            .Where(static runEvent => runEvent.Type == RunEventType.ToolInvoked)
            .ShouldHaveSingleItem()
            .Payload.ShouldNotBeNull()
            .ShouldContain("Agent 'survey-child' could not complete", Case.Sensitive);
    }

    [Fact]
    public async Task A_background_sub_agent_that_asks_for_input_fails_its_run_and_is_never_reported_completed()
    {
        // The default call mode: the caller starts a task, waits for it and reads its result.
        var model = new ScriptedModel([Survey()]);
        var parent = new FakeModelProvider("parent-model")
            .ForModel("parent-1", static cfg => cfg
                .CallsTool("background_agents_start_task", new { agentName = "survey-child", input = "ask", description = "ask" })
                .CallsTool("background_agents_wait_for_first_completion", new { taskIds = new[] { 1 } })
                .CallsTool("background_agents_get_task_results", new { taskId = 1 })
                .EchoesLastToolResult());

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .AddModelProvider(model)
            .AddModelProvider(parent)
            .AddAgent(Agent("survey-child"))
            .AddAgent(new AgentDefinition
            {
                Name = "front-agent",
                Instructions = "Delegate.",
                Model = new ModelBinding { Provider = "parent-model", Model = "parent-1" },
                CallableAgents = ["survey-child"],
                Origin = AgentDefinitionOrigin.Code,
            }));

        var front = await ResolveAsync(host, "front-agent");

        var answer = await front.RunAsync("go", cancellationToken: TestContext.Current.CancellationToken);

        var runs = await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { OnlyRootRuns = false }, TestContext.Current.CancellationToken);

        AssertRefused(runs.Single(static run => run.Depth == 1));

        var root = runs.Single(static run => run.Depth == 0);
        var results = (await EventsAsync(host, root.Id))
            .Where(static runEvent => runEvent.Type == RunEventType.ToolInvoked)
            .Select(static runEvent => runEvent.Payload ?? string.Empty)
            .ToList();

        results.ShouldContain(static result => result.Contains("finished with status: Failed", StringComparison.Ordinal));
        results.ShouldNotContain(static result => result.Contains("status: Completed", StringComparison.Ordinal));
        answer.Text.ShouldStartWith("Task failed:", Case.Sensitive);
        answer.Text.ShouldContain(RequestId, Case.Sensitive);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task A_tool_called_in_the_same_answer_has_run_only_on_a_call_that_does_not_stream(bool streaming, int expectedRuns)
    {
        // The tool loop sits below the refusal: without streaming it reads the whole answer and runs the call before
        // the answer reaches the refusal; a streamed answer is refused before the loop acts on it.
        var ran = 0;
        var model = new ScriptedModel(
            [
                new FunctionCallContent("call-1", "lookup_order", new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = "7" }),
                Survey(),
            ],
            [new TextContent("done")]);

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .AddTool(
                (Func<string, string>)(orderId =>
                {
                    Interlocked.Increment(ref ran);

                    return $"order {orderId}";
                }),
                name: "lookup_order",
                description: "Looks an order up.")
            .AddModelProvider(model)
            .AddAgent(Agent() with { ToolNames = ["lookup_order"] }));

        using (var response = await PostRunAsync(host, "where is order 7", streaming, sessionId: null))
        {
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        }

        AssertRefused(await SingleRootRunAsync(host));
        ran.ShouldBe(expectedRuns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_code_workflow_step_on_the_hosts_own_agent_that_asks_for_input_fails_the_workflow(bool queued)
    {
        // The host's own agent has no run of its own: the workflow sees the request in the step's updates.
        var survey = new ScriptedModel([new TextContent("partial "), Survey()]);
        var next = new ScriptedModel([new TextContent("next")]);

        await using var host = await TraconTestHost.StartAsync(builder =>
        {
            builder.UseWorkflows().AddWorkflow("survey-flow", _ => AgentWorkflowBuilder.BuildSequential(
                "survey-flow",
                [OwnAgent(survey, "own-survey"), OwnAgent(next, "own-next")]));
            builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/tracon/api/workflows/survey-flow/run")
        {
            Content = JsonContent.Create(new WorkflowRunHttpRequest { Message = "hello" }),
        };

        if (queued)
        {
            request.Headers.Add("Prefer", "respond-async");
        }

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(queued ? HttpStatusCode.Accepted : HttpStatusCode.OK, body);

        var store = host.Services.GetRequiredService<IRunStore>();
        var run = await WaitUntil.ValueAsync(
            async () => (await store.QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken)).SingleOrDefault(),
            static run => run is { Status: not (RunStatus.Running or RunStatus.Queued) },
            "the workflow run to end");

        AssertRefused(run!);
        AssertInputRequestEvent(await EventsAsync(host, run!.Id));

        var requests = await host.Client.GetFromJsonAsync<JsonElement>(
            new Uri("/tracon/api/workflows/requests", UriKind.Relative), TestContext.Current.CancellationToken);

        requests.GetArrayLength().ShouldBe(0, "a workflow has no request it could answer");
    }

    [Fact]
    public async Task A_queued_run_that_asks_for_input_fails_and_its_job_is_not_run_again()
    {
        var model = new ScriptedModel([Survey()]);

        await using var host = await TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(model).AddAgent(Agent());
                builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
            },
            configureServices: static services => services.Configure<TraconAsyncRunOptions>(static options => options.MaxAttempts = 3));

        var runId = await QueueRunAsync(host, sessionId: null);
        var job = await WaitForJobAsync(host, runId);

        job.Status.ShouldBe(JobStatus.Failed);
        job.Attempt.ShouldBe(1, "the same answer comes back on every attempt");
        model.Calls.Count.ShouldBe(1);
        AssertRefused((await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId, TestContext.Current.CancellationToken))!);
    }

    [Fact]
    public async Task A_workflow_step_that_asks_for_input_fails_the_workflow_run_and_waits_for_nothing()
    {
        var model = new ScriptedModel([new TextContent("partial "), Survey()]);

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .AddModelProvider(model)
            .AddAgent(Agent())
            .AddAgent(TestData.Definition("echoer"))
            .UseWorkflows());

        using (var saved = await host.Client.PutAsJsonAsync(
                   "/tracon/api/workflows/survey-chain",
                   new { kind = "Sequential", nodes = new object[] { new { name = AgentName, kind = "Agent" }, new { name = "echoer", kind = "Agent" } } },
                   TestContext.Current.CancellationToken))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        using (var response = await host.Client.PostAsJsonAsync(
                   "/tracon/api/workflows/survey-chain/run",
                   new WorkflowRunHttpRequest { Message = "hello" },
                   TestContext.Current.CancellationToken))
        {
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        }

        var runs = await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { OnlyRootRuns = false }, TestContext.Current.CancellationToken);

        AssertRefused(runs.Single(static run => run.Kind == RunKind.Workflow));
        AssertRefused(runs.Single(static run => string.Equals(run.AgentName, AgentName, StringComparison.Ordinal)));
        runs.ShouldNotContain(static run => string.Equals(run.AgentName, "echoer", StringComparison.Ordinal), "the step after the refused one never ran");

        var requests = await host.Client.GetFromJsonAsync<JsonElement>(
            new Uri("/tracon/api/workflows/requests", UriKind.Relative), TestContext.Current.CancellationToken);

        requests.GetArrayLength().ShouldBe(0, "a workflow has no request it could answer");
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("chat-stream")]
    [InlineData("responses")]
    [InlineData("responses-stream")]
    [InlineData("a2a")]
    [InlineData("mcp")]
    public async Task Each_external_surface_answers_with_its_failed_run_response(string surface)
    {
        var model = new ScriptedModel([Survey()]);

        await using var host = await TraconTestHost.StartAsync(
            builder => builder
                .AddModelProvider(model)
                .AddAgent(Agent())
                .UseA2A(static options => options.ExposedAgents.Add(AgentName))
                .UseMcpServer(static options => options.ExposedAgents.Add(AgentName)),
            configureAfterMap: static app =>
            {
                app.MapTraconA2A();
                app.MapTraconMcpServer();
            });

        switch (surface)
        {
            case "chat" or "chat-stream":
                await AssertChatCompletionAsync(host, stream: string.Equals(surface, "chat-stream", StringComparison.Ordinal));
                break;
            case "responses" or "responses-stream":
                await AssertResponsesAsync(host, stream: string.Equals(surface, "responses-stream", StringComparison.Ordinal));
                break;
            case "a2a":
                await AssertA2AAsync(host);
                break;
            default:
                await AssertMcpAsync(host);
                break;
        }

        AssertRefused(await SingleRootRunAsync(host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancel_that_arrives_with_the_request_closes_the_run_canceled(bool streaming)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var model = new ScriptedModel([Survey()]) { BeforeAnswer = caller.Cancel };

        await using var host = await StartAsync(model);

        var agent = await ResolveAsync(host, AgentName);

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            if (streaming)
            {
                await foreach (var _ in agent.RunStreamingAsync("hello", cancellationToken: caller.Token))
                {
                }

                return;
            }

            await agent.RunAsync("hello", cancellationToken: caller.Token);
        });

        (await SingleRootRunAsync(host)).Status.ShouldBe(RunStatus.Canceled);
    }

    [Fact]
    public async Task An_input_response_a_code_caller_sends_reaches_the_model()
    {
        // Tracon filters no response content: what a caller's code sends goes to the framework as it is.
        var model = new ScriptedModel([new TextContent("thanks")]);

        await using var host = await StartAsync(model);

        var agent = await ResolveAsync(host, AgentName);
        var response = await agent.RunAsync(
            [new ChatMessage(ChatRole.User, [new SurveyResponseContent(RequestId)])],
            cancellationToken: TestContext.Current.CancellationToken);

        response.Text.ShouldBe("thanks");
        model.Calls[^1].SelectMany(static message => message.Contents).ShouldContain(static content => content is SurveyResponseContent);
        (await SingleRootRunAsync(host)).Status.ShouldBe(RunStatus.Completed);
    }

    [Fact]
    public async Task With_run_recording_off_the_request_is_still_refused()
    {
        var model = new ScriptedModel([Survey()]);

        await using var host = await TraconTestHost.StartAsync(
            builder => builder.AddModelProvider(model).AddAgent(Agent()),
            configureServices: static services => services.Configure<TraconOptions>(static options => options.RunRecording.Enabled = false));

        var agent = await ResolveAsync(host, AgentName);

        await Should.ThrowAsync<TraconInputRequestException>(
            () => agent.RunAsync("hello", cancellationToken: TestContext.Current.CancellationToken));
    }

    private static SurveyRequestContent Survey() => new(RequestId) { Question = Question };

    private static AgentDefinition Agent(string name = AgentName) => new()
    {
        Name = name,
        Description = "Asks its user a question.",
        Instructions = "Answer briefly.",
        Model = new ModelBinding { Provider = ProviderName, Model = ScriptedModel.ModelName },
        Origin = AgentDefinitionOrigin.Code,
    };

    private static AgentResponseFormat AnswerSchema() => new()
    {
        Kind = AgentResponseFormatKind.JsonSchema,
        Schema = JsonDocument.Parse("""{"type":"object"}""").RootElement,
        SchemaName = "answer",
    };

    private static ChatClientAgent OwnAgent(ScriptedModel model, string name)
        => new(model.CreateChatClient(new ModelBinding { Provider = ProviderName, Model = ScriptedModel.ModelName }), name: name);

    private static Task<TraconTestHost> StartAsync(ScriptedModel model)
        => TraconTestHost.StartAsync(builder => builder.AddModelProvider(model).AddAgent(Agent()));

    private static async Task<AIAgent> ResolveAsync(TraconTestHost host, string name)
        => (await host.Services.GetRequiredService<IAgentCatalog>()
            .ResolveAsync(name, cancellationToken: TestContext.Current.CancellationToken)).ShouldNotBeNull();

    private static async Task<HttpResponseMessage> PostRunAsync(TraconTestHost host, string message, bool streaming, string? sessionId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/agents/{AgentName}/run")
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = message, SessionId = sessionId }),
        };

        if (!streaming)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        }

        return await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task<Guid> QueueRunAsync(TraconTestHost host, string? sessionId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/agents/{AgentName}/run")
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "hello", SessionId = sessionId }),
        };

        request.Headers.Add("Prefer", "respond-async");

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        return (await TraconTestHost.ReadJsonAsync(response)).GetProperty("runId").GetGuid();
    }

    private static async Task RunToEndAsync(TraconTestHost host, bool queued, string sessionId)
    {
        if (queued)
        {
            var runId = await QueueRunAsync(host, sessionId);
            await WaitForJobAsync(host, runId);

            return;
        }

        using var response = await PostRunAsync(host, "refund order 7", streaming: true, sessionId);
        await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<JobRecord> WaitForJobAsync(TraconTestHost host, Guid jobId)
    {
        var jobs = host.Services.GetRequiredService<IJobStore>();
        var tenantId = host.Services.GetRequiredService<ITenantContext>().TenantId;

        var job = await WaitUntil.ValueAsync(
            () => jobs.GetAsync(tenantId, jobId).AsTask(),
            static job => job?.Status is JobStatus.Completed or JobStatus.Failed,
            "the job to end");

        return job!;
    }

    private static async Task<IReadOnlyList<SseFrame>> SseFramesAsync(string body)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));

        return await SseReader.ReadAllAsync(stream);
    }

    private static async Task<RunRecord> SingleRootRunAsync(TraconTestHost host)
        => (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

    private static async Task<List<RunEvent>> EventsAsync(TraconTestHost host, Guid runId)
    {
        var events = new List<RunEvent>();

        await foreach (var runEvent in host.Services.GetRequiredService<IRunStore>()
            .ReadEventsAsync(runId, cancellationToken: TestContext.Current.CancellationToken))
        {
            events.Add(runEvent);
        }

        return events;
    }

    private static void AssertRefused(RunRecord run)
    {
        run.Status.ShouldBe(RunStatus.Failed, run.Error?.Message);

        var error = run.Error.ShouldNotBeNull();

        error.Class.ShouldBe(RunErrorClass.InputRequestUnsupported, error.Type + " / " + error.Message);
        error.Type.ShouldBe(TraconInputRequestException.InputRequestUnsupportedErrorType);
        error.Message.ShouldNotContain(Question, Case.Sensitive);
    }

    private static void AssertInputRequestEvent(IEnumerable<RunEvent> events)
    {
        var notice = events
            .Where(static runEvent => string.Equals(runEvent.CustomType, RunEventCustomTypes.Content, StringComparison.Ordinal))
            .ShouldHaveSingleItem();

        notice.Text.ShouldNotBeNull().ShouldNotContain(Question, Case.Sensitive);

        using var payload = JsonDocument.Parse(notice.Payload.ShouldNotBeNull());

        payload.RootElement.EnumerateObject().Select(static property => property.Name).ShouldBe(["type", "clrType", "requestId"]);
        payload.RootElement.GetProperty("type").GetString().ShouldBe("input_request");
        payload.RootElement.GetProperty("clrType").GetString().ShouldBe(typeof(SurveyRequestContent).FullName);
        payload.RootElement.GetProperty("requestId").GetString().ShouldBe(RequestId);
    }

    private static async Task AssertNoPendingApprovalAsync(TraconTestHost host)
    {
        var pending = await host.Client.GetFromJsonAsync<JsonElement>(
            new Uri("/tracon/api/approvals/pending", UriKind.Relative), TestContext.Current.CancellationToken);

        pending.GetArrayLength().ShouldBe(0, pending.GetRawText());
    }

    private static async Task AssertChatCompletionAsync(TraconTestHost host, bool stream)
    {
        using var response = await host.Client.PostAsJsonAsync(
            "/tracon/v1/chat/completions",
            new { model = AgentName, stream, messages = new[] { new { role = "user", content = "hello" } } },
            TestContext.Current.CancellationToken);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(stream ? HttpStatusCode.OK : HttpStatusCode.BadGateway, body);
        body.ShouldContain("\"error\"", Case.Sensitive);
        body.ShouldContain(RequestId, Case.Sensitive);
        body.ShouldNotContain("[DONE]", Case.Sensitive);
        body.ShouldNotContain("\"finish_reason\":\"stop\"", Case.Sensitive);
        body.ShouldNotContain(Question, Case.Sensitive);
    }

    private static async Task AssertResponsesAsync(TraconTestHost host, bool stream)
    {
        using var response = await host.Client.PostAsJsonAsync(
            "/tracon/v1/responses",
            new { model = AgentName, stream, input = "hello" },
            TestContext.Current.CancellationToken);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(stream ? HttpStatusCode.OK : HttpStatusCode.BadGateway, body);
        body.ShouldContain(RequestId, Case.Sensitive);
        body.ShouldNotContain("response.completed", Case.Sensitive);
        body.ShouldNotContain(Question, Case.Sensitive);
    }

    private static async Task AssertA2AAsync(TraconTestHost host)
    {
        var sendMessage = JsonSerializer.SerializeToElement(
            new A2A.SendMessageRequest
            {
                Message = new A2A.Message
                {
                    Role = A2A.Role.User,
                    Parts = [A2A.Part.FromText("hello")],
                    MessageId = Guid.NewGuid().ToString(),
                },
            },
            A2A.A2AJsonUtilities.DefaultOptions);

        using var response = await host.Client.PostAsJsonAsync(
            $"/tracon/a2a/{AgentName}",
            new { jsonrpc = "2.0", id = 1, method = "SendMessage", @params = sendMessage },
            TestContext.Current.CancellationToken);

        var reply = await TraconTestHost.ReadJsonAsync(response);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, reply.ToString());
        reply.TryGetProperty("error", out _).ShouldBeTrue(reply.ToString());
        reply.ToString().ShouldNotContain(Question, Case.Sensitive);
    }

    private static async Task AssertMcpAsync(TraconTestHost host)
    {
        var (response, body) = await McpTestClient.SendAsync(
            host.Client,
            "/tracon/mcp",
            "tools/call",
            new { name = $"tracon_{AgentName}", arguments = new { message = "hello" } });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var result = body!.Value.GetProperty("result");

        result.GetProperty("isError").GetBoolean().ShouldBeTrue(result.ToString());
        result.ToString().ShouldNotContain(Question, Case.Sensitive);
    }

    /// <summary>An input request Tracon does not carry: what a later framework version, a provider or an extension could return.</summary>
    private sealed class SurveyRequestContent(string requestId) : InputRequestContent(requestId)
    {
        public string Question { get; init; } = string.Empty;
    }

    /// <summary>An answer to such a request, as a caller's own code could send it.</summary>
    private sealed class SurveyResponseContent(string requestId) : InputResponseContent(requestId);

    /// <summary>A model that answers each call with the next scripted turn, the last one again after that, and keeps what it saw.</summary>
    private sealed class ScriptedModel(params IReadOnlyList<AIContent>[] turns) : IModelProvider
    {
        public const string ModelName = "survey-1";

        private readonly List<IReadOnlyList<ChatMessage>> _calls = [];

        public string Name => ProviderName;

        public IReadOnlyList<ModelDescriptor> Models { get; } =
            [new ModelDescriptor { Name = ModelName, SupportsStructuredOutput = true }];

        /// <summary>Runs inside each model call, before it answers.</summary>
        public Action? BeforeAnswer { get; init; }

        public IReadOnlyList<IReadOnlyList<ChatMessage>> Calls
        {
            get
            {
                lock (_calls)
                {
                    return [.. _calls];
                }
            }
        }

        public IChatClient CreateChatClient(ModelBinding binding) => new Client(this);

        private IReadOnlyList<AIContent> Next(IEnumerable<ChatMessage> messages)
        {
            lock (_calls)
            {
                _calls.Add([.. messages]);

                return turns[Math.Min(_calls.Count - 1, turns.Length - 1)];
            }
        }

        private sealed class Client(ScriptedModel owner) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            {
                var contents = owner.Next(messages);
                owner.BeforeAnswer?.Invoke();

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [.. contents])));
            }

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                var contents = owner.Next(messages);
                owner.BeforeAnswer?.Invoke();

                foreach (var content in contents)
                {
                    await Task.Yield();
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
                }
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
                // Nothing to release.
            }
        }
    }

    /// <summary>An extension's wrapper that adds contents to every answer, above the model pipeline.</summary>
    private sealed class AppendingAgent(AIAgent innerAgent, IReadOnlyList<AIContent> contents) : DelegatingAIAgent(innerAgent)
    {
        protected override async Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var response = await base.RunCoreAsync(messages, session, options, cancellationToken);
            response.Messages.Add(new ChatMessage(ChatRole.Assistant, [.. contents]));

            return response;
        }

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var update in base.RunCoreStreamingAsync(messages, session, options, cancellationToken))
            {
                yield return update;
            }

            yield return new AgentResponseUpdate(ChatRole.Assistant, [.. contents]);
        }
    }
}
