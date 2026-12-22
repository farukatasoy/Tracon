using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AGUI.Abstractions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tracon.AGUI.FunctionalTests.Infrastructure;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Testing;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>
/// With <see cref="TraconAGUIOptions.SendMessagesSnapshot"/>, a request with no new input returns the thread's
/// conversation as <c>MESSAGES_SNAPSHOT</c>: no run, no model call, and nothing the live stream did not show.
/// </summary>
/// <remarks>
/// The history is read back to a browser through a second door, so the claims are about what is <em>left out</em> and about
/// who may read it. Each crosses the HTTP boundary, the session store, the gates and the history provider.
/// </remarks>
public sealed class AGUIMessagesSnapshotTests
{
    private const string Agent = "snapshot-agent";
    private const string Provider = "snapshot-model";

    private static readonly CancellationToken Cancellation = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reload_gets_the_conversation_with_stable_identities_and_no_run_or_model_call(bool sqlite)
    {
        using var database = new TempSqliteDatabase("agui-snapshot");
        var model = new FakeModelProvider(Provider)
            .CallsTool("lookup", new { id = "ORD-1" })
            .RespondsWith("It shipped.", "You are welcome.");

        await using var host = await StartAsync(model, configureTracon: builder =>
        {
            if (sqlite)
            {
                builder.UseSqlite(database.ConnectionString);
            }
        });

        var first = await host.RunAsync(Agent, AGUIState.With("t-reload", "r1", "where is my order?", """{"s":"STATE-HIDDEN"}""", "CONTEXT-HIDDEN"));
        first.Status.ShouldBe(HttpStatusCode.OK, first.Body);
        var second = await host.RunAsync(Agent, AGUIInputs.User("t-reload", "thanks", "r2"));
        second.Status.ShouldBe(HttpStatusCode.OK, second.Body);

        var runsBefore = await RunCountAsync(host);
        var modelCalls = model.Requests.Count;

        var reload = await host.RunAsync(Agent, Opening("t-reload"));

        reload.Status.ShouldBe(HttpStatusCode.OK, reload.Body);
        reload.Types.ShouldBe(["RUN_STARTED", "MESSAGES_SNAPSHOT", "RUN_FINISHED"]);
        reload.Events.ShouldAllBe(static e => e.RawEvent == null);
        (await RunCountAsync(host)).ShouldBe(runsBefore);
        model.Requests.Count.ShouldBe(modelCalls);

        var messages = Messages(reload);
        messages.Select(static message => message.Role).ShouldBe(["user", "assistant", "tool", "assistant", "user", "assistant"]);
        Text(messages[0]).ShouldBe("where is my order?");
        var call = ((AGUIAssistantMessage)messages[1]).ToolCalls!.ShouldHaveSingleItem();
        call.Function.Name.ShouldBe("lookup");
        call.Function.Arguments.ShouldContain("ORD-1", Case.Sensitive);
        var result = (AGUIToolMessage)messages[2];
        result.ToolCallId.ShouldBe(call.Id);
        result.Content.ToString().ShouldContain("ORD-1 shipped", Case.Sensitive);
        Text(messages[3]).ShouldBe("It shipped.");
        Text(messages[5]).ShouldBe("You are welcome.");

        reload.Body.ShouldNotContain("HIDDEN", Case.Sensitive);
        reload.Body.ShouldNotContain("BEGIN TRACON DOCUMENT", Case.Sensitive);

        messages.Select(static message => message.Id).Distinct(StringComparer.Ordinal).Count().ShouldBe(messages.Count);
        messages.ShouldAllBe(static message => !string.IsNullOrEmpty(message.Id));

        var again = await host.RunAsync(Agent, Opening("t-reload", run: "open-2"));
        Messages(again).Select(static message => message.Id).ShouldBe(messages.Select(static message => message.Id));
    }

    [Fact]
    public async Task Every_message_of_the_snapshot_was_seen_in_the_live_stream_or_sent_by_the_front_end()
    {
        var model = new FakeModelProvider(Provider)
            .CallsTool("lookup", new { id = "ORD-2" })
            .RespondsWith("Found it.", "Bye.");

        await using var host = await StartAsync(model);

        var live = new List<BaseEvent>();
        var sent = new List<string>();

        foreach (var (run, text) in new[] { ("r1", "look it up"), ("r2", "bye") })
        {
            var response = await host.RunAsync(Agent, AGUIState.With("t-diff", run, text, """{"x":1}""", "ctx"));
            response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
            live.AddRange(response.Events);
            sent.Add(text);
        }

        var liveText = live.OfType<TextMessageContentEvent>()
            .GroupBy(static e => e.MessageId, StringComparer.Ordinal)
            .Select(static group => string.Concat(group.Select(static e => e.Delta)))
            .ToHashSet(StringComparer.Ordinal);
        var liveCalls = live.OfType<ToolCallStartEvent>().Select(static e => e.ToolCallId).ToHashSet(StringComparer.Ordinal);
        var liveResults = live.OfType<ToolCallResultEvent>().ToDictionary(static e => e.ToolCallId, static e => e.Content, StringComparer.Ordinal);

        var messages = Messages(await host.RunAsync(Agent, Opening("t-diff")));
        messages.ShouldNotBeEmpty();

        foreach (var message in messages)
        {
            switch (message)
            {
                case AGUIUserMessage user:
                    sent.Contains(Text(user), StringComparer.Ordinal).ShouldBeTrue(Text(user));
                    break;
                case AGUIAssistantMessage assistant:
                    if (!string.IsNullOrEmpty(assistant.Content))
                    {
                        liveText.Contains(assistant.Content).ShouldBeTrue(assistant.Content);
                    }

                    foreach (var call in assistant.ToolCalls ?? [])
                    {
                        liveCalls.Contains(call.Id).ShouldBeTrue(call.Id);
                    }

                    break;
                case AGUIToolMessage tool:
                    liveResults[tool.ToolCallId!].ToString().ShouldBe(tool.Content.ToString());
                    break;
                default:
                    throw new InvalidOperationException($"A '{message.Role}' message was not in the live stream.");
            }
        }
    }

    [Fact]
    public async Task Approval_answers_reasoning_memory_and_stored_documents_are_left_out()
    {
        var model = new FakeModelProvider(Provider).CallsTool("cancel", new { orderId = "ORD-3" }).RespondsWith("Canceled.", "Noted.");

        await using var host = await StartAsync(model);

        var first = await host.RunAsync(Agent, AGUIInputs.User("t-appr", "cancel it", "r1"));
        var interrupt = first.Interrupts.ShouldHaveSingleItem();
        var second = await host.RunAsync(Agent, AGUIInputs.With("t-appr", "r2", [], resume: [AGUIInputs.Resolved(interrupt.Id, new { approved = true, reason = "REASON-HIDDEN" })]));
        second.Status.ShouldBe(HttpStatusCode.OK, second.Body);

        // A document the management API stored in the same thread is not shown either.
        using var management = await host.Client.PostAsync(
            new Uri($"/tracon/api/agents/{Agent}/run", UriKind.Relative),
            new StringContent(
                """{"message":"note this","sessionId":"t-appr","documents":[{"name":"doc","content":"DOC-HIDDEN"}]}""",
                Encoding.UTF8,
                "application/json"),
            Cancellation);
        management.StatusCode.ShouldBe(HttpStatusCode.OK, await management.Content.ReadAsStringAsync(Cancellation));

        var reload = await host.RunAsync(Agent, Opening("t-appr"));
        reload.Body.ShouldNotContain("HIDDEN", Case.Sensitive);

        var messages = Messages(reload);
        var calls = messages.OfType<AGUIAssistantMessage>().SelectMany(static m => m.ToolCalls ?? []).Select(static c => c.Id).ToHashSet(StringComparer.Ordinal);
        var results = messages.OfType<AGUIToolMessage>().ToList();
        results.ShouldNotBeEmpty("the approved call ran");
        results.ShouldAllBe(result => calls.Contains(result.ToolCallId!));
        messages.OfType<AGUIUserMessage>().Select(Text).ShouldBe(["cancel it", "note this"]);
    }

    [Fact]
    public async Task A_context_providers_message_is_left_out_and_the_users_text_stays()
    {
        var model = new FakeModelProvider(Provider).RespondsWith("Sure.", "Sure.");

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
            configureAGUI: static options => options.SendMessagesSnapshot = true);

        (await host.RunAsync(Agent, AGUIInputs.User("t-memory", "remember me", "r1"))).Status.ShouldBe(HttpStatusCode.OK);
        (await AGUIState.HistoryAsync(host, Agent, "t-memory")).ShouldContain(
            static message => message.Text.Contains("MEMORY-HIDDEN", StringComparison.Ordinal),
            "the framework stores what a context provider added");

        var reload = await host.RunAsync(Agent, Opening("t-memory"));

        reload.Types.ShouldBe(["RUN_STARTED", "MESSAGES_SNAPSHOT", "RUN_FINISHED"]);
        reload.Body.ShouldNotContain("MEMORY-HIDDEN", Case.Sensitive);
        Messages(reload).OfType<AGUIUserMessage>().Select(Text).ShouldBe(["remember me"]);
    }

    [Fact]
    public async Task Another_tenants_thread_shows_nothing_and_another_users_thread_is_refused()
    {
        var identity = new SwitchableUser();
        var model = new FakeModelProvider(Provider).RespondsWith("TENANT-A-ANSWER");

        await using var host = await StartAsync(
            model,
            configureTracon: static builder => builder.UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
            }),
            configureServices: services =>
            {
                services.Configure<TraconSessionOwnershipOptions>(static options =>
                {
                    options.Enabled = true;
                    options.RequireAuthenticatedOwner = true;
                });
                services.Replace(ServiceDescriptor.Singleton<IRunAttributionContext>(identity));
            });

        static void TenantA(HttpRequestMessage request) => request.Headers.Add("X-Tracon-Tenant", "tenant-a");
        static void TenantB(HttpRequestMessage request) => request.Headers.Add("X-Tracon-Tenant", "tenant-b");

        identity.User = "ada";
        (await host.RunAsync(Agent, AGUIInputs.User("t-owned", "mine", "r1"), TenantA)).Status.ShouldBe(HttpStatusCode.OK);

        var otherTenant = await host.RunAsync(Agent, Opening("t-owned"), TenantB);
        otherTenant.Status.ShouldBe(HttpStatusCode.OK, otherTenant.Body);
        otherTenant.Types.ShouldBe(["RUN_STARTED", "RUN_FINISHED"]);

        identity.User = "eve";
        var otherUser = await host.RunAsync(Agent, Opening("t-owned"), TenantA);
        otherUser.Status.ShouldBe(HttpStatusCode.Forbidden, otherUser.Body);
        otherUser.Body.ShouldNotContain("TENANT-A-ANSWER", Case.Sensitive);

        identity.User = "ada";
        var owner = await host.RunAsync(Agent, Opening("t-owned"), TenantA);
        owner.Body.ShouldContain("TENANT-A-ANSWER", Case.Sensitive);
    }

    [Fact]
    public async Task A_caller_the_authorization_handler_keeps_from_reading_the_session_gets_no_snapshot()
    {
        var handler = new ReadDenyingHandler();
        var model = new FakeModelProvider(Provider).RespondsWith("SESSION-ANSWER");

        await using var host = await StartAsync(model, configureServices: services => services.AddSingleton<IRunAuthorizationHandler>(handler));

        (await host.RunAsync(Agent, AGUIInputs.User("t-read", "hello", "r1"))).Status.ShouldBe(HttpStatusCode.OK);

        handler.DenyReads = true;
        var denied = await host.RunAsync(Agent, Opening("t-read"));
        denied.Status.ShouldBe(HttpStatusCode.OK, denied.Body);
        denied.Types.ShouldBe(["RUN_STARTED", "RUN_FINISHED"]);

        handler.DenyRuns = true;
        var refused = await host.RunAsync(Agent, Opening("t-read"));
        refused.Status.ShouldBe(HttpStatusCode.Forbidden, refused.Body);
        refused.Body.ShouldNotContain("SESSION-ANSWER", Case.Sensitive);
    }

    [Fact]
    public async Task The_cut_starts_at_a_user_message_and_leaves_no_result_without_its_call()
    {
        var model = new FakeModelProvider(Provider)
            .CallsTool("lookup", new { id = "ORD-4" })
            .RespondsWith("first", "second", "third");

        await using var host = await StartAsync(model, static options => options.MaxSnapshotMessages = 4);

        foreach (var (run, text) in new[] { ("r1", "one"), ("r2", "two") })
        {
            (await host.RunAsync(Agent, AGUIInputs.User("t-cut", text, run))).Status.ShouldBe(HttpStatusCode.OK);
        }

        // Stored: user, call, result, "first", user "two", "second". The last four start at a result; the cut moves on.
        var messages = Messages(await host.RunAsync(Agent, Opening("t-cut")));

        messages.Select(static message => message.Role).ShouldBe(["user", "assistant"]);
        Text(messages[0]).ShouldBe("two");
    }

    [Fact]
    public async Task With_tool_payloads_not_recorded_the_snapshot_carries_none()
    {
        var model = new FakeModelProvider(Provider).CallsTool("lookup", new { id = "ARG-HIDDEN" }).RespondsWith("done");

        await using var host = await StartAsync(
            model,
            configureServices: static services => services.Configure<TraconOptions>(static options => options.RunRecording.RecordToolPayloads = false));

        (await host.RunAsync(Agent, AGUIInputs.User("t-payload", "go", "r1"))).Status.ShouldBe(HttpStatusCode.OK);

        var reload = await host.RunAsync(Agent, Opening("t-payload"));

        reload.Body.ShouldNotContain("ARG-HIDDEN", Case.Sensitive);
        reload.Body.ShouldNotContain("shipped", Case.Sensitive);
        var messages = Messages(reload);
        messages.OfType<AGUIToolMessage>().ShouldHaveSingleItem().Content.ToString().ShouldBeEmpty();
        messages.OfType<AGUIAssistantMessage>().SelectMany(static m => m.ToolCalls ?? []).ShouldHaveSingleItem().Function.Arguments.ShouldBe("{}");
    }

    [Fact]
    public async Task The_content_guard_masks_the_snapshot_as_it_masks_the_record()
    {
        var model = new FakeModelProvider(Provider).RespondsWith("ok");

        await using var host = await StartAsync(model, configureTracon: static builder => builder.AddContentGuard(new CardGuard()));

        (await host.RunAsync(Agent, AGUIInputs.User("t-guard", "my card is CARD-4111", "r1"))).Status.ShouldBe(HttpStatusCode.OK);

        var reload = await host.RunAsync(Agent, Opening("t-guard"));

        reload.Body.ShouldNotContain("CARD-4111", Case.Sensitive);
        Text(Messages(reload)[0]).ShouldBe("my card is [card]");
    }

    [Fact]
    public async Task A_thread_with_no_history_gets_an_empty_run_and_with_the_option_off_the_request_is_still_a_400()
    {
        await using var on = await StartAsync(new FakeModelProvider(Provider).RespondsWith("x"));

        var fresh = await on.RunAsync(Agent, Opening("t-fresh"));
        fresh.Status.ShouldBe(HttpStatusCode.OK, fresh.Body);
        fresh.Types.ShouldBe(["RUN_STARTED", "RUN_FINISHED"]);

        await using var off = await StartAsync(new FakeModelProvider(Provider).RespondsWith("x"), static options => options.SendMessagesSnapshot = false);

        (await off.RunAsync(Agent, Opening("t-fresh"))).Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task With_a_greeting_a_new_thread_is_greeted_and_a_reload_returns_the_conversation()
    {
        await using var host = await StartAsync(
            new FakeModelProvider(Provider).RespondsWith("x"),
            static options => options.ResolveGreeting = static (_, _) => ValueTask.FromResult<string?>("Hello there."));

        var opening = await host.RunAsync(Agent, Opening("t-greet"));
        opening.Text.ShouldBe("Hello there.");
        opening.Types.Contains("MESSAGES_SNAPSHOT", StringComparer.Ordinal).ShouldBeFalse();

        var reload = await host.RunAsync(Agent, Opening("t-greet", run: "open-2"));

        reload.Types.ShouldBe(["RUN_STARTED", "MESSAGES_SNAPSHOT", "RUN_FINISHED"]);
        Text(Messages(reload).ShouldHaveSingleItem()).ShouldBe("Hello there.");
    }

    [Fact]
    public async Task A_history_that_cannot_be_read_answers_an_error_and_no_event()
    {
        var history = new FailingHistory();
        await using var host = await StartAsync(
            new FakeModelProvider(Provider).RespondsWith("x"),
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<ChatHistoryProvider>(history)));

        (await host.RunAsync(Agent, AGUIInputs.User("t-fail", "hello", "r1"))).Status.ShouldBe(HttpStatusCode.OK);

        history.Fail = true;
        var response = await host.RunAsync(Agent, Opening("t-fail"));

        ((int)response.Status).ShouldBeGreaterThanOrEqualTo(500, response.Body);
        response.Events.ShouldBeEmpty();
        response.Body.ShouldNotContain("HISTORY-FAILURE", Case.Sensitive);
    }

    [Fact]
    public async Task A_front_end_that_leaves_while_the_history_is_read_is_not_an_error()
    {
        var history = new FailingHistory();
        await using var host = await StartAsync(
            new FakeModelProvider(Provider).RespondsWith("x"),
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<ChatHistoryProvider>(history)));

        (await host.RunAsync(Agent, AGUIInputs.User("t-leave", "hello", "r1"))).Status.ShouldBe(HttpStatusCode.OK);

        history.Hold = true;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var body = JsonSerializer.Serialize(Opening("t-leave"), AGUIJsonSerializerContext.Default.RunAgentInput);
        var request = host.Client.PostAsync(
            new Uri($"{AGUITestHost.Pattern}/{Agent}", UriKind.Relative),
            new StringContent(body, Encoding.UTF8, "application/json"),
            cancellation.Token);

        await history.Holding.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(async () => await request);
        await history.Released.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        host.Logs.Lines.ShouldAllBe(static line => !line.StartsWith("Error", StringComparison.Ordinal));
    }

    private static Task<AGUITestHost> StartAsync(
        FakeModelProvider model,
        Action<TraconAGUIOptions>? configure = null,
        Action<ITraconBuilder>? configureTracon = null,
        Action<IServiceCollection>? configureServices = null)
        => AGUITestHost.StartAsync(
            builder =>
            {
                configureTracon?.Invoke(builder);
                builder
                    .AddModelProvider(model)
                    .AddTool((Func<string, string>)(static id => $"{id} shipped"), name: "lookup", description: "Looks up an order.")
                    .AddTool(
                        (Func<string, string>)(static orderId => $"{orderId} canceled"),
                        name: "cancel",
                        description: "Cancels.",
                        configure: static options => options.RequiresApproval = true)
                    .AddAgent(TestAgents.Definition(Agent, Provider, "lookup", "cancel"));
            },
            configureServices,
            configureAGUI: options =>
            {
                options.SendMessagesSnapshot = true;
                options.AcceptState = true;
                configure?.Invoke(options);
            });

    private static RunAgentInput Opening(string thread, string run = "open-1") => AGUIInputs.With(thread, run, []);

    private static async Task<int> RunCountAsync(AGUITestHost host)
        => (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery(), Cancellation)).Count;

    private static List<AGUIMessage> Messages(AGUIResponse response)
        => [.. response.Events.OfType<MessagesSnapshotEvent>().ShouldHaveSingleItem().Messages!];

    private static string Text(AGUIMessage message) => message switch
    {
        AGUIUserMessage user => user.Content.IsText ? (string)user.Content.Value! : string.Concat(user.Content.OfType<AGUITextInputContent>().Select(static part => part.Text)),
        AGUIAssistantMessage assistant => assistant.Content ?? string.Empty,
        _ => string.Empty,
    };

    private sealed class MemoryProvider : AIContextProvider
    {
        protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AIContext { Messages = [new ChatMessage(ChatRole.User, "## Memories\nMEMORY-HIDDEN")] });
    }

    private sealed class CardGuard : IContentGuard
    {
        public string Name => "card";

        public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(context.Text.Contains("CARD-4111", StringComparison.Ordinal)
                ? ContentGuardResult.Mask(context.Text.Replace("CARD-4111", "[card]", StringComparison.Ordinal), "card")
                : ContentGuardResult.Allow);
    }

    private sealed class ReadDenyingHandler : IRunAuthorizationHandler
    {
        public bool DenyReads { get; set; }

        public bool DenyRuns { get; set; }

        public ValueTask<RunAuthorizationResult> AuthorizeRunAsync(RunAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(DenyRuns ? RunAuthorizationResult.Deny("no") : RunAuthorizationResult.Allow());

        public ValueTask<RunAuthorizationResult> AuthorizeSessionAsync(SessionAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(DenyReads && request.Access == SessionAccess.Read ? RunAuthorizationResult.Deny("no") : RunAuthorizationResult.Allow());
    }

    private sealed class SwitchableUser : IRunAttributionContext
    {
        public string? User { get; set; }

        public string? UserId => User;

        public IReadOnlyDictionary<string, string>? Labels => null;
    }

    /// <summary>The in-memory history, with a read that can fail or be held until the request is aborted.</summary>
    private sealed class FailingHistory : ChatHistoryProvider
    {
        private readonly InMemoryChatHistoryProvider _inner = new();

        public bool Fail { get; set; }

        public bool Hold { get; set; }

        public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override IReadOnlyList<string> StateKeys => _inner.StateKeys;

        protected override async ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(InvokingContext context, CancellationToken cancellationToken = default)
        {
            if (Fail)
            {
                throw new InvalidOperationException("HISTORY-FAILURE");
            }

            if (Hold)
            {
                Holding.TrySetResult();

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false); // delay: simulated
                }
                finally
                {
                    Released.TrySetResult();
                }
            }

            return _inner.GetMessages(context.Session);
        }

        protected override ValueTask StoreChatHistoryAsync(InvokedContext context, CancellationToken cancellationToken = default)
        {
            var messages = _inner.GetMessages(context.Session);
            messages.AddRange(context.RequestMessages);
            messages.AddRange(context.ResponseMessages ?? []);
            _inner.SetMessages(context.Session, messages);

            return ValueTask.CompletedTask;
        }
    }
}
