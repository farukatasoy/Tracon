using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Extensions.Tasks;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An agent calls a tool of a remote MCP server as a task (the MCP Tasks extension) when
/// <c>Tracon:Mcp:EnableTasks</c> is on: the whole path, from the run endpoint to the server's task store.
/// </summary>
/// <remarks>
/// <para>
/// The remote side is a real Tracon on a loopback socket that publishes its agents with <c>EnableTasks</c>, or a real
/// MCP server on the SDK's own task store for what an agent cannot do (ask the user for input, report a failed task).
/// The client side runs on a clock the test moves: every poll wait is moved to, not waited for.
/// </para>
/// </remarks>
public sealed class McpClientTaskTests
{
    private const string Server = "remote";
    private const string Researcher = "researcher";
    private const string RemoteTool = Server + "_tracon_" + Researcher;
    private const string Agent = "local-agent";
    private static readonly TimeSpan PollWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_task_gives_the_run_the_same_tool_result_as_a_direct_call()
    {
        await using var origin = await EchoOriginAsync();

        var asTask = await CallOnceAsync(origin, enableTasks: true);
        var tasksPolled = origin.Sent("tasks/get").Count;
        var direct = await CallOnceAsync(origin, enableTasks: false);

        tasksPolled.ShouldBeGreaterThan(0, "the first call ran as a task");
        origin.Sent("tasks/get").Count.ShouldBe(tasksPolled, "the second call did not");
        asTask.Result.ShouldNotBeNull().ShouldContain("hello from local", Case.Sensitive);
        direct.Result.ShouldBe(asTask.Result);
        asTask.Succeeded.ShouldBeTrue();
        direct.Succeeded.ShouldBeTrue();
    }

    [Fact]
    public async Task A_task_that_runs_past_the_tool_timeout_completes()
    {
        using var held = new HeldTool();
        await using var origin = await HeldOriginAsync(held);

        var clock = new ManualClock();
        await using var host = await StartAsync(origin.Endpoint, clock, enableTasks: true);

        var run = RunAsync(host, "long");
        await DriveAsync(clock, () => held.Entered, "the remote tool to start");

        var started = clock.GetUtcNow();
        await DriveAsync(clock, () => clock.GetUtcNow() - started > ToolTimeout + TimeSpan.FromSeconds(10), "the task to outlast the tool timeout");
        run.IsCompleted.ShouldBeFalse("the call is past DefaultTimeout and still waits for the task");

        held.Release();
        await DriveAsync(clock, () => run.IsCompleted, "the run to end");

        var text = await run;
        text.ShouldContain("released", Case.Sensitive);
        var call = await SingleInvocationAsync(host, "long");
        call.Succeeded.ShouldBeTrue();
        call.TimedOut.ShouldBeFalse();
        origin.Sent("tasks/cancel").ShouldBeEmpty();
    }

    [Fact]
    public async Task An_agent_with_an_extension_runs_the_task_tool_through_the_chain_once()
    {
        // The tool rules of an agent that names extensions wrap what the extensions bring. A tool of an MCP server already
        // carries the chain; a second one would ask for authorization twice and cut the task at DefaultTimeout.
        using var held = new HeldTool();
        await using var origin = await HeldOriginAsync(held);
        var authorization = new CountingAuthorization();

        var clock = new ManualClock();
        await using var host = await StartAsync(
            origin.Endpoint,
            clock,
            enableTasks: true,
            extensionNames: ["probe"],
            configureTracon: builder =>
            {
                builder.AddAgentExtension("probe", static _ => { });
                builder.Services.AddSingleton<IToolAuthorizationHandler>(authorization);
            });

        var run = RunAsync(host, "extended");
        await DriveAsync(clock, () => held.Entered, "the remote tool to start");

        var started = clock.GetUtcNow();
        await DriveAsync(clock, () => clock.GetUtcNow() - started > ToolTimeout + TimeSpan.FromSeconds(10), "the task to outlast the tool timeout");
        held.Release();
        await DriveAsync(clock, () => run.IsCompleted, "the run to end");
        await run;

        var call = await SingleInvocationAsync(host, "extended");
        call.TimedOut.ShouldBeFalse();
        call.Succeeded.ShouldBeTrue();
        authorization.Asked.ShouldBe([RemoteTool]);
    }

    [Fact]
    public async Task With_tasks_off_the_same_call_is_cut_at_the_tool_timeout()
    {
        using var held = new HeldTool();
        await using var origin = await HeldOriginAsync(held);

        var clock = new ManualClock();
        await using var host = await StartAsync(origin.Endpoint, clock, enableTasks: false);

        var run = RunAsync(host, "direct-long");
        await WaitUntil.TrueAsync(() => held.Entered && clock.Pending.Contains(ToolTimeout), "the direct call to be waiting");
        clock.Advance(ToolTimeout);
        await run.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

        (await SingleInvocationAsync(host, "direct-long")).TimedOut.ShouldBeTrue();
        origin.Sent("tasks/get").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_task_past_TaskTimeout_ends_as_a_tool_timeout_and_is_cancelled_on_the_server()
    {
        using var held = new HeldTool();
        await using var origin = await HeldOriginAsync(held);

        var clock = new ManualClock();
        await using var host = await StartAsync(origin.Endpoint, clock, enableTasks: true, taskTimeout: TimeSpan.FromSeconds(40));

        var run = RunAsync(host, "too-long");
        await DriveAsync(clock, () => run.IsCompleted, "the task timeout to end the run");
        await run;

        var call = await SingleInvocationAsync(host, "too-long");
        call.TimedOut.ShouldBeTrue();
        call.Error.ShouldNotBeNull().ShouldContain("did not complete within 40s", Case.Sensitive);

        await WaitUntil.TrueAsync(() => origin.Sent("tasks/cancel").Count == 1, "tasks/cancel to reach the server");
        origin.Sent("tasks/cancel")[0].Name.ShouldBe(origin.Sent("tasks/get")[0].Name, "the task that was polled is cancelled");
        await WaitUntil.TrueAsync(() => held.Cancelled, "the remote run to be cancelled");
        await WaitForRemoteStatusAsync(origin, RunStatus.Canceled);
    }

    [Fact]
    public async Task Cancelling_the_run_cancels_the_task_on_the_server()
    {
        using var held = new HeldTool();
        await using var origin = await HeldOriginAsync(held);

        var clock = new ManualClock();
        await using var host = await StartAsync(origin.Endpoint, clock, enableTasks: true);

        var run = RunAsync(host, "cancelled", expectSuccess: false);
        await DriveAsync(clock, () => held.Entered && origin.Sent("tasks/get").Count > 0, "the task to be polled");

        var runId = (await RunsAsync(host, "cancelled")).ShouldHaveSingleItem().Id;
        using var cancel = await host.Client.PostAsync(
            new Uri($"/tracon/api/runs/{runId}/cancel", UriKind.Relative), content: null, TestContext.Current.CancellationToken);
        cancel.StatusCode.ShouldBe(HttpStatusCode.Accepted, await cancel.Content.ReadAsStringAsync());

        await run.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => origin.Sent("tasks/cancel").Count == 1, "tasks/cancel to reach the server");
        await WaitUntil.TrueAsync(() => held.Cancelled, "the remote run to be cancelled");
        await WaitForRemoteStatusAsync(origin, RunStatus.Canceled);
        (await RunsAsync(host, "cancelled")).ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Canceled);
    }

    [Fact]
    public async Task Two_runs_on_one_connection_keep_their_tasks_apart()
    {
        await using var origin = await EchoOriginAsync();

        var clock = new ManualClock();
        await using var host = await StartAsync(
            origin.Endpoint,
            clock,
            enableTasks: true,
            agents: [("alpha-agent", "alpha-marker"), ("beta-agent", "beta-marker")]);

        var alpha = RunAsync(host, "par-alpha", agent: "alpha-agent");
        var beta = RunAsync(host, "par-beta", agent: "beta-agent");
        await DriveAsync(clock, () => alpha.IsCompleted && beta.IsCompleted, "both runs to end");

        var first = await SingleInvocationAsync(host, "par-alpha");
        var second = await SingleInvocationAsync(host, "par-beta");
        first.Result.ShouldNotBeNull().ShouldContain("alpha-marker", Case.Sensitive);
        first.Result.ShouldNotContain("beta-marker", Case.Sensitive);
        second.Result.ShouldNotBeNull().ShouldContain("beta-marker", Case.Sensitive);
        second.Result.ShouldNotContain("alpha-marker", Case.Sensitive);
        origin.Sent("tools/call").Count.ShouldBe(2);
        origin.Sent("tasks/get").Select(static request => request.Name).Distinct(StringComparer.Ordinal).Count().ShouldBe(2, "each call polled its own task");
    }

    [Fact]
    public async Task One_tenant_cannot_read_the_others_task()
    {
        static void Tenancy(ITraconBuilder builder) => builder.UseTenancy(options =>
        {
            options.Enabled = true;
            options.AllowHeaderResolution = true;
        });

        await using var origin = await EchoOriginAsync(Tenancy);

        var clock = new ManualClock();
        await using var host = await StartAsync(
            origin.Endpoint,
            clock,
            enableTasks: true,
            tenants: ["tenant-a", "tenant-b"],
            configureTracon: Tenancy);

        var a = RunAsync(host, "tenant-a-session", agent: "tenant-a-agent", tenant: "tenant-a");
        var b = RunAsync(host, "tenant-b-session", agent: "tenant-b-agent", tenant: "tenant-b");
        await DriveAsync(clock, () => a.IsCompleted && b.IsCompleted, "both tenants' runs to end");
        (await a).ShouldContain("tenant-a-marker", Case.Sensitive);
        (await b).ShouldContain("tenant-b-marker", Case.Sensitive);

        // Every task was polled only over the connection of the tenant that opened it.
        var polls = origin.Sent("tasks/get");
        polls.ShouldNotBeEmpty();
        var owners = polls.GroupBy(static request => request.Name, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(static request => request.Tenant).Distinct(StringComparer.Ordinal).ShouldHaveSingleItem(),
                StringComparer.Ordinal);
        owners.Values.Order(StringComparer.Ordinal).ShouldBe(["tenant-a", "tenant-b"]);

        // And the server does not hand one tenant's task to the other.
        var taskOfA = owners.Single(static pair => string.Equals(pair.Value, "tenant-a", StringComparison.Ordinal)).Key;
        using var client = new HttpClient { BaseAddress = origin.Endpoint };
        await using var intruder = await McpTaskTestClient.ConnectAsync(client, origin.Endpoint.AbsolutePath, tenantHeader: "tenant-b");

        var refused = await Should.ThrowAsync<ModelContextProtocol.McpException>(async () => await intruder.GetTaskAsync(taskOfA));
        refused.Message.ShouldContain("Unknown task", Case.Sensitive);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_server_without_tasks_or_a_client_with_tasks_off_is_called_directly(bool serverTasks, bool clientTasks)
    {
        await using var origin = await EchoOriginAsync(serverTasks: serverTasks);

        var call = await CallOnceAsync(origin, enableTasks: clientTasks);

        call.Result.ShouldNotBeNull().ShouldContain("hello from local", Case.Sensitive);
        origin.Sent("tools/call").ShouldHaveSingleItem();
        origin.Sent("tasks/get").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_task_that_asks_for_input_suspends_the_run_and_the_next_turn_finishes_a_new_task()
    {
        await using var server = await TaskMcpServer.StartAsync();

        var clock = new ManualClock();
        await using var host = await StartAsync(server.Endpoint, clock, enableTasks: true, tool: "ask_name");

        var first = RunAsync(host, "task-input");
        await DriveAsync(clock, () => first.IsCompleted, "the first run to end");

        var runs = await RunsAsync(host, "task-input");
        runs.ShouldHaveSingleItem().Status.ShouldBe(RunStatus.AwaitingInput);
        var request = await PendingInputAsync(host, "task-input");
        await WaitUntil.TrueAsync(() => server.Store.Cancelled.Count == 1, "the abandoned task to be cancelled");
        server.Store.Cancelled[0].ShouldBe(server.Store.Created.ShouldHaveSingleItem());

        var answered = RunAsync(
            host,
            "task-input",
            new AgentRunRequest
            {
                SessionId = "task-input",
                InputResponses =
                [
                    new ToolInputResponse
                    {
                        RequestId = request,
                        Action = ToolInputAction.Accept,
                        Content = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)
                        {
                            ["name"] = System.Text.Json.JsonSerializer.SerializeToElement("Ada"),
                        },
                    },
                ],
            });
        await DriveAsync(clock, () => answered.IsCompleted, "the answered run to end");

        (await answered).ShouldContain("hello Ada", Case.Sensitive);
        server.Store.Created.Count.ShouldBe(2, "the call ran again from its start, as a new task");
        server.Store.Updates.ShouldBe(1, "the answer went with tasks/update");
        (await RunsAsync(host, "task-input")).Select(static run => run.Status)
            .ShouldBe([RunStatus.AwaitingInput, RunStatus.Completed], ignoreOrder: true);
    }

    [Fact]
    public async Task A_tool_that_waits_for_approval_opens_no_task_before_it()
    {
        await using var server = await TaskMcpServer.StartAsync();

        var clock = new ManualClock();
        await using var host = await StartAsync(server.Endpoint, clock, enableTasks: true, tool: "ask_name", requiresApproval: true);

        var run = RunAsync(host, "task-approval");
        await DriveAsync(clock, () => run.IsCompleted, "the run to wait for approval");

        (await RunsAsync(host, "task-approval")).ShouldHaveSingleItem().Status.ShouldBe(RunStatus.AwaitingApproval);
        server.Store.Created.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(McpTaskStatus.Failed, "failed on MCP server")]
    [InlineData(McpTaskStatus.Cancelled, "cancelled the task")]
    public async Task A_failed_or_cancelled_task_is_recorded_as_a_failed_call(McpTaskStatus status, string expected)
    {
        await using var server = await TaskMcpServer.StartAsync();
        server.Store.Override = task => task with
        {
            Status = status,
            Error = status == McpTaskStatus.Failed
                ? System.Text.Json.JsonDocument.Parse("""{"code":-32000,"message":"upstream quota"}""").RootElement.Clone()
                : null,
        };

        var clock = new ManualClock();
        await using var host = await StartAsync(server.Endpoint, clock, enableTasks: true, tool: "hold");

        var run = RunAsync(host, "task-ended");
        await DriveAsync(clock, () => run.IsCompleted, "the run to end");

        var call = await SingleInvocationAsync(host, "task-ended");
        call.Succeeded.ShouldBeFalse();
        call.Error.ShouldNotBeNull().ShouldContain(expected, Case.Sensitive);
        (await run).ShouldContain(expected, Case.Sensitive);
        server.Store.Cancelled.ShouldBeEmpty("the task had already ended");
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("disabled")]
    [InlineData("deleted")]
    public async Task A_connection_closed_while_a_task_is_polled_cancels_it_on_the_server_and_says_so(string why)
    {
        await using var server = await TaskMcpServer.StartAsync();

        var clock = new ManualClock();
        await using var host = await StartAsync(server.Endpoint, clock, enableTasks: true, tool: "hold");

        var run = RunAsync(host, "task-closed");
        await DriveAsync(clock, () => server.Store.Gets > 0, "the task to be polled");

        // A changed, disabled or deleted definition closes the connection the call polls through.
        var servers = host.Services.GetRequiredService<IMcpServerStore>();
        var definition = (await servers.ListAsync("default", TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        if (string.Equals(why, "deleted", StringComparison.Ordinal))
        {
            await servers.DeleteAsync("default", Server, TestContext.Current.CancellationToken);
        }
        else
        {
            await servers.SaveAsync(
                string.Equals(why, "disabled", StringComparison.Ordinal)
                    ? definition with { Enabled = false }
                    : definition with { Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Changed"] = "1" } },
                TestContext.Current.CancellationToken);
        }

        await host.Services.GetRequiredService<IMcpToolRefresher>().RefreshAsync(TestContext.Current.CancellationToken);

        // The refresh let the connection go; its close runs on its own and waits for the cancel.
        await WaitUntil.TrueAsync(() => server.Store.Cancelled.Count == 1, "the server to be told to cancel");
        server.Store.Cancelled.ShouldBe(server.Store.Created);

        await DriveAsync(clock, () => run.IsCompleted, "the run to end");

        var call = await SingleInvocationAsync(host, "task-closed");
        call.Error.ShouldNotBeNull().ShouldContain("was closed while Tracon waited for the task", Case.Sensitive);
        (await RunsAsync(host, "task-closed")).ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Completed);
    }

    [Fact]
    public async Task A_stopping_host_cancels_the_task_it_polls_on_the_server()
    {
        await using var server = await TaskMcpServer.StartAsync();

        var clock = new ManualClock();
        var host = await StartAsync(server.Endpoint, clock, enableTasks: true, tool: "hold");

        var run = RunAsync(host, "task-stop", expectSuccess: false);
        await DriveAsync(clock, () => server.Store.Gets > 0, "the task to be polled");

        var stopping = host.DisposeAsync().AsTask();
        await DriveAsync(clock, () => stopping.IsCompleted, "the host to stop");
        await stopping;

        server.Store.Cancelled.ShouldBe(server.Store.Created, "the server was told before the host was gone");

        // The request the host aborted ends one way or another; only the server's view matters here.
        await Task.WhenAny(run);
    }

    // ---- Harness ----------------------------------------------------------------

    private static Task<TraconMcpOrigin> EchoOriginAsync(Action<ITraconBuilder>? configure = null, bool serverTasks = true)
        => TraconMcpOrigin.StartAsync(
            builder =>
            {
                configure?.Invoke(builder);
                builder
                    .AddModelProvider(new FakeModelProvider("echo").EchoesUserMessage())
                    .AddAgent(new AgentDefinition
                    {
                        Name = Researcher,
                        Instructions = "Echo.",
                        Model = new ModelBinding { Provider = "echo", Model = "echo-1" },
                    });
            },
            options =>
            {
                options.EnableTasks = serverTasks;
                options.TaskPollInterval = PollWait;
            });

    private static Task<TraconMcpOrigin> HeldOriginAsync(HeldTool held)
        => TraconMcpOrigin.StartAsync(
            builder => builder
                .AddTool((Func<CancellationToken, Task<string>>)held.InvokeAsync, name: "hold", description: "Answers when the test lets it.")
                .AddModelProvider(new FakeModelProvider("holding").CallsTool("hold").EchoesLastToolResult())
                .AddAgent(new AgentDefinition
                {
                    Name = Researcher,
                    Instructions = "Hold.",
                    Model = new ModelBinding { Provider = "holding", Model = "holding-1" },
                    ToolNames = ["hold"],
                }),
            options =>
            {
                options.EnableTasks = true;
                options.TaskPollInterval = PollWait;
            });

    /// <summary>
    /// Starts the client host: the remote server registered for every tenant and one agent for each, whose model calls the
    /// remote tool once with its marker and answers with the result.
    /// </summary>
    private static async Task<TraconTestHost> StartAsync(
        Uri endpoint,
        ManualClock clock,
        bool enableTasks,
        string? tool = null,
        bool requiresApproval = false,
        TimeSpan? taskTimeout = null,
        (string Agent, string Marker)[]? agents = null,
        string[]? tenants = null,
        Action<ITraconBuilder>? configureTracon = null,
        string[]? extensionNames = null)
    {
        var remoteTool = tool is null ? RemoteTool : $"{Server}_{tool}";
        var planned = tenants is null
            ? agents ?? [(Agent, "hello from local")]
            : [.. tenants.Select(static tenant => ($"{tenant}-agent", $"{tenant}-marker"))];

        var host = await TraconTestHost.StartAsync(
            builder =>
            {
                configureTracon?.Invoke(builder);
                builder.UseMcp(options =>
                {
                    options.EnableTasks = enableTasks;
                    options.TaskTimeout = taskTimeout ?? options.TaskTimeout;
                });

                foreach (var (name, marker) in planned)
                {
                    builder.AddModelProvider(new FakeModelProvider($"{name}-model")
                        .CallsTool(remoteTool, new { message = marker })
                        .EchoesLastToolResult());
                }
            },
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.Configure<TraconEgressOptions>(static options => options.AllowPrivateNetworkTargets = true);
                services.Configure<TraconOptions>(static options => options.Tools.DefaultTimeout = ToolTimeout);
            });

        try
        {
            var servers = host.Services.GetRequiredService<IMcpServerStore>();

            foreach (var tenant in tenants ?? ["default"])
            {
                await servers.SaveAsync(
                    new McpServerDefinition
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenant,
                        Name = Server,
                        Endpoint = endpoint,
                        RequiresApproval = requiresApproval,
                        Headers = tenants is null
                            ? []
                            : new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Tracon-Tenant"] = tenant },
                    },
                    TestContext.Current.CancellationToken);
            }

            if (tenants is not null)
            {
                var store = host.Services.GetRequiredService<ITenantStore>();

                foreach (var tenant in tenants)
                {
                    await store.SaveAsync(new TenantDescriptor { Id = Guid.NewGuid(), Slug = tenant, DisplayName = tenant }, TestContext.Current.CancellationToken);
                }
            }

            await host.Services.GetRequiredService<IMcpToolRefresher>().RefreshAsync(TestContext.Current.CancellationToken);

            for (var index = 0; index < planned.Length; index++)
            {
                var (name, _) = planned[index];
                using var message = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/agents", UriKind.Relative))
                {
                    Content = JsonContent.Create(new AgentDefinitionRequest
                    {
                        Name = name,
                        Instructions = "Call the remote tool.",
                        Model = new ModelBinding { Provider = $"{name}-model", Model = "local-1" },
                        ToolNames = [remoteTool],
                        ExtensionNames = extensionNames ?? [],
                    }),
                };

                if (tenants is not null)
                {
                    message.Headers.Add("X-Tracon-Tenant", tenants[index]);
                }

                using var saved = await host.Client.SendAsync(message, TestContext.Current.CancellationToken);
                saved.StatusCode.ShouldBe(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync());
            }

            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>One run of the default agent against the echoing origin, driven to its end; its single tool call.</summary>
    private static async Task<ToolInvocationRecord> CallOnceAsync(TraconMcpOrigin origin, bool enableTasks)
    {
        var clock = new ManualClock();
        await using var host = await StartAsync(origin.Endpoint, clock, enableTasks);

        var run = RunAsync(host, "once");
        await DriveAsync(clock, () => run.IsCompleted, "the run to end");
        await run;

        return await SingleInvocationAsync(host, "once");
    }

    /// <summary>Moves the client's clock to each poll until the condition holds.</summary>
    private static Task DriveAsync(ManualClock clock, Func<bool> condition, string what)
        => WaitUntil.TrueAsync(
            () =>
            {
                if (condition())
                {
                    return true;
                }

                if (clock.Pending.Contains(PollWait))
                {
                    clock.Advance(PollWait);
                }

                return condition();
            },
            what);

    private static Task<string> RunAsync(
        TraconTestHost host,
        string session,
        AgentRunRequest? request = null,
        string agent = Agent,
        string? tenant = null,
        bool expectSuccess = true)
    {
        var body = request ?? new AgentRunRequest { Message = "go", SessionId = session };

        return Task.Run(async () =>
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{agent}/run", UriKind.Relative))
            {
                Content = JsonContent.Create(body),
            };

            if (tenant is not null)
            {
                message.Headers.Add("X-Tracon-Tenant", tenant);
            }

            using var response = await host.Client.SendAsync(message);
            var text = await response.Content.ReadAsStringAsync();

            if (expectSuccess)
            {
                response.StatusCode.ShouldBe(HttpStatusCode.OK, text);
                text.ShouldNotContain("event: error", Case.Sensitive);
            }

            return text;
        });
    }

    private static async Task<IReadOnlyList<RunRecord>> RunsAsync(TraconTestHost host, string session)
    {
        var store = host.Services.GetRequiredService<IRunStore>();

        return await store.QueryRunsAsync(new RunQuery { SessionId = session }, TestContext.Current.CancellationToken);
    }

    private static async Task<ToolInvocationRecord> SingleInvocationAsync(TraconTestHost host, string session)
    {
        var run = (await RunsAsync(host, session)).ShouldHaveSingleItem();
        var store = host.Services.GetRequiredService<IRunStore>();

        return (await store.ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
    }

    private static async Task<string> PendingInputAsync(TraconTestHost host, string session)
    {
        using var response = await host.Client.GetAsync(new Uri($"/tracon/api/sessions/{session}", UriKind.Relative));
        var body = await TraconTestHost.ReadJsonAsync(response);

        return body.GetProperty("pendingRequestIds").EnumerateArray().ShouldHaveSingleItem().GetString()!;
    }

    private static async Task WaitForRemoteStatusAsync(TraconMcpOrigin origin, RunStatus status)
    {
        var store = origin.Services.GetRequiredService<IRunStore>();

        await WaitUntil.TrueAsync(
            async () => (await store.QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken)).SingleOrDefault()?.Status == status,
            $"the remote run to be {status}");
    }

    /// <summary>Allows every tool call and notes the name of each it was asked about.</summary>
    private sealed class CountingAuthorization : IToolAuthorizationHandler
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _asked = new();

        public IReadOnlyList<string> Asked => [.. _asked];

        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
        {
            _asked.Enqueue(request.ToolName);

            return new(ToolAuthorizationResult.Allow());
        }
    }

    /// <summary>A remote tool that answers when the test lets it, and notes when it is cancelled.</summary>
    private sealed class HeldTool : IDisposable
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;
        private int _cancelled;

        public bool Entered => Volatile.Read(ref _entered) > 0;

        public bool Cancelled => Volatile.Read(ref _cancelled) > 0;

        public void Release() => _release.TrySetResult();

        public async Task<string> InvokeAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _entered);

            try
            {
                await _release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _cancelled);
                throw;
            }

            return "released";
        }

        // A test that failed before it released the tool must not leave the remote host waiting on it.
        public void Dispose() => _release.TrySetResult();
    }
}
