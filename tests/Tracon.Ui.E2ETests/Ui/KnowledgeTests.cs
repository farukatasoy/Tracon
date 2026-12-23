using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.VectorData;
using Microsoft.Playwright;
using Tracon.Tests.Common;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;
using static Tracon.Ui.E2ETests.Infrastructure.UiTestHelpers;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>The knowledge screen and the knowledge collection of the agent editor.</summary>
public sealed class KnowledgeTests(BrowserFixture browsers)
{
    private const string LongSourceId = "guides/policies/2026/refunds-and-returns-for-resellers-and-marketplaces.md";

    [Fact]
    public async Task A_host_without_a_knowledge_base_explains_the_setup_and_offers_no_retry()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.GotoAsync($"{host.UiAddress}/knowledge");

        await Expect(session.Page.GetByText("The knowledge base is not enabled", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(session.Page.GetByTestId("error-retry")).ToHaveCountAsync(0);
        await Expect(session.Page.Locator("[role=alert]")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task A_document_is_uploaded_searched_and_deleted_from_the_console()
    {
        using var vectors = new InMemoryVectorStore();
        await using var host = await StartAsync(vectors);
        await using var session = await Session.OpenAsync(browsers, host);
        var page = session.Page;

        await page.GotoAsync($"{host.UiAddress}/knowledge");

        // No collection yet: the screen offers the upload that creates the first one.
        await page.GetByTestId("knowledge-upload-collection").FillAsync("policies");
        await page.GetByTestId("knowledge-upload-source").FillAsync("refunds");
        await page.GetByTestId("knowledge-upload-text").FillAsync("Refunds are paid within fourteen days.");
        await page.GetByRole(AriaRole.Button, new() { Name = "Upload document", Exact = true }).ClickAsync();

        var collection = page.GetByTestId("knowledge-collection-policies");
        await Expect(collection).ToContainTextAsync("1 source");
        await Expect(page.GetByRole(AriaRole.Cell, new() { Name = "refunds", Exact = true })).ToBeVisibleAsync();

        await page.GetByRole(AriaRole.Tab, new() { Name = "Search", Exact = true }).ClickAsync();
        await page.GetByTestId("knowledge-query").FillAsync("How long does a refund take?");
        await page.GetByRole(AriaRole.Button, new() { Name = "Run search", Exact = true }).ClickAsync();
        await Expect(page.GetByTestId("knowledge-hit-0")).ToContainTextAsync("Refunds are paid within fourteen days.");

        await page.GetByRole(AriaRole.Tab, new() { Name = "Sources", Exact = true }).ClickAsync();
        await page.GetByTestId("knowledge-delete-refunds").ClickAsync();
        await page.GetByTestId("confirm-accept").ClickAsync();

        await Expect(collection).ToHaveCountAsync(0);
        await Expect(page.GetByText("No sources in this collection", new() { Exact = true })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task A_source_whose_identifier_is_a_path_is_deleted_and_fits_a_narrow_screen()
    {
        using var vectors = new InMemoryVectorStore();
        await using var host = await StartAsync(vectors);
        await using var session = await Session.OpenAsync(browsers, host);
        var page = session.Page;

        await page.SetViewportSizeAsync(375, 812);
        await page.GotoAsync($"{host.UiAddress}/knowledge");
        await page.GetByTestId("knowledge-upload-collection").FillAsync("policies");
        await page.GetByTestId("knowledge-upload-source").FillAsync(LongSourceId);
        await page.GetByTestId("knowledge-upload-text").FillAsync("Resellers have thirty days.");
        await page.GetByRole(AriaRole.Button, new() { Name = "Upload document", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Cell, new() { Name = LongSourceId, Exact = true })).ToBeVisibleAsync();

        var overflow = await page.EvaluateAsync<int>("document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.ShouldBeLessThanOrEqualTo(0, "The knowledge screen scrolls sideways at 375px.");

        await page.GetByTestId($"knowledge-delete-{LongSourceId}").ClickAsync();
        await page.GetByTestId("confirm-accept").ClickAsync();

        await Expect(page.GetByTestId("knowledge-collection-policies")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task The_agent_editor_saves_the_knowledge_collection_and_loads_it_again()
    {
        using var vectors = new InMemoryVectorStore();
        await using var host = await StartAsync(vectors);
        await using var session = await Session.OpenAsync(browsers, host);
        var page = session.Page;

        await page.GotoAsync($"{host.UiAddress}/knowledge");
        await page.GetByTestId("knowledge-upload-collection").FillAsync("policies");
        await page.GetByTestId("knowledge-upload-source").FillAsync("refunds");
        await page.GetByTestId("knowledge-upload-text").FillAsync("Refunds are paid within fourteen days.");
        await page.GetByRole(AriaRole.Button, new() { Name = "Upload document", Exact = true }).ClickAsync();
        await Expect(page.GetByTestId("knowledge-collection-policies")).ToBeVisibleAsync();

        await page.GotoAsync($"{host.UiAddress}/agents/new");
        await WaitForDefaultProviderAsync(page);
        await page.GetByTestId("agent-name").FillAsync("policy-agent");
        await page.GetByTestId("agent-model").FillAsync(ScriptedModels.Default);
        await page.GetByLabel("Search a knowledge collection", new() { Exact = true }).CheckAsync();
        await page.GetByTestId("agent-vector-collection").SelectOptionAsync("policies");
        await page.GetByTestId("agent-save").ClickAsync();
        await WaitForAgentSavedAsync(page, "policy-agent", 1);

        await page.GetByRole(AriaRole.Link, new() { Name = "Edit", Exact = true }).ClickAsync();

        await Expect(page.GetByLabel("Search a knowledge collection", new() { Exact = true })).ToBeCheckedAsync();
        await Expect(page.GetByTestId("agent-vector-collection")).ToHaveValueAsync("policies");
    }

    private static Task<UiHost> StartAsync(InMemoryVectorStore vectors)
        => UiHost.StartAsync(
            configureServices: services =>
            {
                services.Configure<TraconKnowledgeOptions>(static options => options.Dimensions = StubEmbeddings.Dimensions);
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new StubEmbeddings());
                services.AddSingleton<VectorStore>(vectors);
            },
            configureTracon: static tracon => tracon.UseVectorDataKnowledgeStore());
}
