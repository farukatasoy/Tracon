using System.Net;
using System.Runtime.CompilerServices;
using AGUI.Abstractions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tracon.AGUI.FunctionalTests.Infrastructure;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Testing;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>
/// What the snapshot does with a history it cannot vouch for, and what a front end that reloads sends next.
/// </summary>
/// <remarks>
/// <para>
/// A history holds what the model was asked. A message a context provider added (a memory, a search result) is told apart
/// only by a mark written when it was stored; where nothing writes the mark, the conversation is not given back at all.
/// </para>
/// <para>
/// A reloaded front end holds the snapshot and sends it back with the next message, so what the snapshot ends with decides
/// what the server takes as new input.
/// </para>
/// </remarks>
public sealed class AGUISnapshotHardeningTests
{
    private const string Agent = "hardened-agent";
    private const string Provider = "hardened-model";
    private const string Unavailable = "tracon.snapshot_unavailable";

    private static readonly CancellationToken Cancellation = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_context_providers_message_never_reaches_the_browser_from_an_agent_with_its_own_client_and_history()
    {
        var model = new FakeModelProvider("own-model").RespondsWith("Sure.");

        // No history provider and no Tracon model pipeline: nothing can mark what the provider adds.
        await using var host = await AGUITestHost.StartAsync(
            builder => builder.AddAgent("own-agent", _ => new ChatClientAgent(
                model.CreateChatClient(new ModelBinding { Provider = "own-model", Model = "own-model-1" }),
                new ChatClientAgentOptions { Name = "own-agent", AIContextProviders = [new MemoryProvider()] })),
            configureAGUI: static options => options.SendMessagesSnapshot = true);

        (await host.RunAsync("own-agent", AGUIInputs.User("t-own", "remember me", "r1"))).Status.ShouldBe(HttpStatusCode.OK);

        var reload = await host.RunAsync("own-agent", Opening("t-own"));

        reload.Status.ShouldBe(HttpStatusCode.OK, reload.Body);
        reload.Body.ShouldNotContain("MEMORY-HIDDEN", Case.Sensitive);
        reload.Types.ShouldBe(["RUN_STARTED", "CUSTOM", "RUN_FINISHED"]);
        reload.Events.OfType<CustomEvent>().Single().Name.ShouldBe(Unavailable);
        host.Logs.Lines.ShouldContain(static line => line.StartsWith("Warning", StringComparison.Ordinal)
            && line.Contains("is not returned", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_history_provider_of_the_hosts_own_gets_no_snapshot()
    {
        var model = new FakeModelProvider(Provider).RespondsWith("Sure.");

        await using var host = await AGUITestHost.StartAsync(
            builder => builder
                .AddModelProvider(model)
                .AddAgent(Agent, services => new ChatClientAgent(
                    services.GetRequiredService<IModelProviderRegistry>()
                        .CreateChatClient(new ModelBinding { Provider = Provider, Model = Provider + "-1" }),
                    new ChatClientAgentOptions
                    {
                        Name = Agent,
                        ChatHistoryProvider = services.GetRequiredService<ChatHistoryProvider>(),
                        AIContextProviders = [new MemoryProvider()],
                    })),
            configureServices: static services => services.Replace(ServiceDescriptor.Singleton<ChatHistoryProvider>(new DroppingHistory())),
            configureAGUI: static options => options.SendMessagesSnapshot = true);

        (await host.RunAsync(Agent, AGUIInputs.User("t-custom", "remember me", "r1"))).Status.ShouldBe(HttpStatusCode.OK);

        var reload = await host.RunAsync(Agent, Opening("t-custom"));

        reload.Body.ShouldNotContain("MEMORY-HIDDEN", Case.Sensitive);
        reload.Types.ShouldBe(["RUN_STARTED", "CUSTOM", "RUN_FINISHED"]);
    }

    [Fact]
    public async Task A_thread_an_agent_wrote_without_marks_is_not_returned_through_another_agent()
    {
        var model = new FakeModelProvider("own-model").RespondsWith("Sure.");

        await using var host = await AGUITestHost.StartAsync(
            builder => builder
                .AddModelProvider(new FakeModelProvider(Provider).RespondsWith("Marked."))
                .AddAgent(TestAgents.Definition(Agent, Provider))
                .AddAgent("own-agent", _ => new ChatClientAgent(
                    model.CreateChatClient(new ModelBinding { Provider = "own-model", Model = "own-model-1" }),
                    new ChatClientAgentOptions { Name = "own-agent", AIContextProviders = [new MemoryProvider()] })),
            configureAGUI: static options => options.SendMessagesSnapshot = true);

        (await host.RunAsync("own-agent", AGUIInputs.User("t-shared", "first", "r1"))).Status.ShouldBe(HttpStatusCode.OK);
        (await host.RunAsync(Agent, AGUIInputs.User("t-shared", "second", "r2"))).Status.ShouldBe(HttpStatusCode.OK);

        var reload = await host.RunAsync(Agent, Opening("t-shared"));

        reload.Body.ShouldNotContain("MEMORY-HIDDEN", Case.Sensitive);
        reload.Types.ShouldBe(["RUN_STARTED", "CUSTOM", "RUN_FINISHED"]);
    }

    [Fact]
    public async Task After_a_reload_a_turn_with_no_visible_answer_is_not_asked_again()
    {
        var model = new ScriptedProvider(Provider, [new TextReasoningContent("REASONING-HIDDEN")], [new TextContent("Welcome.")]);

        await using var host = await AGUITestHost.StartAsync(
            builder => builder.AddModelProvider(model).AddAgent(TestAgents.Definition(Agent, Provider)),
            configureAGUI: static options => options.SendMessagesSnapshot = true);

        (await host.RunAsync(Agent, AGUIInputs.User("t-again", "cancel ORD-1", "r1"))).Status.ShouldBe(HttpStatusCode.OK);

        var next = await ReloadAndSayAsync(host, "t-again", "thanks");

        next.Status.ShouldBe(HttpStatusCode.OK, next.Body);
        model.Requests[^1].Where(static message => message.Role == ChatRole.User).Select(static message => message.Text)
            .ShouldBe(["cancel ORD-1", "thanks"], "the first request is in the history and is not new input again");
        (await AGUIState.HistoryAsync(host, Agent, "t-again")).Count(static message => string.Equals(message.Text, "cancel ORD-1", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_a_reload_a_message_while_an_approval_waits_refuses_the_call_and_asks_nothing_twice(bool sqlite)
    {
        var executions = new StrongBox<int>();
        FakeModelProvider? model = null;
        using var database = new TempSqliteDatabase("agui-wait");

        await using var host = await AGUITestHost.StartAsync(
            builder =>
            {
                model = TestAgents.AddApprovalTool(builder, executions);

                if (sqlite)
                {
                    builder.UseSqlite(database.ConnectionString);
                }
            },
            configureAGUI: static options => options.SendMessagesSnapshot = true);

        var first = await host.RunAsync(TestAgents.Approval, AGUIInputs.User("t-wait", "cancel the order", "r1"));
        var interrupt = first.Interrupts.ShouldHaveSingleItem();

        var next = await ReloadAndSayAsync(host, "t-wait", "thanks", TestAgents.Approval);

        next.Status.ShouldBe(HttpStatusCode.OK, next.Body);
        next.Events.OfType<RunErrorEvent>().ShouldBeEmpty(next.Body);
        executions.Value.ShouldBe(0);
        model!.Requests[^1].Messages.Where(static message => message.Role == ChatRole.User).Select(static message => message.Text)
            .ShouldBe(["cancel the order", "thanks"], "the first request is in the history and is not new input again");

        // The message refused the call, so there is nothing left to answer.
        var resume = AGUIInputs.With("t-wait", "r3", [], resume: [AGUIInputs.Resolved(interrupt.Id, new { approved = true })]);
        (await host.RunAsync(TestAgents.Approval, resume)).Status.ShouldBe(HttpStatusCode.BadRequest);
        executions.Value.ShouldBe(0);
    }

    [Fact]
    public async Task The_snapshot_is_masked_by_a_guard_of_the_agent_it_is_read_with()
    {
        await using var host = await AGUITestHost.StartAsync(
            builder => builder
                .AddModelProvider(new FakeModelProvider(Provider).RespondsWith("ok"))
                .AddAgent(TestAgents.Definition(Agent, Provider))
                .AddContentGuard(new AgentBoundGuard(Agent)),
            configureAGUI: static options => options.SendMessagesSnapshot = true);

        (await host.RunAsync(Agent, AGUIInputs.User("t-bound", "my card is CARD-4111", "r1"))).Status.ShouldBe(HttpStatusCode.OK);

        var reload = await host.RunAsync(Agent, Opening("t-bound"));

        reload.Body.ShouldNotContain("CARD-4111", Case.Sensitive);
        reload.Body.ShouldContain("my card is [card]", Case.Sensitive);
    }

    [Fact]
    public async Task The_snapshot_guards_only_what_it_sends()
    {
        var guard = new CountingGuard();

        await using var host = await AGUITestHost.StartAsync(
            builder => builder
                .AddModelProvider(new FakeModelProvider(Provider).RespondsWith("one", "two", "three"))
                .AddAgent(TestAgents.Definition(Agent, Provider))
                .AddContentGuard(guard),
            configureAGUI: static options =>
            {
                options.SendMessagesSnapshot = true;
                options.MaxSnapshotMessages = 2;
            });

        foreach (var (run, text) in new[] { ("r1", "a"), ("r2", "b"), ("r3", "c") })
        {
            (await host.RunAsync(Agent, AGUIInputs.User("t-count", text, run))).Status.ShouldBe(HttpStatusCode.OK);
        }

        guard.Clear();
        var reload = await host.RunAsync(Agent, Opening("t-count"));

        reload.Events.OfType<MessagesSnapshotEvent>().Single().Messages!.Count.ShouldBe(2);
        guard.Inspected.ShouldBe(["Input:c", "Output:three"], ignoreOrder: true);
    }

    [Fact]
    public async Task System_and_reasoning_content_of_a_history_are_left_out()
    {
        var model = new ScriptedProvider(Provider, [new TextReasoningContent("REASONING-HIDDEN"), new TextContent("Visible answer.")]);

        await using var host = await AGUITestHost.StartAsync(
            builder => builder.AddModelProvider(model).AddAgent(TestAgents.Definition(Agent, Provider)),
            configureAGUI: static options => options.SendMessagesSnapshot = true);

        // A system message can reach the history only from code that runs the agent: the endpoint takes none.
        using (var scope = host.Services.CreateScope())
        {
            var agent = await scope.ServiceProvider.GetRequiredService<IAgentCatalog>().ResolveAsync(Agent, cancellationToken: Cancellation);
            var sessions = scope.ServiceProvider.GetRequiredService<AgentSessionManager>();
            var session = await sessions.GetOrCreateSessionAsync(agent!, "t-system", Cancellation);

            await agent!.RunAsync(
                [new ChatMessage(ChatRole.System, "SYSTEM-HIDDEN"), new ChatMessage(ChatRole.User, "hello")],
                session,
                cancellationToken: Cancellation);
            await sessions.SaveSessionAsync(agent, session, Cancellation);
        }

        var history = await AGUIState.HistoryAsync(host, Agent, "t-system");
        history.ShouldContain(static message => message.Role == ChatRole.System);
        history.SelectMany(static message => message.Contents).OfType<TextReasoningContent>().ShouldNotBeEmpty();

        var reload = await host.RunAsync(Agent, Opening("t-system"));

        reload.Body.ShouldNotContain("HIDDEN", Case.Sensitive);
        reload.Events.OfType<MessagesSnapshotEvent>().Single().Messages!.Select(static message => message.Role)
            .ShouldBe(["user", "assistant"]);
    }

    private static RunAgentInput Opening(string thread) => AGUIInputs.With(thread, "open-1", []);

    /// <summary>Does what a reloaded page does: takes the snapshot, then sends it back with the next message.</summary>
    private static async Task<AGUIResponse> ReloadAndSayAsync(AGUITestHost host, string thread, string text, string agent = Agent)
    {
        var reload = await host.RunAsync(agent, Opening(thread));
        reload.Status.ShouldBe(HttpStatusCode.OK, reload.Body);

        List<AGUIMessage> messages =
        [
            .. reload.Events.OfType<MessagesSnapshotEvent>().SingleOrDefault()?.Messages ?? [],
            AGUIInputs.UserMessage("u-after-reload", text),
        ];

        return await host.RunAsync(agent, AGUIInputs.With(thread, "after-reload", messages));
    }

    private sealed class MemoryProvider : AIContextProvider
    {
        protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AIContext { Messages = [new ChatMessage(ChatRole.User, "## Memories\nMEMORY-HIDDEN")] });
    }

    /// <summary>A history provider of the host's own that keeps the text and the role of a message, and no property.</summary>
    private sealed class DroppingHistory : ChatHistoryProvider
    {
        private readonly InMemoryChatHistoryProvider _inner = new();

        public override IReadOnlyList<string> StateKeys => _inner.StateKeys;

        protected override ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IEnumerable<ChatMessage>>(_inner.GetMessages(context.Session));

        protected override ValueTask StoreChatHistoryAsync(InvokedContext context, CancellationToken cancellationToken = default)
        {
            var messages = _inner.GetMessages(context.Session);
            messages.AddRange(context.RequestMessages.Concat(context.ResponseMessages ?? [])
                .Select(static message => new ChatMessage(message.Role, message.Contents)));
            _inner.SetMessages(context.Session, messages);

            return ValueTask.CompletedTask;
        }
    }

    private sealed class AgentBoundGuard(string agent) : IContentGuard
    {
        public string Name => "bound";

        public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(
                string.Equals(context.AgentName, agent, StringComparison.Ordinal) && context.Text.Contains("CARD-4111", StringComparison.Ordinal)
                    ? ContentGuardResult.Mask(context.Text.Replace("CARD-4111", "[card]", StringComparison.Ordinal), "card")
                    : ContentGuardResult.Allow);
    }

    private sealed class CountingGuard : IContentGuard
    {
        private readonly List<string> _inspected = [];

        public string Name => "counting";

        public IReadOnlyList<string> Inspected
        {
            get
            {
                lock (_inspected)
                {
                    return [.. _inspected];
                }
            }
        }

        public void Clear()
        {
            lock (_inspected)
            {
                _inspected.Clear();
            }
        }

        public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
        {
            lock (_inspected)
            {
                _inspected.Add($"{context.Direction}:{context.Text}");
            }

            return ValueTask.FromResult(ContentGuardResult.Allow);
        }
    }

    /// <summary>A model that answers each call with the next list of contents, and keeps what it was asked.</summary>
    private sealed class ScriptedProvider(string name, params AIContent[][] answers) : IModelProvider
    {
        private readonly List<IReadOnlyList<ChatMessage>> _requests = [];

        public string Name { get; } = name;

        public IReadOnlyList<ModelDescriptor> Models { get; } = [new ModelDescriptor { Name = name + "-1" }];

        public IReadOnlyList<IReadOnlyList<ChatMessage>> Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }

        public IChatClient CreateChatClient(ModelBinding binding) => new Client(this);

        private AIContent[] Next(IEnumerable<ChatMessage> messages)
        {
            lock (_requests)
            {
                _requests.Add([.. messages]);

                return answers[Math.Min(_requests.Count, answers.Length) - 1];
            }
        }

        private sealed class Client(ScriptedProvider owner) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
                => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, owner.Next(messages))));

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.Yield();

                yield return new ChatResponseUpdate(ChatRole.Assistant, owner.Next(messages));
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
            }
        }
    }
}
