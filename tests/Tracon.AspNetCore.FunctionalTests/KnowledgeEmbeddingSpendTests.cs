using System.Net;
using System.Net.Http.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The tokens a <c>search_knowledge</c> query embeds are the run's tokens on the embedding's own model: they enter the
/// run's usage, its cost at the embedding's price, the tree's token budget and the tenant's quota.
/// </summary>
/// <remarks>
/// <para>
/// Before this change the query's tokens were a line of the tool call with no cost: the embedding generator does not go
/// through the model pipeline, so no budget, quota or cost ever saw them, and a knowledge-heavy agent's budget and quota
/// stayed under its real spend.
/// </para>
/// <para>
/// Each scenario crosses the DI boundary (the meter, the price table and the quota store are the host's), the stream (the
/// run's scope is read in the tool body inside the tool-call loop) and the store (the run row and the quota counter).
/// </para>
/// </remarks>
public sealed class KnowledgeEmbeddingSpendTests
{
    private const string TenantHeader = "X-Tracon-Tenant";
    private const string ProviderName = "knowledge-spend-model";
    private const string ModelName = "knowledge-1";
    private const string AgentName = "knowledge-spend-agent";
    private const string EmbeddingProvider = "embedder";
    private const string EmbeddingModel = "embed-1";

    // Each model turn reports 10 input and 5 output tokens; a run has two turns. The agent's model costs 1000 and 2000 per
    // million tokens, the embedding 100 per million input tokens. One query embeds 100 tokens.
    private const long AgentInput = 2 * 10;
    private const long AgentOutput = 2 * 5;
    private const long EmbeddingTokens = 100;
    private const decimal AgentCost = (AgentInput * 1000m / 1_000_000m) + (AgentOutput * 2000m / 1_000_000m);
    private const decimal EmbeddingCost = EmbeddingTokens * 100m / 1_000_000m;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_query_embedding_enters_the_run_usage_as_input_tokens(bool streaming)
    {
        await using var host = await StartAsync(new CountingEmbeddings { InputTokens = EmbeddingTokens, Metadata = Metadata() });

        await RunAsync(host, streaming);

        var usage = (await SingleRunAsync(host)).Usage.ShouldNotBeNull();

        usage.InputTokens.ShouldBe(AgentInput + EmbeddingTokens);
        usage.OutputTokens.ShouldBe(AgentOutput);
        usage.TotalTokens.ShouldBe(AgentInput + AgentOutput + EmbeddingTokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_embedding_share_is_priced_at_the_embedding_model(bool streaming)
    {
        await using var host = await StartAsync(new CountingEmbeddings { InputTokens = EmbeddingTokens, Metadata = Metadata() });

        await RunAsync(host, streaming);

        var cost = (await SingleRunAsync(host)).Cost.ShouldNotBeNull();

        // At the agent's rate the embedding would add 0.1; at its own it adds 0.01.
        cost.Total().ShouldBe(AgentCost + EmbeddingCost);
        cost.Source.ShouldBe(PricingSource.Catalog);
        cost.IncludesOtherModels.ShouldBe(true, "another model spent part of the run's usage");
        cost.InputPricePerMillionTokens.ShouldBeNull("one rate cannot describe a total two rates produced");
    }

    [Fact]
    public async Task The_quota_counter_includes_the_embedding_tokens()
    {
        await using var host = await StartAsync(new CountingEmbeddings { InputTokens = EmbeddingTokens, Metadata = Metadata() });

        await RunAsync(host, streaming: false);

        var counter = await DailyCounterAsync(host, "default");

        counter.Tokens.ShouldBe(AgentInput + AgentOutput + EmbeddingTokens);
        counter.Cost.ShouldBe(AgentCost + EmbeddingCost);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_token_budget_spent_by_the_embedding_stops_the_next_model_turn(bool streaming)
    {
        // The first turn spends 15 tokens against a cap of 50, so the search runs; its 100 tokens spend the budget, and
        // the second turn is refused before it reaches the provider.
        await using var host = await StartAsync(
            new CountingEmbeddings { InputTokens = EmbeddingTokens, Metadata = Metadata() },
            configureServices: static services =>
                services.Configure<TraconOptions>(static options => options.AgentGraph.MaxTotalTokens = 50));

        await Should.ThrowAsync<TraconRunBudgetExceededException>(() => RunAsync(host, streaming));

        var run = await SingleRunAsync(host);

        run.Status.ShouldBe(RunStatus.Failed);
        run.Usage.ShouldNotBeNull().TotalTokens.ShouldBe(10 + 5 + EmbeddingTokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cost_budget_spent_by_the_embedding_stops_the_next_model_turn(bool streaming)
    {
        // The first turn costs 0.02 against a cap of 0.025, so the search runs; its 0.01 at the embedding's own price
        // spends the budget, and the second turn is refused before it reaches the provider. Without the embedding's
        // price the tree would stand at 0.02 and the run would end with its answer.
        await using var host = await StartAsync(
            new CountingEmbeddings { InputTokens = EmbeddingTokens, Metadata = Metadata() },
            configureServices: static services =>
                services.Configure<TraconOptions>(static options => options.AgentGraph.MaxTotalCost = 0.025m));

        await Should.ThrowAsync<TraconRunBudgetExceededException>(() => RunAsync(host, streaming));

        var run = await SingleRunAsync(host);

        run.Status.ShouldBe(RunStatus.Failed);
        run.Usage.ShouldNotBeNull().TotalTokens.ShouldBe(10 + 5 + EmbeddingTokens);
    }

    [Fact]
    public async Task A_failing_vector_store_still_counts_the_embedding()
    {
        // The provider billed the query before the store failed.
        await using var host = await StartAsync(
            new CountingEmbeddings { InputTokens = EmbeddingTokens, Metadata = Metadata() },
            store: new FailingKnowledgeStore());

        await RunAsync(host, streaming: false);

        var run = await SingleRunAsync(host);

        run.Usage.ShouldNotBeNull().InputTokens.ShouldBe(AgentInput + EmbeddingTokens);
        (await CallsAsync(host, run)).ShouldHaveSingleItem().Succeeded.ShouldBeFalse();
    }

    [Fact]
    public async Task Two_parallel_searches_count_both_embeddings()
    {
        var embeddings = new CountingEmbeddings { InputTokens = EmbeddingTokens, Metadata = Metadata() };
        var model = PricedModel()
            .CallsTools(
                10,
                5,
                ("search_knowledge", new { query = "refund policy" }),
                ("search_knowledge", new { query = "shipping policy" }))
            .EchoesLastToolResult(inputTokens: 10, outputTokens: 5);

        // The two calls of one turn start together.
        await using var host = await StartAsync(embeddings, model: model, concurrentToolCalls: true);

        await RunAsync(host, streaming: false);

        embeddings.Calls.ShouldBe(2);
        (await SingleRunAsync(host)).Usage.ShouldNotBeNull().InputTokens.ShouldBe(AgentInput + (2 * EmbeddingTokens));
    }

    [Fact]
    public async Task Each_tenants_embedding_reaches_its_own_quota_only()
    {
        // The model's script is a queue: a call, its answer, then the same again for the second tenant.
        var model = PricedModel()
            .CallsTool("search_knowledge", new { query = "refund policy" }, inputTokens: 10, outputTokens: 5)
            .RespondsWith("first answer", inputTokens: 10, outputTokens: 5)
            .CallsTool("search_knowledge", new { query = "refund policy" }, inputTokens: 10, outputTokens: 5)
            .RespondsWith("second answer", inputTokens: 10, outputTokens: 5);

        await using var host = await StartAsync(
            new CountingEmbeddings { InputTokens = EmbeddingTokens, Metadata = Metadata() },
            model: model,
            tenancy: true);

        await RunOverHttpAsync(host, "tenant-b");
        await RunOverHttpAsync(host, "tenant-c");

        // Each counter holds one run's spend, its own embedding included: none counts the other tenant's query.
        (await DailyCounterAsync(host, "tenant-b")).Tokens.ShouldBe(AgentInput + AgentOutput + EmbeddingTokens);
        (await DailyCounterAsync(host, "tenant-c")).Tokens.ShouldBe(AgentInput + AgentOutput + EmbeddingTokens);
    }

    [Fact]
    public async Task An_embedding_with_no_known_model_is_counted_and_adds_no_cost()
    {
        await using var host = await StartAsync(new CountingEmbeddings { InputTokens = EmbeddingTokens, Metadata = null });

        await RunAsync(host, streaming: false);

        var run = await SingleRunAsync(host);

        run.Usage.ShouldNotBeNull().InputTokens.ShouldBe(AgentInput + EmbeddingTokens);

        var cost = run.Cost.ShouldNotBeNull();

        cost.Total().ShouldBe(AgentCost, "no price is invented for a model with no name");
        cost.IncludesOtherModels.ShouldBe(true);
    }

    [Fact]
    public async Task A_provider_that_reports_only_the_input_count_is_counted_as_its_total()
    {
        await using var host = await StartAsync(new CountingEmbeddings { InputTokens = EmbeddingTokens, InputOnly = true, Metadata = Metadata() });

        await RunAsync(host, streaming: false);

        (await SingleRunAsync(host)).Usage.ShouldNotBeNull().TotalTokens.ShouldBe(AgentInput + AgentOutput + EmbeddingTokens);
        (await DailyCounterAsync(host, "default")).Tokens.ShouldBe(AgentInput + AgentOutput + EmbeddingTokens);
    }

    [Fact]
    public async Task The_configured_embedding_model_is_the_one_priced()
    {
        // The generator reports a dated name no price covers; the configured name is the price key.
        await using var host = await StartAsync(
            new CountingEmbeddings
            {
                InputTokens = EmbeddingTokens,
                Metadata = new EmbeddingGeneratorMetadata(EmbeddingProvider, providerUri: null, defaultModelId: "embed-1-2026-01-01"),
            },
            configureServices: static services =>
                services.Configure<TraconKnowledgeOptions>(static options => options.EmbeddingModel = EmbeddingModel));

        await RunAsync(host, streaming: false);

        (await SingleRunAsync(host)).Cost.ShouldNotBeNull().Total().ShouldBe(AgentCost + EmbeddingCost);
    }

    [Fact]
    public async Task An_unpriced_embedding_model_is_named_in_the_report_and_the_startup_warning()
    {
        await using var host = await StartAsync(
            new CountingEmbeddings { InputTokens = EmbeddingTokens, Metadata = Metadata() },
            priceEmbedding: false,
            diagnostics: true);

        using var response = await host.Client.GetAsync(new Uri("/tracon/api/diagnostics", UriKind.Relative));
        response.EnsureSuccessStatusCode();

        var unpriced = (await TraconTestHost.ReadJsonAsync(response)).GetProperty("pricing").GetProperty("unpricedModels")
            .EnumerateArray()
            .Select(static model => model.GetString())
            .ToList();

        // The test host's own unpriced catalog model comes first; the embedding model follows the catalog, once.
        unpriced.Last().ShouldBe($"{EmbeddingProvider}/{EmbeddingModel}");
        unpriced.Count(static model => string.Equals(model, $"{EmbeddingProvider}/{EmbeddingModel}", StringComparison.Ordinal)).ShouldBe(1);

        host.Logs.Entries
            .Where(static entry => entry.Contains("search_knowledge queries are counted under", StringComparison.Ordinal))
            .ShouldHaveSingleItem()
            .ShouldContain($"{EmbeddingProvider}/{EmbeddingModel}");
    }

    private static EmbeddingGeneratorMetadata Metadata()
        => new(EmbeddingProvider, providerUri: null, defaultModelId: EmbeddingModel);

    private static FakeModelProvider PricedModel()
        => new FakeModelProvider(ProviderName)
            .WithModel(new ModelDescriptor { Name = ModelName, InputCostPerMillionTokens = 1000m, OutputCostPerMillionTokens = 2000m });

    private static Task<TraconTestHost> StartAsync(
        CountingEmbeddings embeddings,
        IVectorSearchStore? store = null,
        Action<IServiceCollection>? configureServices = null,
        FakeModelProvider? model = null,
        bool tenancy = false,
        bool priceEmbedding = true,
        bool diagnostics = false,
        bool concurrentToolCalls = false)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                if (tenancy)
                {
                    builder.UseTenancy(static options =>
                    {
                        options.Enabled = true;
                        options.AllowHeaderResolution = true;
                    });
                }

                builder
                    .AddModelProvider(model ?? PricedModel()
                        .CallsTool("search_knowledge", new { query = "refund policy" }, inputTokens: 10, outputTokens: 5)
                        .EchoesLastToolResult(inputTokens: 10, outputTokens: 5))
                    .AddAgent(new AgentDefinition
                    {
                        Name = AgentName,
                        Instructions = "Answer from the knowledge base.",
                        Model = new ModelBinding
                        {
                            Provider = ProviderName,
                            Model = ModelName,
                            ToolLoop = new ToolLoopSettings { AllowConcurrentToolCalls = concurrentToolCalls },
                        },
                        Memory = new MemorySettings { EnableVectorSearch = true, VectorCollection = "docs" },
                        Origin = AgentDefinitionOrigin.Code,
                    });
            },
            configureEndpoints: options => options.EnableDiagnosticsEndpoint = diagnostics,
            configureServices: services =>
            {
                services.Configure<TraconKnowledgeOptions>(static options => options.Dimensions = 3);
                services.AddSingleton(store ?? new CountingKnowledgeStore());
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);

                if (priceEmbedding)
                {
                    services.Configure<TraconOptions>(static options =>
                        options.Pricing.Providers[EmbeddingProvider] = new Dictionary<string, ModelPriceOverride>(StringComparer.OrdinalIgnoreCase)
                        {
                            [EmbeddingModel] = new() { InputCostPerMillionTokens = 100m },
                        });
                }

                configureServices?.Invoke(services);
            });

    private static async Task RunAsync(TraconTestHost host, bool streaming)
    {
        var agent = (await host.Services.GetRequiredService<IAgentCatalog>()
                .ResolveAsync(AgentName, cancellationToken: TestContext.Current.CancellationToken))
            .ShouldNotBeNull();

        if (streaming)
        {
            await foreach (var update in agent.RunStreamingAsync("what is the refund policy?", cancellationToken: TestContext.Current.CancellationToken))
            {
                _ = update;
            }

            return;
        }

        await agent.RunAsync("what is the refund policy?", cancellationToken: TestContext.Current.CancellationToken);
    }

    private static async Task RunOverHttpAsync(TraconTestHost host, string tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "what is the refund policy?" }),
        };

        request.Headers.Add(TenantHeader, tenant);

        using var response = await host.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static async Task<RunRecord> SingleRunAsync(TraconTestHost host)
        => (await host.Services.GetRequiredService<IRunStore>()
                .QueryRunsAsync(new RunQuery { AgentName = AgentName }, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

    private static async Task<IReadOnlyList<ToolInvocationRecord>> CallsAsync(TraconTestHost host, RunRecord run)
        => await host.Services.GetRequiredService<IRunStore>().ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken);

    private static async Task<QuotaUsageRecord> DailyCounterAsync(TraconTestHost host, string tenant)
        => (await host.Services.GetRequiredService<IQuotaStore>().GetUsageAsync(
                new QuotaUsageQuery { TenantId = tenant, AgentName = AgentName },
                TestContext.Current.CancellationToken))
            .Single(static record => record.Period == QuotaPeriod.Daily);
}
