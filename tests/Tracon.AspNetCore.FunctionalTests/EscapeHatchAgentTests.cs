using System.ComponentModel;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The recipes by which a consumer's code reaches a framework feature that Tracon does not model on an agent of the
/// catalog. Each test runs a recipe on a real host and pins what it does today.
/// </summary>
/// <remarks>
/// <para>
/// Tracon adds no member for these features: the consumer calls Microsoft Agent Framework on the agent the catalog
/// gives. A test here fails when a change of Tracon, or a Microsoft Agent Framework upgrade, changes what such a call
/// does.
/// </para>
/// <para>
/// Every recipe crosses the DI boundary (the catalog builds the agent with its rings and decorators), and most write a
/// run record, so a unit test of one class would not answer any of them. The models are scripted; no test waits for
/// real time.
/// </para>
/// </remarks>
public sealed partial class EscapeHatchAgentTests
{
    private const string ProviderName = "escape-model";
    private const string AgentName = "escape-agent";
    private const string TenantHeader = "X-Tracon-Tenant";

    private static readonly ModelBinding Binding = new() { Provider = ProviderName, Model = "escape-1" };

    // --- A typed result: AIAgent.RunAsync<T> ---

    [Fact]
    public async Task A_definition_agent_returns_a_typed_result_and_records_one_run()
    {
        var model = new FakeModelProvider(ProviderName).RespondsWith("""{"number":"A-1","total":12.5}""");

        await using var host = await StartAsync(model, static builder => builder.AddAgent(Definition()));

        var agent = await ResolveAsync(host, AgentName);

        var response = await agent.RunAsync<Invoice>("Extract the invoice.", cancellationToken: TestContext.Current.CancellationToken);

        response.Result.ShouldBe(new Invoice { Number = "A-1", Total = 12.5m });

        var run = (await RunsAsync(host)).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Completed);
        run.AgentName.ShouldBe(AgentName);

        SchemaProperties(model.Requests.ShouldHaveSingleItem().Options).ShouldBe(["number", "total"]);
    }

    [Fact]
    public async Task A_factory_agent_that_declares_its_model_returns_a_typed_result()
    {
        var model = new FakeModelProvider(ProviderName).RespondsWith("""{"number":"B-2","total":3}""");

        await using var host = await StartAsync(
            model,
            static builder => builder.AddAgent(
                AgentName,
                Binding,
                static context => context.ChatClient.AsAIAgent(new ChatClientAgentOptions
                {
                    Name = context.AgentName,
                    ChatOptions = new ChatOptions { Instructions = "Extract invoices." },
                })));

        var agent = await ResolveAsync(host, AgentName);

        var response = await agent.RunAsync<Invoice>("Extract the invoice.", cancellationToken: TestContext.Current.CancellationToken);

        response.Result.ShouldBe(new Invoice { Number = "B-2", Total = 3m });

        var run = (await RunsAsync(host)).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Completed);
        run.ModelId.ShouldBe(Binding.Model);

        SchemaProperties(model.Requests.ShouldHaveSingleItem().Options).ShouldBe(["number", "total"]);
    }

    [Fact]
    public async Task The_type_of_one_call_replaces_the_definitions_response_format_for_that_run_only()
    {
        var model = new FakeModelProvider(ProviderName)
            .RespondsWith("""{"number":"C-3","total":1}""")
            .RespondsWith("""{"sentiment":"good"}""");

        await using var host = await StartAsync(
            model,
            static builder => builder.AddAgent(Definition() with { Model = Binding with { ResponseFormat = SentimentFormat() } }));

        var agent = await ResolveAsync(host, AgentName);

        var typed = await agent.RunAsync<Invoice>("Extract the invoice.", cancellationToken: TestContext.Current.CancellationToken);
        await agent.RunAsync("How was it?", cancellationToken: TestContext.Current.CancellationToken);

        typed.Result.Number.ShouldBe("C-3");
        (await RunsAsync(host)).ShouldAllBe(static run => run.Status == RunStatus.Completed);

        // The typed call asked for the type's schema instead of the definition's; the next call of the same catalog
        // agent asks for the definition's again.
        model.Requests.Select(static request => SchemaProperties(request.Options)).ShouldBe([["number", "total"], ["sentiment"]]);
    }

    /// <summary>
    /// Tracon checks no typed result: the run records what the model said, and the framework deserializes it in the
    /// caller's code, where a wrong answer throws.
    /// </summary>
    [Theory]
    [InlineData("This is not JSON.", typeof(JsonException))]
    [InlineData("""{"number":"A-1"}""", typeof(JsonException))]
    [InlineData("""{"number":"A-1","total":"a lot"}""", typeof(JsonException))]
    [InlineData("", typeof(InvalidOperationException))]
    public async Task A_model_answer_outside_the_type_throws_when_the_result_is_read(string answer, Type exception)
    {
        var model = new FakeModelProvider(ProviderName).RespondsWith(answer);

        await using var host = await StartAsync(model, static builder => builder.AddAgent(Definition()));

        var agent = await ResolveAsync(host, AgentName);

        var response = await agent.RunAsync<Invoice>("Extract the invoice.", cancellationToken: TestContext.Current.CancellationToken);

        Should.Throw(() => { _ = response.Result; }, exception);

        (await RunsAsync(host)).ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Completed);
    }

    /// <summary>
    /// The framework reads the typed result from all the text of the response, so text that a model writes before it
    /// calls a tool breaks the result of an otherwise good answer.
    /// </summary>
    [Fact]
    public async Task Text_before_a_tool_call_makes_the_typed_result_unreadable()
    {
        var model = new TurnsModelProvider(
            ProviderName,
            [new TextContent("Let me look it up. "), new FunctionCallContent("call-1", "lookup")],
            [new TextContent("""{"number":"A-1","total":1}""")]);

        await using var host = await StartAsync(
            model,
            static builder => builder
                .AddTool((Func<string>)(static () => "found"), name: "lookup")
                .AddAgent(Definition() with { ToolNames = ["lookup"] }));

        var agent = await ResolveAsync(host, AgentName);

        var response = await agent.RunAsync<Invoice>("Extract the invoice.", cancellationToken: TestContext.Current.CancellationToken);

        response.Text.ShouldStartWith("Let me look it up.");
        Should.Throw<JsonException>(() => { _ = response.Result; });
        (await RunsAsync(host)).ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Completed);
    }

    [Fact]
    public async Task A_cancelled_typed_call_records_a_cancelled_run()
    {
        var model = new HangingModelProvider(ProviderName, respectsCancellation: true);

        await using var host = await StartAsync(model, static builder => builder.AddAgent(Definition()));

        var agent = await ResolveAsync(host, AgentName);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var call = agent.RunAsync<Invoice>("Extract the invoice.", cancellationToken: caller.Token);
        await model.Started.WaitAsync(TestContext.Current.CancellationToken);
        await caller.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => call);
        (await RunsAsync(host)).ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Canceled);
    }

    // --- The agent as a chat client: AIAgent.AsIChatClient ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_catalog_agent_used_as_a_chat_client_records_each_run_in_the_ambient_tenant(bool streaming)
    {
        var model = new FakeModelProvider(ProviderName).EchoesUserMessage();

        await using var host = await StartAsync(model, static builder => builder.AddAgent(Definition()));

        foreach (var tenant in new[] { "tenant-a", "tenant-b" })
        {
            using (AmbientTenantScope.Begin(tenant))
            {
                var chatClient = AsChatClient(await ResolveAsync(host, AgentName));

                var response = streaming
                    ? await chatClient.GetStreamingResponseAsync($"from {tenant}", cancellationToken: TestContext.Current.CancellationToken)
                        .ToChatResponseAsync(TestContext.Current.CancellationToken)
                    : await chatClient.GetResponseAsync($"from {tenant}", cancellationToken: TestContext.Current.CancellationToken);

                response.Text.ShouldBe($"Echo: from {tenant}");
            }
        }

        foreach (var tenant in new[] { "tenant-a", "tenant-b" })
        {
            using (AmbientTenantScope.Begin(tenant))
            {
                var run = (await RunsAsync(host)).ShouldHaveSingleItem();
                run.TenantId.ShouldBe(tenant);
                run.AgentName.ShouldBe(AgentName);
                run.Status.ShouldBe(RunStatus.Completed);
            }
        }
    }

    /// <summary>
    /// The adapter gives the agent the caller's <see cref="ChatOptions"/> as the options of one run, which change no
    /// setting that the definition owns. A library that sets a temperature, or asks for a typed answer through the chat
    /// client, is refused before a run starts.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_chat_client_call_that_sets_a_definition_member_is_refused(bool typed)
    {
        var model = new FakeModelProvider(ProviderName).EchoesUserMessage();

        await using var host = await StartAsync(model, static builder => builder.AddAgent(Definition()));

        var chatClient = AsChatClient(await ResolveAsync(host, AgentName));

        var call = typed
            ? (Task)chatClient.GetResponseAsync<Invoice>("Extract the invoice.", cancellationToken: TestContext.Current.CancellationToken)
            : chatClient.GetResponseAsync("hi", new ChatOptions { Temperature = 0.1f }, TestContext.Current.CancellationToken);

        var refused = await Should.ThrowAsync<ArgumentException>(() => call);

        refused.Message.ShouldContain(typed ? "ChatOptions.ResponseFormat" : "ChatOptions.Temperature", Case.Sensitive);
        model.Requests.ShouldBeEmpty();
        (await RunsAsync(host)).ShouldBeEmpty();
    }

    // --- The framework's ambient run context ---

    /// <summary>
    /// Run recording hands the agents inside it the framework's own option types, never <see cref="TraconRunOptions"/>:
    /// a plain <see cref="AgentRunOptions"/>, or <see cref="ChatClientAgentRunOptions"/> when the run adds instructions.
    /// Below the wrapper of an agent's extensions it is always <see cref="ChatClientAgentRunOptions"/>. So code that
    /// reads <see cref="AIAgent.CurrentRunContext"/> finds Tracon's run options only in a decorator outside run
    /// recording; a tool reads the run from <see cref="TraconRunContext"/>.
    /// </summary>
    [Theory]
    [InlineData(false, null, typeof(AgentRunOptions), typeof(AgentRunOptions))]
    [InlineData(true, null, typeof(AgentRunOptions), typeof(ChatClientAgentRunOptions))]
    [InlineData(false, "Be brief.", typeof(ChatClientAgentRunOptions), typeof(ChatClientAgentRunOptions))]
    public async Task Inside_run_recording_the_framework_context_never_carries_TraconRunOptions(
        bool withExtension, string? additionalInstructions, Type inDecorator, Type inTool)
    {
        var seen = new ContextSightings();
        var model = new FakeModelProvider(ProviderName).CallsTool("probe").RespondsWith("done");

        await using var host = await StartAsync(
            model,
            builder => builder
                .AddTool(
                    (Func<string>)(() =>
                    {
                        seen.InTool = AIAgent.CurrentRunContext?.RunOptions?.GetType();
                        seen.RunIdInTool = TraconRunContext.CurrentRunId;
                        return "ok";
                    }),
                    name: "probe")
                .AddAgentExtension("plain-extension", static _ => { })
                .AddAgent(Definition() with { ToolNames = ["probe"], ExtensionNames = withExtension ? ["plain-extension"] : [] })
                .AddAgentDecorator(new OptionsProbeDecorator(-1, type => seen.OutsideRecording = type))
                .AddAgentDecorator(new OptionsProbeDecorator(100, type => seen.InsideRecording = type)));

        var agent = await ResolveAsync(host, AgentName);

        await agent.RunAsync(
            "Probe the context.",
            options: new TraconRunOptions { AdditionalInstructions = additionalInstructions },
            cancellationToken: TestContext.Current.CancellationToken);

        var run = (await RunsAsync(host)).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Completed);

        seen.OutsideRecording.ShouldBe(typeof(TraconRunOptions));
        seen.InsideRecording.ShouldBe(inDecorator);
        seen.InTool.ShouldBe(inTool);
        seen.RunIdInTool.ShouldBe(run.Id);
    }

    private static Task<TraconTestHost> StartAsync(
        IModelProvider model,
        Action<ITraconBuilder> configure,
        Action<IServiceCollection>? configureServices = null)
        => TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(model);
                configure(builder);
            },
            configureServices: configureServices);

    private static AgentDefinition Definition() => new()
    {
        Name = AgentName,
        Instructions = "Answer briefly.",
        Model = Binding,
    };

    private static AgentResponseFormat SentimentFormat() => new()
    {
        Kind = AgentResponseFormatKind.JsonSchema,
        Schema = JsonDocument.Parse("""{"type":"object","properties":{"sentiment":{"type":"string"}},"required":["sentiment"]}""").RootElement.Clone(),
        SchemaName = "sentiment",
    };

    private static async Task<AIAgent> ResolveAsync(TraconTestHost host, string name)
        => (await host.Services.GetRequiredService<IAgentCatalog>()
            .ResolveAsync(name, cancellationToken: TestContext.Current.CancellationToken))
            .ShouldNotBeNull();

    // MAAI001: AsIChatClient is marked for evaluation only; the recipe under test is the consumer's call to it.
#pragma warning disable MAAI001
    private static IChatClient AsChatClient(AIAgent agent) => agent.AsIChatClient();
#pragma warning restore MAAI001

    /// <summary>The runs the ambient tenant sees.</summary>
    private static async Task<IReadOnlyList<RunRecord>> RunsAsync(TraconTestHost host)
        => await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken);

    private static async Task<HttpResponseMessage> PostRunAsync(TraconTestHost host, AgentRunRequest body, string? tenant = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/agents/{AgentName}/run")
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }

        return await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static List<string> SchemaProperties(ChatOptions? options)
        => options?.ResponseFormat is ChatResponseFormatJson { Schema: { } schema }
            ? [.. schema.GetProperty("properties").EnumerateObject().Select(static property => property.Name)]
            : [];

    [Description("One invoice.")]
    private sealed record Invoice
    {
        public required string Number { get; init; }

        public required decimal Total { get; init; }
    }

    private sealed class ContextSightings
    {
        public Type? InTool { get; set; }

        public Guid? RunIdInTool { get; set; }

        public Type? InsideRecording { get; set; }

        public Type? OutsideRecording { get; set; }
    }

    /// <summary>Records the type of the options the framework context carries while a decorator at its order runs.</summary>
    private sealed class OptionsProbeDecorator(int order, Action<Type?> record) : IAgentDecorator
    {
        public int Order => order;

        public AIAgent Decorate(AIAgent agent, AgentDescriptor descriptor) => new Probe(agent, record);

        private sealed class Probe(AIAgent inner, Action<Type?> record) : DelegatingAIAgent(inner)
        {
            protected override Task<AgentResponse> RunCoreAsync(
                IEnumerable<ChatMessage> messages,
                AgentSession? session = null,
                AgentRunOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                record(CurrentRunContext?.RunOptions?.GetType());
                return base.RunCoreAsync(messages, session, options, cancellationToken);
            }
        }
    }
}
