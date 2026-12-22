using System.Net;
using System.Runtime.CompilerServices;
using AGUI.Abstractions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Tracon.AGUI.FunctionalTests.Infrastructure;
using Tracon.Testing;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>
/// <c>context</c> and <c>state</c> are given to the agent's own turns and to no other model call the run makes: a context
/// provider's, a content guard's, a response validator's or a loop evaluator's.
/// </summary>
public sealed class AGUITurnDocumentScopeTests
{
    private const string Agent = "scope-agent";
    private const string Provider = "scope-model";
    private const string Aux = "AUX-PROMPT";
    private const string Marker = "-----BEGIN TRACON DOCUMENT-----";

    private static readonly CancellationToken Cancellation = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_context_providers_own_model_call_gets_neither_document()
    {
        var model = new FakeModelProvider(Provider).RespondsWith("ok");

        await using var host = await AGUITestHost.StartAsync(
            builder => builder
                .AddModelProvider(model)
                .AddAgent(Agent, services => new ChatClientAgent(
                    Client(services),
                    new ChatClientAgentOptions
                    {
                        Name = Agent,
                        ChatHistoryProvider = services.GetRequiredService<ChatHistoryProvider>(),
                        AIContextProviders = [new AskingProvider(() => Client(services))],
                    })),
            configureAGUI: static options => options.AcceptState = true);

        await AssertOnlyTheTurnGetsTheDocumentsAsync(host, model);
    }

    [Fact]
    public async Task A_context_provider_that_asks_the_agents_own_client_gets_neither_document()
    {
        var model = new FakeModelProvider(Provider).RespondsWith("ok");

        await using var host = await AGUITestHost.StartAsync(
            builder => builder
                .AddModelProvider(model)
                .AddAgent(Agent, services =>
                {
                    var client = Client(services);

                    return new ChatClientAgent(
                        client,
                        new ChatClientAgentOptions
                        {
                            Name = Agent,
                            ChatHistoryProvider = services.GetRequiredService<ChatHistoryProvider>(),
                            AIContextProviders = [new AskingProvider(() => client)],
                        });
                }),
            configureAGUI: static options => options.AcceptState = true);

        await AssertOnlyTheTurnGetsTheDocumentsAsync(host, model);
    }

    [Fact]
    public async Task A_content_guard_that_asks_a_model_gets_neither_document()
    {
        var model = new FakeModelProvider(Provider).RespondsWith("ok");

        await using var host = await AGUITestHost.StartAsync(
            builder => builder.AddModelProvider(model).AddAgent(TestAgents.Definition(Agent, Provider)),
            configureServices: static services => services.AddSingleton<IContentGuard>(
                static provider => new JudgingGuard(() => Client(provider))),
            configureAGUI: static options => options.AcceptState = true);

        await AssertOnlyTheTurnGetsTheDocumentsAsync(host, model, "judge me");
    }

    [Fact]
    public async Task A_response_validator_that_asks_a_model_gets_neither_document()
    {
        var model = new FakeModelProvider(Provider).RespondsWith("""{"a":1}""", "verdict");
        var definition = TestAgents.Definition(Agent, Provider);

        await using var host = await AGUITestHost.StartAsync(
            builder => builder
                .AddModelProvider(model)
                .AddAgent(definition with { Model = definition.Model! with { ResponseFormat = new AgentResponseFormat { Kind = AgentResponseFormatKind.Json } } }),
            configureServices: static services =>
            {
                services.Configure<TraconStructuredResponseOptions>(static options => options.Enabled = true);
                services.AddSingleton<IStructuredResponseValidator>(static provider => new AskingValidator(() => Client(provider)));
            },
            configureAGUI: static options => options.AcceptState = true);

        await AssertOnlyTheTurnGetsTheDocumentsAsync(host, model);
    }

#pragma warning disable MAAI001 // the harness API is marked "evaluation purposes only"
    [Fact]
    public async Task A_loop_evaluator_that_asks_a_model_gets_neither_document_and_every_iteration_gets_them()
    {
        var model = new FakeModelProvider(Provider).RespondsWith("working", "verdict", "done", "verdict");
        IServiceProvider? services = null;
        var evaluator = new DelegateLoopEvaluator(async (context, cancellationToken) =>
        {
            using var client = Client(services!);
            await client.GetResponseAsync([new ChatMessage(ChatRole.User, Aux)], cancellationToken: cancellationToken);

            return context.Iteration >= 2 ? LoopEvaluation.Stop() : LoopEvaluation.Continue("keep going");
        });

        await using var host = await AGUITestHost.StartAsync(
            builder => builder
                .AddModelProvider(model)
                .AddLoopEvaluator("asks", evaluator)
                .AddAgent(TestAgents.Definition(Agent, Provider) with
                {
                    Harness = new HarnessSettings
                    {
                        Loop = new LoopSettings { Criteria = [new LoopCriterion { Kind = "asks" }], MaxIterations = 4 },
                    },
                }),
            configureAGUI: static options => options.AcceptState = true);

        services = host.Services;

        var response = await host.RunAsync(Agent, AGUIState.With("t-loop", "r1", "go", """{"k":"STATE-LOOP"}""", "CONTEXT-LOOP"));

        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        response.Types[^1].ShouldBe("RUN_FINISHED", response.Body);

        var turns = model.Requests.Where(static request => !IsAux(request.Messages)).ToList();
        turns.Count.ShouldBe(2);
        turns.ShouldAllBe(static request => AGUIState.Documents(request.Messages, "state").Count == 1);
        model.Requests.Where(static request => IsAux(request.Messages)).ToList()
            .ShouldAllBe(static request => !HasDocument(request.Messages));
    }
#pragma warning restore MAAI001

    [Fact]
    public async Task A_fallback_link_receives_each_document_once()
    {
        var fallback = new FakeModelProvider("fallback-model").RespondsWith("from the fallback");
        var definition = TestAgents.Definition(Agent, "broken");

        await using var host = await AGUITestHost.StartAsync(
            builder => builder
                .AddModelProvider(new BrokenProvider("broken"))
                .AddModelProvider(fallback)
                .AddAgent(definition with
                {
                    Model = definition.Model! with { Fallbacks = [new ModelFallback { Provider = "fallback-model", Model = "fallback-1" }] },
                }),
            configureAGUI: static options => options.AcceptState = true);

        var response = await host.RunAsync(Agent, AGUIState.With("t-fallback", "r1", "hi", """{"a":1}""", "shop"));

        response.Text.ShouldBe("from the fallback", response.Body);
        var messages = fallback.Requests.ShouldHaveSingleItem().Messages;
        AGUIState.Documents(messages, "state").Count.ShouldBe(1);
        AGUIState.Documents(messages, "page").Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(256, HttpStatusCode.OK)]
    [InlineData(257, HttpStatusCode.BadRequest)]
    public async Task A_context_takes_a_bounded_number_of_items(int count, HttpStatusCode expected)
    {
        await using var host = await AGUITestHost.StartAsync(TestAgents.AddEcho);

        var input = AGUIInputs.User("t-items", "hi");
        input.Context = [.. Enumerable.Range(0, count).Select(static _ => new AGUIContext { Description = "d", Value = "v" })];

        var response = await host.RunAsync(TestAgents.Echo, input);

        response.Status.ShouldBe(expected, response.Body);
    }

    private static async Task AssertOnlyTheTurnGetsTheDocumentsAsync(AGUITestHost host, FakeModelProvider model, string text = "hello")
    {
        var response = await host.RunAsync(Agent, AGUIState.With("t-scope", "r1", text, """{"k":"STATE-SCOPE"}""", "CONTEXT-SCOPE"));

        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        response.Types[^1].ShouldBe("RUN_FINISHED", response.Body);

        var aux = model.Requests.Where(static request => IsAux(request.Messages)).ToList();
        aux.ShouldNotBeEmpty("the component asked the model");
        aux.ShouldAllBe(static request => !HasDocument(request.Messages));

        model.Requests.Where(static request => !IsAux(request.Messages)).ToList()
            .ShouldContain(static request => AGUIState.Documents(request.Messages, "state").Count == 1
                && AGUIState.Documents(request.Messages, "page").Count == 1);
    }

    private static bool IsAux(IEnumerable<ChatMessage> messages) => messages.Any(static message => string.Equals(message.Text, Aux, StringComparison.Ordinal));

    private static bool HasDocument(IEnumerable<ChatMessage> messages)
        => messages.Any(static message => message.Text.Contains(Marker, StringComparison.Ordinal));

    private static IChatClient Client(IServiceProvider services)
        => services.GetRequiredService<IModelProviderRegistry>()
            .CreateChatClient(new ModelBinding { Provider = Provider, Model = Provider + "-1" });

    private sealed class AskingProvider(Func<IChatClient> client) : AIContextProvider
    {
        protected override async ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default)
        {
            await client().GetResponseAsync([new ChatMessage(ChatRole.User, Aux)], cancellationToken: cancellationToken);

            return new AIContext();
        }
    }

    private sealed class JudgingGuard(Func<IChatClient> client) : IContentGuard
    {
        public string Name => "judging";

        public async ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
        {
            if (string.Equals(context.Text, "judge me", StringComparison.Ordinal))
            {
                await client().GetResponseAsync([new ChatMessage(ChatRole.User, Aux)], cancellationToken: cancellationToken);
            }

            return ContentGuardResult.Allow;
        }
    }

    private sealed class AskingValidator(Func<IChatClient> client) : IStructuredResponseValidator
    {
        public async ValueTask<StructuredResponseValidationResult> ValidateAsync(
            StructuredResponseValidationContext context,
            CancellationToken cancellationToken = default)
        {
            await client().GetResponseAsync([new ChatMessage(ChatRole.User, Aux)], cancellationToken: cancellationToken);

            return StructuredResponseValidationResult.Valid;
        }
    }

    /// <summary>A provider that is down before the first update, so the fallback chain takes over.</summary>
    private sealed class BrokenProvider(string name) : IModelProvider
    {
        public string Name { get; } = name;

        public IReadOnlyList<ModelDescriptor> Models { get; } = [new ModelDescriptor { Name = name + "-1" }];

        public IChatClient CreateChatClient(ModelBinding binding) => new Client();

        private sealed class Client : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
                => throw Outage();

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                Fail();

                yield break;
            }

            private static void Fail() => throw Outage();

            // A status a fallback chain moves on from.
            private static HttpRequestException Outage() => new("down", inner: null, HttpStatusCode.ServiceUnavailable);

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
            }
        }
    }
}
