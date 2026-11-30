using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A voice conversation answers to the rules every other way of starting a run answers to: the registered run authorization
/// handler, the session's owner and the tenant's quota are asked when the conversation starts and before every turn.
/// </summary>
/// <remarks>
/// <para>
/// 🚨 The handshake asks the session gate before the agent is known, because the agent is named by the <c>start</c> frame
/// that follows. Without these questions a caller who may open a conversation could name any agent in it and run it, and no
/// quota applied to a turn at all. The cases read what the HANDLER saw and what REACHED the model and the speech provider,
/// not what the socket answered: a gate that answers and still lets the work through would pass a test that only reads the
/// answer.
/// </para>
/// </remarks>
public sealed class VoiceRunGateTests
{
    private const string Agent = "voice-agent";
    private const string OtherAgent = "other-agent";
    private const string Provider = "gate-script";

    [Fact]
    public async Task The_handler_is_asked_when_the_conversation_starts_and_before_every_turn_with_who_and_what_it_runs()
    {
        var handler = new RecordingHandler();

        await using var host = await StartAsync(handler, Model("One.", "Two."), new StubVoiceProvider(), user: "alice");
        await using var client = await ConnectAsync(host, "lesson-7");

        await StartConversationAsync(client);
        await TalkAsync(client);
        await TalkAsync(client);

        var requests = handler.RunRequests;

        requests.Count.ShouldBe(3, "one question at the start and one before each of the two turns");

        foreach (var request in requests)
        {
            request.Access.ShouldBe(RunAccess.Start);
            request.Channel.ShouldBe(RunChannel.Voice, "the start and every turn say they came over the socket");
            request.AgentName.ShouldBe(Agent);
            request.SessionId.ShouldBe("lesson-7");
            request.TenantId.ShouldBe("default");
            request.UserId.ShouldBe("alice");
        }
    }

    [Fact]
    public async Task The_handler_is_given_the_tenant_of_the_connection_and_not_the_default_one()
    {
        var handler = new RecordingHandler();

        await using var host = await StartAsync(handler, Model("One."), new StubVoiceProvider(), user: "alice");
        await using var client = await ConnectAsync(host, "lesson-7", tenant: "tenant-b");

        await StartConversationAsync(client);
        await TalkAsync(client);

        handler.RunRequests.Select(static request => request.TenantId).Distinct(StringComparer.Ordinal).ShouldBe(["tenant-b"]);
    }

    [Fact]
    public async Task A_refused_agent_stops_the_start_and_nothing_behind_the_gate_is_reached()
    {
        var handler = new RecordingHandler { OnRun = static _ => RunAuthorizationResult.Deny("Not on your plan.") };
        var model = Model("never");
        var voice = new StubVoiceProvider();
        var resolverCalls = 0;

        await using var host = await StartAsync(
            handler,
            model,
            voice,
            resolve: (_, _) =>
            {
                Interlocked.Increment(ref resolverCalls);

                return ValueTask.FromResult<VoiceConnectionSettings?>(null);
            });
        await using var client = await ConnectAsync(host);

        await client.SendControlAsync(new { type = "start", agent = Agent, inputFormat = "pcm16" });

        var frames = new List<VoiceEvent>();

        (await client.WaitForAsync("error", frames)).Text("message").ShouldBe("Not on your plan.");
        frames.ShouldNotContain(static frame => frame.Type == "ready");
        resolverCalls.ShouldBe(0, "the host's own code is not asked about a connection that is turned away");
        model.Requests.ShouldBeEmpty("no run starts");
        voice.Spoken.ShouldBeEmpty("nothing is said");

        (await WaitForRecordAsync(host)).EndReason.ShouldBe(VoiceSessionEndReason.Error);
    }

    [Fact]
    public async Task A_caller_who_may_open_a_conversation_cannot_run_another_agent_over_it()
    {
        // The case that was measured on a real host: the handshake let the caller in, the `start` frame named any agent, and
        // the agent ran.
        var handler = new RecordingHandler
        {
            OnRun = static request => string.Equals(request.AgentName, Agent, StringComparison.Ordinal)
                ? RunAuthorizationResult.Allow()
                : RunAuthorizationResult.Deny("That agent is not yours."),
        };

        var model = Model("never");

        await using var host = await StartAsync(handler, model, new StubVoiceProvider());
        await using var client = await ConnectAsync(host);

        await client.SendControlAsync(new { type = "start", agent = OtherAgent, inputFormat = "pcm16" });

        var frames = new List<VoiceEvent>();

        (await client.WaitForAsync("error", frames)).Text("message").ShouldBe("That agent is not yours.");
        frames.ShouldNotContain(static frame => frame.Type == "ready");
        model.Requests.ShouldBeEmpty();
        handler.RunRequests.ShouldHaveSingleItem().AgentName.ShouldBe(OtherAgent);
    }

    [Fact]
    public async Task A_handler_that_throws_refuses_the_start_with_a_fixed_text()
    {
        var handler = new RecordingHandler { OnRun = static _ => throw new InvalidOperationException("policy-store-secret-detail") };
        var model = Model("never");

        await using var host = await StartAsync(handler, model, new StubVoiceProvider());
        await using var client = await ConnectAsync(host);

        await client.SendControlAsync(new { type = "start", agent = Agent, inputFormat = "pcm16" });

        var frames = new List<VoiceEvent>();
        var error = await client.WaitForAsync("error", frames);

        error.Text("message").ShouldBe("The run authorization check failed. Retry the request.");
        error.Text("message")!.ShouldNotContain("policy-store-secret-detail");
        frames.ShouldNotContain(static frame => frame.Type == "ready");
        model.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_turn_refused_after_the_conversation_began_runs_nothing_and_the_conversation_goes_on()
    {
        var allowed = true;
        var handler = new RecordingHandler
        {
            OnRun = _ => Volatile.Read(ref allowed) ? RunAuthorizationResult.Allow() : RunAuthorizationResult.Deny("The plan ended."),
        };

        var model = Model("One.", "Two.");
        var voice = new StubVoiceProvider();

        await using var host = await StartAsync(handler, model, voice);
        await using var client = await ConnectAsync(host);

        await StartConversationAsync(client);
        await TalkAsync(client);

        var heard = voice.ReceivedBytes;

        Volatile.Write(ref allowed, false);

        await client.SendAudioAsync(new byte[1600]);
        await client.SendControlAsync(new { type = "commit" });

        var frames = new List<VoiceEvent>();
        var done = await client.WaitForAsync("done", frames);

        frames.Single(static frame => string.Equals(frame.Type, "error", StringComparison.Ordinal)).Text("message").ShouldBe("The plan ended.");
        frames.ShouldNotContain(static frame => frame.Type == "runStarted");
        frames.ShouldNotContain(static frame => frame.Type == "transcript", "the audio of a refused turn is never transcribed");
        voice.ReceivedBytes.ShouldBe(heard, "no audio reached the transcription provider");
        model.Requests.Count.ShouldBe(1, "the refused turn started no run");
        done.Flag("cancelled").ShouldBe(false);
        done.Json!.Value.GetProperty("turn").GetInt32().ShouldBe(1, "the refused turn is not counted");

        // The refusal ended the turn and nothing else: it is not counted, and the next turn is asked again and runs.
        Volatile.Write(ref allowed, true);

        await client.SendAudioAsync(new byte[3200]);
        await client.SendControlAsync(new { type = "commit" });

        (await client.WaitForAsync("done")).Json!.Value.GetProperty("turn").GetInt32().ShouldBe(2);
        model.Requests.Count.ShouldBe(2);

        // A refusal is the host's answer, not a technical failure: the record does not count it as one.
        await client.SendControlAsync(new { type = "stop" });

        var record = await WaitForRecordAsync(host);

        record.Turns.ShouldBe(2);
        record.FailedTurns.ShouldBe(0, "a refused turn is not a failed one");
    }

    [Fact]
    public async Task A_handler_that_throws_before_a_turn_refuses_that_turn_with_a_fixed_text()
    {
        var failing = false;
        var handler = new RecordingHandler
        {
            OnRun = _ => Volatile.Read(ref failing) ? throw new InvalidOperationException("policy-store-secret-detail") : RunAuthorizationResult.Allow(),
        };

        var model = Model("One.");

        await using var host = await StartAsync(handler, model, new StubVoiceProvider());
        await using var client = await ConnectAsync(host);

        await StartConversationAsync(client);

        Volatile.Write(ref failing, true);

        await client.SendAudioAsync(new byte[3200]);
        await client.SendControlAsync(new { type = "commit" });

        var frames = new List<VoiceEvent>();

        await client.WaitForAsync("done", frames);

        var error = frames.Single(static frame => string.Equals(frame.Type, "error", StringComparison.Ordinal));

        error.Text("message").ShouldBe("The run authorization check failed. Retry the request.");
        error.Text("message")!.ShouldNotContain("policy-store-secret-detail");
        model.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_spent_quota_refuses_the_next_turn_and_a_new_conversation_but_the_open_one_stays_open()
    {
        var model = Model("One.", "Two.");

        await using var host = await StartAsync(handler: null, model, new StubVoiceProvider());

        await host.Services.GetRequiredService<IQuotaStore>().SaveAsync(
            new QuotaDefinition
            {
                Id = Guid.NewGuid(),
                TenantId = host.Services.GetRequiredService<IOptions<TraconOptions>>().Value.DefaultTenantId,
                AgentName = Agent,
                Period = QuotaPeriod.Daily,
                MaxRuns = 1,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            TestContext.Current.CancellationToken);

        await using var client = await ConnectAsync(host, "first");

        await StartConversationAsync(client);
        await TalkAsync(client);

        // The one run the quota allows has run. The turn after it is refused, and the connection is still open.
        await client.SendAudioAsync(new byte[3200]);
        await client.SendControlAsync(new { type = "commit" });

        var frames = new List<VoiceEvent>();

        await client.WaitForAsync("done", frames);

        // The text is the quota's own, the words an HTTP run would answer with, and not the fixed sentence of a failed check.
        frames.Single(static frame => string.Equals(frame.Type, "error", StringComparison.Ordinal)).Text("message")!
            .ShouldContain("quota for", Case.Insensitive);
        frames.ShouldNotContain(static frame => frame.Type == "runStarted");
        model.Requests.Count.ShouldBe(1);

        // A conversation that would only start to be refused is refused at its start.
        await using var second = await ConnectAsync(host, "second");

        await second.SendControlAsync(new { type = "start", agent = Agent, inputFormat = "pcm16" });

        var secondFrames = new List<VoiceEvent>();

        await second.WaitForAsync("error", secondFrames);
        secondFrames.ShouldNotContain(static frame => frame.Type == "ready");
    }

    [Theory]
    [InlineData(false, "an answer")]
    [InlineData(true, "Quota could not be verified.")]
    public async Task A_quota_store_that_fails_follows_the_hosts_choice_and_never_the_exception(bool strict, string expected)
    {
        var failing = false;
        var plan = new FaultPlan
        {
            Fail = call => Volatile.Read(ref failing) && string.Equals(call.Method, nameof(IQuotaStore.GetUsageAsync), StringComparison.Ordinal)
                ? new IOException("quota-database-secret-detail")
                : null,
        };

        var model = Model("an answer");

        await using var host = await StartAsync(
            handler: null,
            model,
            new StubVoiceProvider(),
            configureServices: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IQuotaStore>(_ => FaultProxy<IQuotaStore>.Create(new InMemoryQuotaStore(), plan)));
                services.Configure<TraconQuotaOptions>(options => options.AllowOnStoreFailure = !strict);
            });

        await host.Services.GetRequiredService<IQuotaStore>().SaveAsync(
            new QuotaDefinition
            {
                Id = Guid.NewGuid(),
                TenantId = host.Services.GetRequiredService<IOptions<TraconOptions>>().Value.DefaultTenantId,
                AgentName = Agent,
                Period = QuotaPeriod.Daily,
                MaxRuns = 100,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            TestContext.Current.CancellationToken);

        await using var client = await ConnectAsync(host);

        await StartConversationAsync(client);

        Volatile.Write(ref failing, true);

        await client.SendAudioAsync(new byte[3200]);
        await client.SendControlAsync(new { type = "commit" });

        var frames = new List<VoiceEvent>();

        await client.WaitForAsync("done", frames);

        if (strict)
        {
            frames.Single(static frame => string.Equals(frame.Type, "error", StringComparison.Ordinal)).Text("message").ShouldBe(expected);
            model.Requests.ShouldBeEmpty("a quota that cannot be verified refuses when the host asked it to");
        }
        else
        {
            frames.ShouldNotContain(static frame => string.Equals(frame.Type, "error", StringComparison.Ordinal));
            model.Requests.Count.ShouldBe(1, "a quota that cannot be verified lets the turn run by default");
        }

        frames.SelectMany(static frame => new[] { frame.Json?.ToString() }).ShouldAllBe(static text => text == null || !text.Contains("quota-database-secret-detail", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_session_store_that_fails_during_the_check_refuses_with_a_fixed_text_at_the_start_and_at_a_turn()
    {
        // With ownership on, the check reads the session. A store that throws there reaches the driver's own fail-closed
        // catch: the handler never saw the call, so nothing before it could have turned the exception into a decision.
        var failing = false;
        var plan = new FaultPlan
        {
            Fail = call => Volatile.Read(ref failing) && string.Equals(call.Method, nameof(ISessionStore.GetAsync), StringComparison.Ordinal)
                ? new IOException("session-database-secret-detail")
                : null,
        };

        var model = Model("never");

        await using var host = await StartAsync(
            handler: null,
            model,
            new StubVoiceProvider(),
            user: "alice",
            configureServices: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISessionStore>(_ => FaultProxy<ISessionStore>.Create(new InMemorySessionStore(), plan)));
                services.Configure<TraconSessionOwnershipOptions>(options => options.Enabled = true);
            });

        // A start whose check fails: the conversation never begins.
        await using (var refused = await ConnectAsync(host, "first"))
        {
            Volatile.Write(ref failing, true);

            await refused.SendControlAsync(new { type = "start", agent = Agent, inputFormat = "pcm16" });

            var frames = new List<VoiceEvent>();
            var error = await refused.WaitForAsync("error", frames);

            error.Text("message").ShouldBe("The run authorization check failed. Retry the request.");
            error.Text("message")!.ShouldNotContain("session-database-secret-detail");
            frames.ShouldNotContain(static frame => string.Equals(frame.Type, "ready", StringComparison.Ordinal));
            Volatile.Write(ref failing, false);
        }

        // A turn whose check fails: it runs nothing, and the conversation is still open for the next one.
        await using var client = await ConnectAsync(host, "second");

        await StartConversationAsync(client);

        Volatile.Write(ref failing, true);

        await client.SendAudioAsync(new byte[3200]);
        await client.SendControlAsync(new { type = "commit" });

        var turnFrames = new List<VoiceEvent>();

        await client.WaitForAsync("done", turnFrames);

        turnFrames.Single(static frame => string.Equals(frame.Type, "error", StringComparison.Ordinal)).Text("message")
            .ShouldBe("The run authorization check failed. Retry the request.");
        model.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_blank_agent_name_is_refused_as_a_missing_one_and_the_handler_is_not_asked()
    {
        var handler = new RecordingHandler();

        await using var host = await StartAsync(handler, Model("never"), new StubVoiceProvider());
        await using var client = await ConnectAsync(host);

        await client.SendControlAsync(new { type = "start", agent = "   ", inputFormat = "pcm16" });

        (await client.WaitForAsync("error")).Text("message").ShouldBe("The 'agent' field is required.");
        handler.RunRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Two_conversations_side_by_side_are_each_asked_about_their_own_tenant_and_their_own_caller()
    {
        // The identity is read from the request of the connection, on the socket's own flow, and the turns of two
        // connections interleave: a value kept in a static, a cache or the wrong flow would hand one caller's name to
        // the other's turn. The attribution here reads the connection's own header, so only the right flow gets it right.
        var handler = new RecordingHandler();

        await using var host = await StartAsync(handler, Model("One.", "Two.", "Three.", "Four."), new StubVoiceProvider(), headerIdentity: true);
        await using var alice = await ConnectAsync(host, "alice-session", tenant: "tenant-a", user: "alice");
        await using var bob = await ConnectAsync(host, "bob-session", tenant: "tenant-b", user: "bob");

        await StartConversationAsync(alice);
        await StartConversationAsync(bob);
        await TalkAsync(alice);
        await TalkAsync(bob);
        await TalkAsync(bob);
        await TalkAsync(alice);

        var asked = handler.RunRequests;

        asked.Count.ShouldBe(6, "a start and two turns for each");

        foreach (var request in asked)
        {
            var (tenant, user) = string.Equals(request.SessionId, "alice-session", StringComparison.Ordinal)
                ? ("tenant-a", "alice")
                : ("tenant-b", "bob");

            request.TenantId.ShouldBe(tenant, $"the tenant asked about for {request.SessionId}");
            request.UserId.ShouldBe(user, $"the caller asked about for {request.SessionId}");
        }
    }

    [Fact]
    public async Task An_opening_prompt_is_asked_like_a_turn_and_a_greeting_asks_nothing_more()
    {
        // The start passes and the opening is refused: the conversation is open, the agent said nothing, and it goes on.
        var asked = 0;
        var handler = new RecordingHandler
        {
            OnRun = _ => Interlocked.Increment(ref asked) == 1 ? RunAuthorizationResult.Allow() : RunAuthorizationResult.Deny("No opening for you."),
        };

        var model = Model("never");

        await using var host = await StartAsync(
            handler,
            model,
            new StubVoiceProvider(),
            resolve: static (_, _) => ValueTask.FromResult<VoiceConnectionSettings?>(new VoiceConnectionSettings { OpeningPrompt = "Begin." }));
        await using var client = await ConnectAsync(host);

        await client.SendControlAsync(new { type = "start", agent = Agent, inputFormat = "pcm16" });

        var frames = new List<VoiceEvent>();

        await client.WaitForAsync("ready", frames);
        await client.WaitForAsync("done", frames);

        frames.Single(static frame => string.Equals(frame.Type, "error", StringComparison.Ordinal)).Text("message").ShouldBe("No opening for you.");
        frames.ShouldNotContain(static frame => frame.Type == "runStarted");
        model.Requests.ShouldBeEmpty();

        // A refused opening is the host's answer, not a technical failure.
        await client.SendControlAsync(new { type = "stop" });
        (await WaitForRecordAsync(host)).FailedTurns.ShouldBe(0, "a refused opening is not a failed one");

        // A greeting is not a run: only the start asked.
        var greetingHandler = new RecordingHandler();

        await using var greetingHost = await StartAsync(
            greetingHandler,
            Model("never"),
            new StubVoiceProvider(),
            resolve: static (_, _) => ValueTask.FromResult<VoiceConnectionSettings?>(new VoiceConnectionSettings { Greeting = "Hello." }));
        await using var greeted = await ConnectAsync(greetingHost);

        await greeted.SendControlAsync(new { type = "start", agent = Agent, inputFormat = "pcm16" });
        await greeted.WaitForAsync("done");

        greetingHandler.RunRequests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Without_a_handler_and_without_a_quota_nothing_changes()
    {
        var model = Model("One.");

        await using var host = await StartAsync(handler: null, model, new StubVoiceProvider());
        await using var client = await ConnectAsync(host);

        await StartConversationAsync(client);
        await TalkAsync(client);

        model.Requests.Count.ShouldBe(1);
    }

    private static FakeModelProvider Model(params string[] answers)
        => new FakeModelProvider(Provider).WithModel(new ModelDescriptor { Name = "gate-1" }).RespondsWith(answers);

    private static async Task StartConversationAsync(VoiceConversationClient client)
    {
        await client.SendControlAsync(new { type = "start", agent = Agent, inputFormat = "pcm16" });
        await client.WaitForAsync("ready");
    }

    private static async Task TalkAsync(VoiceConversationClient client)
    {
        await client.SendAudioAsync(new byte[3200]);
        await client.SendControlAsync(new { type = "commit" });
        await client.WaitForAsync("done");
    }

    private static Task<TraconTestHost> StartAsync(
        RecordingHandler? handler,
        FakeModelProvider model,
        StubVoiceProvider voice,
        string? user = null,
        Func<VoiceConnectionRequest, CancellationToken, ValueTask<VoiceConnectionSettings?>>? resolve = null,
        Action<IServiceCollection>? configureServices = null,
        bool headerIdentity = false)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                // The tenant header is read only where tenancy is on; the second tenant of a case is named by it.
                builder.UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                });

                builder
                    .AddModelProvider(model)
                    .AddAgent(Definition(Agent))
                    .AddAgent(Definition(OtherAgent))
                    .UseVoiceConversation(options =>
                    {
                        options.OutputMediaType = "audio/mpeg";
                        options.ResolveConnection = resolve;
                    });
            },
            configureServices: services =>
            {
                services.AddSingleton<ISpeechTranscriber>(voice);
                services.AddSingleton<ISpeechSynthesizer>(voice);
                services.AddHttpContextAccessor();

                if (handler is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton<IRunAuthorizationHandler>(handler));
                }

                if (user is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton<IRunAttributionContext>(new FixedAttribution(user)));
                }

                if (headerIdentity)
                {
                    services.Replace(ServiceDescriptor.Singleton<IRunAttributionContext, HeaderAttribution>());
                }

                configureServices?.Invoke(services);
            });

    private static AgentDefinition Definition(string name)
        => new()
        {
            Name = name,
            Description = "Talks to the customer.",
            Instructions = "Reply briefly.",
            Model = new ModelBinding { Provider = Provider, Model = "gate-1" },
            Origin = AgentDefinitionOrigin.Code,
        };

    private static async Task<VoiceConversationClient> ConnectAsync(
        TraconTestHost host,
        string sessionId = "session-1",
        string? tenant = null,
        string? user = null)
    {
        var socketClient = host.CreateWebSocketClient();
        socketClient.SubProtocols.Add(VoiceConversationProtocol.SubProtocol);

        socketClient.ConfigureRequest = request =>
        {
            if (tenant is not null)
            {
                request.Headers["X-Tracon-Tenant"] = tenant;
            }

            if (user is not null)
            {
                request.Headers["X-Test-User"] = user;
            }
        };

        var socket = await socketClient.ConnectAsync(
            new Uri($"http://localhost/tracon/api/voice/sessions/{sessionId}/stream"),
            TestContext.Current.CancellationToken);

        return new VoiceConversationClient(socket);
    }

    private static async Task<VoiceSessionRecord> WaitForRecordAsync(TraconTestHost host)
    {
        var store = host.Services.GetRequiredService<IVoiceSessionStore>();

        var records = await WaitUntil.ValueAsync(
            async () => await store.QueryAsync("default", new VoiceSessionQuery(), TestContext.Current.CancellationToken),
            static found => found.Count > 0,
            "the conversation record to be written");

        return records.Single();
    }

    /// <summary>Names the caller after the header of the request being served, as a host that reads its own identity does.</summary>
    private sealed class HeaderAttribution(IHttpContextAccessor accessor) : IRunAttributionContext
    {
        public string? UserId => accessor.HttpContext?.Request.Headers["X-Test-User"].ToString() is { Length: > 0 } user ? user : null;

        public IReadOnlyDictionary<string, string>? Labels => null;
    }

    private sealed class FixedAttribution(string userId) : IRunAttributionContext
    {
        public string? UserId { get; } = userId;

        public IReadOnlyDictionary<string, string>? Labels => null;
    }

    private sealed class RecordingHandler : IRunAuthorizationHandler
    {
        private readonly Lock _gate = new();
        private readonly List<RunAuthorizationRequest> _runRequests = [];

        public Func<RunAuthorizationRequest, RunAuthorizationResult>? OnRun { get; set; }

        public IReadOnlyList<RunAuthorizationRequest> RunRequests
        {
            get
            {
                lock (_gate)
                {
                    return [.. _runRequests];
                }
            }
        }

        public ValueTask<RunAuthorizationResult> AuthorizeRunAsync(
            RunAuthorizationRequest request, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _runRequests.Add(request);
            }

            return ValueTask.FromResult(OnRun?.Invoke(request) ?? RunAuthorizationResult.Allow());
        }

        public ValueTask<RunAuthorizationResult> AuthorizeSessionAsync(
            SessionAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(RunAuthorizationResult.Allow());
    }
}
