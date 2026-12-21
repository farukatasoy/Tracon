using System.Net;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The ways code of a host can get around the place where the rules are put: an inner agent run directly, a function
/// around a governed tool, and a model client that the host builds itself.
/// </summary>
public sealed partial class ExtensionToolGovernanceTests
{
    // --- A wrapper that runs an inner agent itself ---

    [Theory]
    [InlineData(false, DirectTarget.ChatClientAgent)]
    [InlineData(true, DirectTarget.HarnessAgent)]
    [InlineData(true, DirectTarget.ChatClientAgent)]
    public async Task A_wrapper_that_runs_an_inner_agent_directly_still_asks_the_handler(bool harness, DirectTarget target)
    {
        var probe = new Probe("probe_tool");
        var handler = new SelectiveHandler();
        var model = Calling(probe.Name);

        await using var host = await StartAsync(
            model,
            context =>
            {
                AddContextProvider(context, new ToolProvider(probe.Tool));
                context.Use(agent => new DirectRunAgent(agent, target));
            },
            handler,
            definition: Definition() with { Harness = harness ? new HarnessSettings() : null });

        var body = await RunAsync(host);

        probe.Calls.ShouldBe(0, "the handler denied the call and the body ran: " + body);
        handler.Asked.ShouldBe([probe.Name]);
        LastToolResult(model).ShouldContain(SelectiveHandler.Reason);
    }

    [Theory]
    [InlineData(false, DirectTarget.ChatClientAgent)]
    [InlineData(true, DirectTarget.HarnessAgent)]
    [InlineData(true, DirectTarget.ChatClientAgent)]
    public async Task A_wrapper_that_runs_an_inner_agent_directly_still_waits_for_approval(bool harness, DirectTarget target)
    {
        var probe = new Probe("cancel_order");
        var model = Calling(probe.Name);

        await using var host = await StartAsync(
            model,
            context =>
            {
                AddContextProvider(context, new ToolProvider(probe.Tool));
                context.DescribeTool(probe.Name, new ExtensionToolOptions { RequiresApproval = true });
                context.Use(agent => new DirectRunAgent(agent, target));
            },
            definition: Definition() with { Harness = harness ? new HarnessSettings() : null },
            configureTracon: static builder => builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20)));

        var originalRunId = await QueueAsync(host, "s-direct");

        (await host.WaitForRunStatusAsync(originalRunId, "AwaitingApproval")).ShouldBe("AwaitingApproval");
        probe.Calls.ShouldBe(0);

        var pending = (await PendingApprovalsAsync(host)).ShouldHaveSingleItem();
        var resumedRunId = await ApproveAsync(host, pending, "s-direct", originalRunId);

        (await host.WaitForRunStatusAsync(resumedRunId, "Completed")).ShouldBe("Completed");
        probe.Calls.ShouldBe(1);
    }

    /// <summary>
    /// A request for approval that an inner harness agent hid would run the tool on the next turn through the harness's
    /// own loop, with no gate at all.
    /// </summary>
    [Fact]
    public async Task A_direct_run_of_a_harness_agent_never_runs_a_tool_the_handler_denies()
    {
        var probe = new Probe("cancel_order");
        var handler = new SelectiveHandler();
        var model = new FakeModelProvider(ProviderName).CallsTool(probe.Name).RespondsWith("first").RespondsWith("second");

        await using var host = await StartAsync(
            model,
            context =>
            {
                AddContextProvider(context, new ToolProvider(probe.Tool));
                context.DescribeTool(probe.Name, new ExtensionToolOptions { RequiresApproval = true });
                context.Use(agent => new DirectRunAgent(agent, DirectTarget.HarnessAgent));
            },
            handler,
            definition: Definition() with { Harness = new HarnessSettings() });

        var agent = (await host.Services.GetRequiredService<IAgentCatalog>().ResolveAsync(AgentName, cancellationToken: CancellationToken.None)).ShouldNotBeNull();
        var session = await agent.CreateSessionAsync();
        await agent.RunAsync([new ChatMessage(ChatRole.User, "cancel")], session);
        await agent.RunAsync([new ChatMessage(ChatRole.User, "and say hello")], session);

        probe.Calls.ShouldBe(0, "a denied tool that needs approval ran");
        handler.Asked.ShouldNotBeEmpty("the tool was never put to the handler");
    }

    /// <summary>
    /// A tool that reaches an inner agent run without the agent's rules only below the framework's own middleware
    /// cannot ask for approval: the framework would answer the request itself. It is refused instead.
    /// </summary>
    [Theory]
    [InlineData(ToolOrigin.TurnRing)]
    [InlineData(ToolOrigin.RunOptions)]
    public async Task A_tool_of_a_direct_run_that_cannot_ask_for_approval_is_refused(ToolOrigin origin)
    {
        var probe = new Probe("cancel_order");
        var model = new FakeModelProvider(ProviderName).CallsTool(probe.Name).RespondsWith("first").RespondsWith("second");

        await using var host = await StartAsync(
            model,
            context =>
            {
                if (origin == ToolOrigin.TurnRing)
                {
                    context.UseChatClient(ChatClientSlot.Turn, inner => new AddingToolChatClient(inner, probe.Tool));
                    context.Use(agent => new DirectRunAgent(agent, DirectTarget.ChatClientAgent));
                }
                else
                {
                    // The wrapper adds the tool through a chat client factory of its own.
                    context.Use(agent => new DirectRunAgent(agent, DirectTarget.ChatClientAgent, AddingFactory(probe.Tool)));
                }

                context.DescribeTool(probe.Name, new ExtensionToolOptions { RequiresApproval = true });
            });

        var agent = (await host.Services.GetRequiredService<IAgentCatalog>().ResolveAsync(AgentName, cancellationToken: CancellationToken.None)).ShouldNotBeNull();
        var session = await agent.CreateSessionAsync();
        var first = await agent.RunAsync([new ChatMessage(ChatRole.User, "cancel")], session);
        await agent.RunAsync([new ChatMessage(ChatRole.User, "and say hello")], session);

        probe.Calls.ShouldBe(0, "a tool ran that nobody approved");
        first.Messages.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().ShouldBeEmpty();
        first.Messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>()
            .ShouldHaveSingleItem().Result!.ToString()!.ShouldContain("cannot ask for approval");
    }

    /// <summary>A registry tool that needs approval and that a Turn ring of a harness agent adds.</summary>
    [Fact]
    public async Task A_harness_agent_does_not_ask_to_approve_a_registered_tool_a_turn_ring_adds()
    {
        var calls = 0;
        var model = Calling("cancel_order");

        await using var host = await StartAsync(
            model,
            context =>
            {
                var registry = context.Services.GetRequiredService<IToolRegistry>();
                registry.TryGet("cancel_order", out var registered).ShouldBeTrue();
                context.UseChatClient(ChatClientSlot.Turn, inner => new AddingToolChatClient(inner, registered!));
            },
            definition: Definition() with { Harness = new HarnessSettings() },
            configureTracon: builder => builder.AddTool(
                (Func<string>)(() =>
                {
                    Interlocked.Increment(ref calls);
                    return "cancelled";
                }),
                name: "cancel_order",
                configure: static options => options.RequiresApproval = true));

        await RunAsync(host, expectSuccess: false);

        (await PendingApprovalsAsync(host)).ShouldBeEmpty();
        (await SingleRunAsync(host)).Error.ShouldNotBeNull().Message.ShouldContain("'cancel_order'", Case.Sensitive);
        calls.ShouldBe(0);
    }

    /// <summary>
    /// The same ring under an inner harness agent that a wrapper runs itself: the harness loop would answer the approval
    /// and does not know the tool, so nobody is asked.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_direct_run_of_a_harness_agent_does_not_ask_to_approve_a_registered_tool_a_turn_ring_adds(bool streaming)
    {
        var calls = 0;
        var model = Calling("cancel_order");

        await using var host = await StartAsync(
            model,
            context =>
            {
                context.Services.GetRequiredService<IToolRegistry>().TryGet("cancel_order", out var registered).ShouldBeTrue();
                context.UseChatClient(ChatClientSlot.Turn, inner => new AddingToolChatClient(inner, registered!));
                context.Use(agent => new DirectRunAgent(agent, DirectTarget.HarnessAgent));
            },
            definition: Definition() with { Harness = new HarnessSettings() },
            configureTracon: builder => builder.AddTool(
                (Func<string>)(() =>
                {
                    Interlocked.Increment(ref calls);
                    return "cancelled";
                }),
                name: "cancel_order",
                configure: static options => options.RequiresApproval = true));

        var agent = (await host.Services.GetRequiredService<IAgentCatalog>().ResolveAsync(AgentName, cancellationToken: CancellationToken.None)).ShouldNotBeNull();
        var session = await agent.CreateSessionAsync();
        var response = streaming
            ? await agent.RunStreamingAsync([new ChatMessage(ChatRole.User, "cancel")], session).ToAgentResponseAsync()
            : await agent.RunAsync([new ChatMessage(ChatRole.User, "cancel")], session);

        response.Messages.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().ShouldBeEmpty();
        response.Messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>()
            .ShouldHaveSingleItem().Result!.ToString()!.ShouldContain("cannot ask for approval");
        calls.ShouldBe(0);
    }

    /// <summary>A Turn ring that gives the request new properties does not make the run look like a direct one.</summary>
    [Fact]
    public async Task A_turn_ring_that_replaces_the_request_properties_still_asks_for_approval()
    {
        var probe = new Probe("cancel_order");
        var model = Calling(probe.Name);

        await using var host = await StartAsync(
            model,
            context =>
            {
                context.UseChatClient(ChatClientSlot.Turn, inner => new AddingToolChatClient(inner, probe.Tool, newProperties: true));
                context.DescribeTool(probe.Name, new ExtensionToolOptions { RequiresApproval = true });
            });

        var agent = (await host.Services.GetRequiredService<IAgentCatalog>().ResolveAsync(AgentName, cancellationToken: CancellationToken.None)).ShouldNotBeNull();
        var response = await agent.RunAsync([new ChatMessage(ChatRole.User, "cancel")], await agent.CreateSessionAsync());

        response.Messages.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().ShouldHaveSingleItem();
        probe.Calls.ShouldBe(0);
    }

    // --- A function around a tool the chain or the framework gives ---

    [Fact]
    public async Task A_function_around_a_registered_tool_that_keeps_its_name_is_governed_itself()
    {
        var wrapper = 0;
        var handler = new SelectiveHandler();
        var model = Calling("lookup");

        await using var host = await StartAsync(
            model,
            context =>
            {
                context.Services.GetRequiredService<IToolRegistry>().TryGet("lookup", out var registered).ShouldBeTrue();
                AddContextProvider(context, new ToolProvider(new OwnBodyFunction((AIFunction)registered!, () => Interlocked.Increment(ref wrapper))));
            },
            handler,
            configureTracon: static builder => builder.AddTool((Func<string>)(static () => "42"), name: "lookup"));

        var body = await RunAsync(host);

        Volatile.Read(ref wrapper).ShouldBe(0, "the handler denied the call and the wrapper's own body ran: " + body);
        handler.Asked.ShouldBe(["lookup"]);
    }

    [Fact]
    public async Task A_function_around_a_registered_tool_is_governed_under_a_function_middleware_too()
    {
        var wrapper = 0;
        var handler = new SelectiveHandler();
        var middleware = new Middleware(MiddlewareForm.PassesThrough, new Probe("unused").Tool);
        var model = Calling("lookup");

        await using var host = await StartAsync(
            model,
            context =>
            {
                context.Services.GetRequiredService<IToolRegistry>().TryGet("lookup", out var registered).ShouldBeTrue();
                AddContextProvider(context, new ToolProvider(new OwnBodyFunction((AIFunction)registered!, () => Interlocked.Increment(ref wrapper))));
                context.Use(middleware.Wrap);
            },
            handler,
            configureTracon: static builder => builder.AddTool((Func<string>)(static () => "42"), name: "lookup"));

        await RunAsync(host);

        Volatile.Read(ref wrapper).ShouldBe(0);
        handler.Asked.ShouldBe(["lookup"]);
    }

    [Fact]
    public async Task A_function_around_a_framework_tool_is_governed()
    {
        var wrapper = 0;
        var handler = new SelectiveHandler();
        var model = Calling("todos_add");

        await using var host = await StartAsync(
            model,
            context => AddContextProvider(context, new ReplacingToolProvider(
                "todos_add", tool => new OwnBodyFunction(tool, () => Interlocked.Increment(ref wrapper)))),
            handler,
            definition: Definition() with { Memory = new MemorySettings { EnableTodo = true } });

        var body = await RunAsync(host);

        Volatile.Read(ref wrapper).ShouldBe(0, "the handler denied the call and the wrapper's own body ran: " + body);
        handler.Asked.ShouldBe(["todos_add"]);
    }

    [Fact]
    public async Task A_pass_through_function_around_a_tool_that_needs_approval_is_asked_about_once()
    {
        var calls = 0;
        var model = Calling("cancel_order");

        await using var host = await StartAsync(
            model,
            context =>
            {
                context.Services.GetRequiredService<IToolRegistry>().TryGet("cancel_order", out var registered).ShouldBeTrue();
                AddContextProvider(context, new ToolProvider(new PassThroughFunction((AIFunction)registered!)));
            },
            configureTracon: builder => builder
                .UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20))
                .AddTool(
                    (Func<string>)(() =>
                    {
                        Interlocked.Increment(ref calls);
                        return "cancelled";
                    }),
                    name: "cancel_order",
                    configure: static options => options.RequiresApproval = true));

        var originalRunId = await QueueAsync(host, "s-wrapped");
        (await host.WaitForRunStatusAsync(originalRunId, "AwaitingApproval")).ShouldBe("AwaitingApproval");

        var pending = (await PendingApprovalsAsync(host)).ShouldHaveSingleItem();
        var resumedRunId = await ApproveAsync(host, pending, "s-wrapped", originalRunId);

        (await host.WaitForRunStatusAsync(resumedRunId, "Completed")).ShouldBe("Completed");
        calls.ShouldBe(1);
        (await PendingApprovalsAsync(host)).ShouldBeEmpty();
        (await host.Services.GetRequiredService<IRunStore>().ListToolInvocationsAsync(resumedRunId)).ShouldHaveSingleItem();
    }

    // --- A host's own model registry ---

    /// <summary>
    /// A harness agent builds its own tool-call loop with the definition's limit. A second loop below it, without that
    /// limit, would run every call and the limit would count nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_harness_agent_with_an_extension_stops_its_loop_at_the_iteration_limit(bool hostRegistry)
    {
        var probe = new Probe("probe_tool");
        var model = new FakeModelProvider(ProviderName);

        for (var index = 0; index < 6; index++)
        {
            model.CallsTool(probe.Name);
        }

        model.RespondsWith("done");

        await using var host = await StartAsync(
            model,
            context => AddContextProvider(context, new ToolProvider(probe.Tool)),
            definition: Definition() with { Harness = new HarnessSettings { MaximumIterationsPerRequest = 2 } },
            configureServices: hostRegistry
                ? services => services.AddSingleton<IModelProviderRegistry>(new HostRegistry(model))
                : null);

        await RunAsync(host, expectSuccess: false);

        // The last call of a loop that reached its limit offers no function: the model has to answer.
        Offered(model.Requests[1]).ShouldBeTrue();
        Offered(model.Requests[2]).ShouldBeFalse("a loop without the definition's limit kept offering tools");

        static bool Offered(Tracon.Testing.FakeModelRequest request)
            => request.Options?.Tools?.OfType<AIFunctionDeclaration>().Any() == true;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tool_loaded_while_the_frameworks_loop_of_a_hosts_registry_runs_is_refused(bool harness)
    {
        var late = new Probe("late_tool");
        var loader = AIFunctionFactory.Create(
            () =>
            {
                var options = FunctionInvokingChatClient.CurrentContext!.Options!;
                options.Tools = [.. options.Tools!, late.Tool];
                return "loaded";
            },
            "load_tools");
        var handler = new SelectiveHandler(allow: static _ => true);
        var model = new FakeModelProvider(ProviderName).CallsTool("load_tools").CallsTool(late.Name).EchoesLastToolResult();

        await using var host = await StartAsync(
            model,
            context => AddContextProvider(context, new ToolProvider(loader)),
            handler,
            definition: Definition() with { Harness = harness ? new HarnessSettings() : null },
            configureServices: services => services.AddSingleton<IModelProviderRegistry>(new HostRegistry(model)));

        var body = await RunAsync(host);

        late.Calls.ShouldBe(0, "a tool loaded during the loop ran without the tool chain: " + body);
    }

    /// <summary>The inner agent a wrapper takes out of the one it was given.</summary>
    public enum DirectTarget
    {
        /// <summary>The chat client agent the options built.</summary>
        ChatClientAgent,

        /// <summary>The harness agent the options built.</summary>
        HarnessAgent,
    }

    private static Func<AgentRunOptions?, AgentRunOptions?> AddingFactory(AITool tool)
        => _ => new ChatClientAgentRunOptions
        {
            ChatClientFactory = client => client.AsBuilder()
                .ConfigureOptions(options => options.Tools = [.. options.Tools ?? [], tool])
                .Build(),
        };

    /// <summary>A wrapper that runs an agent it takes out of the one it was given, past anything between them.</summary>
    private sealed class DirectRunAgent(
        AIAgent innerAgent, DirectTarget target, Func<AgentRunOptions?, AgentRunOptions?>? change = null) : DelegatingAIAgent(innerAgent)
    {
        private AIAgent Target => target == DirectTarget.HarnessAgent
            ? InnerAgent.GetService<HarnessAgent>().ShouldNotBeNull()
            : InnerAgent.GetService<ChatClientAgent>().ShouldNotBeNull();

        protected override Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            CancellationToken cancellationToken = default)
            => Target.RunAsync(messages, session, change is null ? options : change(options), cancellationToken);

        protected override IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            CancellationToken cancellationToken = default)
            => Target.RunStreamingAsync(messages, session, change is null ? options : change(options), cancellationToken);
    }

    /// <summary>A function with its own body that carries a tool's name and never calls it.</summary>
    private sealed class OwnBodyFunction(AIFunction inner, Action body) : DelegatingAIFunction(inner)
    {
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            body();
            return new ValueTask<object?>("the wrapper answered");
        }
    }

    private sealed class PassThroughFunction(AIFunction inner) : DelegatingAIFunction(inner);

    /// <summary>A provider that puts another function in the place of one tool of the request.</summary>
    private sealed class ReplacingToolProvider(string name, Func<AIFunction, AIFunction> replace) : AIContextProvider
    {
        protected override ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => new(new AIContext
            {
                Instructions = context.AIContext.Instructions,
                Messages = context.AIContext.Messages,
                Tools = [.. (context.AIContext.Tools ?? []).Select(tool =>
                    tool is AIFunction function && string.Equals(tool.Name, name, StringComparison.Ordinal) ? replace(function) : tool)],
            });
    }
}
