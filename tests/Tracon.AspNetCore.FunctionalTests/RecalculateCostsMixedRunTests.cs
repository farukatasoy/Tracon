using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// <c>POST /api/stats/recalculate-costs</c> never re-prices a run whose usage includes another model's tokens, even when
/// nothing of it was priced: its whole usage priced at the run's own model would bill the other model's tokens at the
/// agent's rate, and the written cost is a snapshot that is never corrected.
/// </summary>
/// <remarks>
/// <para>
/// Before this change a run whose models were ALL unpriced was <see cref="PricingSource.Unknown"/>, like an unpriced
/// one-model run, and the endpoint priced its whole usage at <c>runs.model_id</c> as soon as that model got a price. The
/// run's cost now carries a marker (<see cref="RunCost.IncludesOtherModels"/>) the endpoint reads.
/// </para>
/// <para>
/// The mixed run is a real one: an agent on an unpriced model whose <c>search_knowledge</c> query is embedded by an
/// unpriced embedding model. The scenarios cross the HTTP boundary (the endpoint and the tenant of the request), DI (the
/// price catalog the endpoint reads) and the store (the marker is read back from the run row).
/// </para>
/// </remarks>
public sealed class RecalculateCostsMixedRunTests
{
    private const string TenantHeader = "X-Tracon-Tenant";
    private const string ProviderName = "recalculation-model";
    private const string ModelName = "recalculation-1";
    private const string MixedAgent = "mixed-agent";
    private const string PlainAgent = "plain-agent";

    [Fact]
    public async Task A_mixed_run_keeps_its_cost_when_its_model_gets_a_price_and_is_counted_as_skipped()
    {
        var model = new FakeModelProvider(ProviderName)
            .CallsTool("search_knowledge", new { query = "refund policy" }, inputTokens: 10, outputTokens: 5)
            .RespondsWith("mixed answer", inputTokens: 10, outputTokens: 5)
            .RespondsWith("plain answer", inputTokens: 10, outputTokens: 5);

        await using var host = await StartAsync(model);

        await RunAsync(host, MixedAgent, tenant: null);
        await RunAsync(host, PlainAgent, tenant: null);

        var mixed = await SingleRunAsync(host, MixedAgent, "default");
        var plain = await SingleRunAsync(host, PlainAgent, "default");

        mixed.Cost.ShouldNotBeNull().Source.ShouldBe(PricingSource.Unknown);
        mixed.Cost.IncludesOtherModels.ShouldBe(true);
        plain.Cost.ShouldNotBeNull().Source.ShouldBe(PricingSource.Unknown);
        plain.Cost.IncludesOtherModels.ShouldBe(false);

        // The agent's model gets a price after the runs were recorded.
        model.WithModel(new ModelDescriptor { Name = ModelName, InputCostPerMillionTokens = 1000m, OutputCostPerMillionTokens = 2000m });

        var result = await RecalculateAsync(host, tenant: null);

        result.GetProperty("runsSkipped").GetInt64().ShouldBe(1);
        result.GetProperty("runsConsidered").GetInt64().ShouldBe(1);
        result.GetProperty("runsUpdated").GetInt64().ShouldBe(1);

        var mixedAfter = (await SingleRunAsync(host, MixedAgent, "default")).Cost.ShouldNotBeNull();

        mixedAfter.Source.ShouldBe(PricingSource.Unknown, "the embedding's tokens were billed at the agent's rate");
        mixedAfter.Total().ShouldBeNull();
        mixedAfter.IncludesOtherModels.ShouldBe(true);

        // The control: a one-model run is filled in, and keeps its marker.
        var plainAfter = (await SingleRunAsync(host, PlainAgent, "default")).Cost.ShouldNotBeNull();

        plainAfter.Source.ShouldBe(PricingSource.Catalog);
        plainAfter.Total().ShouldBe((10 * 1000m / 1_000_000m) + (5 * 2000m / 1_000_000m));
        plainAfter.IncludesOtherModels.ShouldBe(false);

        // The audit line carries the same count the response does.
        using var audit = await host.Client.GetAsync(new Uri("/tracon/api/audit?entity=runs:*", UriKind.Relative));
        var entry = (await TraconTestHost.ReadJsonAsync(audit)).EnumerateArray()
            .Single(static entry => string.Equals(entry.GetProperty("action").GetString(), "stats.recalculate-costs", StringComparison.Ordinal));

        using var after = JsonDocument.Parse(entry.GetProperty("after").GetString()!);

        after.RootElement.GetProperty("skipped").GetInt64().ShouldBe(1);
    }

    [Fact]
    public async Task Each_tenant_skips_only_its_own_mixed_run()
    {
        var model = new FakeModelProvider(ProviderName)
            .CallsTool("search_knowledge", new { query = "refund policy" }, inputTokens: 10, outputTokens: 5)
            .RespondsWith("first answer", inputTokens: 10, outputTokens: 5)
            .CallsTool("search_knowledge", new { query = "refund policy" }, inputTokens: 10, outputTokens: 5)
            .RespondsWith("second answer", inputTokens: 10, outputTokens: 5);

        await using var host = await StartAsync(model);

        await RunAsync(host, MixedAgent, tenant: "tenant-b");
        await RunAsync(host, MixedAgent, tenant: "tenant-c");

        model.WithModel(new ModelDescriptor { Name = ModelName, InputCostPerMillionTokens = 1000m, OutputCostPerMillionTokens = 2000m });

        var resultB = await RecalculateAsync(host, tenant: "tenant-b");

        resultB.GetProperty("runsSkipped").GetInt64().ShouldBe(1, "tenant-b sees its own mixed run, not tenant-c's");
        resultB.GetProperty("runsConsidered").GetInt64().ShouldBe(0);

        // tenant-b's recalculation wrote nothing to tenant-c's row.
        var runC = await SingleRunAsync(host, MixedAgent, "tenant-c");

        runC.Cost.ShouldNotBeNull().Source.ShouldBe(PricingSource.Unknown);
        runC.Cost.IncludesOtherModels.ShouldBe(true);

        (await RecalculateAsync(host, tenant: "tenant-c")).GetProperty("runsSkipped").GetInt64().ShouldBe(1);
    }

    private static Task<TraconTestHost> StartAsync(FakeModelProvider model)
        => TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                })
                .AddModelProvider(model)
                .AddAgent(new AgentDefinition
                {
                    Name = MixedAgent,
                    Instructions = "Answer from the knowledge base.",
                    Model = new ModelBinding { Provider = ProviderName, Model = ModelName },
                    Memory = new MemorySettings { EnableVectorSearch = true, VectorCollection = "docs" },
                    Origin = AgentDefinitionOrigin.Code,
                })
                .AddAgent(new AgentDefinition
                {
                    Name = PlainAgent,
                    Instructions = "Answer.",
                    Model = new ModelBinding { Provider = ProviderName, Model = ModelName },
                    Origin = AgentDefinitionOrigin.Code,
                }),
            configureServices: static services =>
            {
                services.Configure<TraconKnowledgeOptions>(static options => options.Dimensions = 3);
                services.AddSingleton<IVectorSearchStore>(new CountingKnowledgeStore());

                // An embedding model no price covers.
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new CountingEmbeddings
                {
                    InputTokens = 100,
                    Metadata = new EmbeddingGeneratorMetadata("embedder", providerUri: null, defaultModelId: "embed-1"),
                });
            });

    private static async Task RunAsync(TraconTestHost host, string agent, string? tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{agent}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "what is the refund policy?" }),
        };

        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }

        using var response = await host.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> RecalculateAsync(TraconTestHost host, string? tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/stats/recalculate-costs", UriKind.Relative));

        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }

        using var response = await host.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        return await TraconTestHost.ReadJsonAsync(response);
    }

    private static async Task<RunRecord> SingleRunAsync(TraconTestHost host, string agent, string tenant)
    {
        using (AmbientTenantScope.Begin(tenant))
        {
            return (await host.Services.GetRequiredService<IRunStore>()
                    .QueryRunsAsync(new RunQuery { AgentName = agent }, TestContext.Current.CancellationToken))
                .ShouldHaveSingleItem();
        }
    }
}
