using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Testing;
using Tracon.Tests.Shared;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;
using static Tracon.Ui.E2ETests.Infrastructure.UiTestHelpers;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The run's signals in the console: citation, hosted tool and context cards on a live turn and on the recorded
/// run, and a running MCP tool's progress.
/// </summary>
public sealed class RunSignalCardTests(BrowserFixture browsers)
{
    private const string Agent = "cited-agent";

    [Fact]
    public async Task A_cited_answer_shows_its_sources_hosted_call_and_context_live_and_on_the_run()
    {
        await using var host = await UiHost.StartAsync(configureTracon: static tracon => tracon
            .AddModelProvider(CitingProvider())
            .AddAgent(new AgentDefinition
            {
                Name = Agent,
                Instructions = "Answer with sources.",
                Model = new ModelBinding { Provider = "citing", Model = "citing-1" },
            }));
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.GotoAsync($"{host.UiAddress}/playground/{Agent}");
        await session.Page.GetByTestId("playground-input").FillAsync("when is the release?");
        await session.Page.GetByTestId("playground-send").ClickAsync();

        await ExpectSignalCardsAsync(session.Page);

        // The live turn also holds what the record does not: the query of the search.
        await Expect(session.Page.GetByTestId("hosted-card")).ToContainTextAsync("release date");

        await session.Page.GetByRole(AriaRole.Link, new() { NameRegex = RunLinkPattern }).First.ClickAsync();

        await ExpectSignalCardsAsync(session.Page);
        await Expect(session.Page.GetByText("release date", new() { Exact = true })).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task A_running_tool_shows_the_progress_its_server_reports()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await ProgressMcpServer.StartAsync();
        server.Work = async call =>
        {
            await call.ReportAsync(2, 8, "indexing 2 of 8");
            await release.Task;

            return "indexed";
        };
        await using var host = await UiHost.StartAsync(
            configureServices: static services =>
                services.Configure<TraconEgressOptions>(static options => options.AllowPrivateNetworkTargets = true),
            configureTracon: static tracon => tracon
                .UseMcp()
                .AddModelProvider(new FakeModelProvider("progress").CallsTool("progress_work").EchoesLastToolResult()));
        await using var session = await Session.OpenAsync(browsers, host);

        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };

        using (var saved = await api.PutAsJsonAsync("api/mcp-servers/progress", new { endpoint = server.Endpoint.ToString(), requiresApproval = false }))
        {
            saved.EnsureSuccessStatusCode();
        }

        using (var refreshed = await api.PostAsync("api/mcp-servers/refresh", content: null))
        {
            refreshed.EnsureSuccessStatusCode();
        }

        using (var agent = await api.PostAsJsonAsync(
                   "api/agents",
                   new
                   {
                       name = "progress-agent",
                       instructions = "Index the documents.",
                       model = new { provider = "progress", model = "progress-1" },
                       toolNames = new[] { "progress_work" },
                   }))
        {
            agent.EnsureSuccessStatusCode();
        }

        await session.Page.GotoAsync($"{host.UiAddress}/playground/progress-agent");
        await session.Page.GetByTestId("playground-input").FillAsync("index");
        await session.Page.GetByTestId("playground-send").ClickAsync();

        // The tool is held until this has been seen.
        var bar = session.Page.GetByRole(AriaRole.Progressbar, new() { Name = "Tool progress", Exact = true });
        await Expect(bar).ToHaveAttributeAsync("aria-valuenow", "2");
        await Expect(bar).ToHaveAttributeAsync("aria-valuemax", "8");
        await Expect(session.Page.GetByTestId("tool-progress")).ToContainTextAsync("indexing 2 of 8");

        release.SetResult();

        await Expect(session.Page.GetByText("indexed").First).ToBeVisibleAsync();
        await Expect(bar).ToHaveCountAsync(0);
    }

    private static async Task ExpectSignalCardsAsync(IPage page)
    {
        var link = page.GetByRole(AriaRole.Link, new() { Name = "Release notes", Exact = true });
        await Expect(link).ToHaveAttributeAsync("href", "https://docs.example.com/");
        await Expect(link).ToHaveAttributeAsync("target", "_blank");
        await Expect(link).ToHaveAttributeAsync("rel", "noopener noreferrer");
        await Expect(link).ToHaveAttributeAsync("referrerpolicy", "no-referrer");

        // The address of the second source is a script: recorded without it, drawn as text.
        var cards = page.GetByTestId("citation-card");
        await Expect(cards).ToHaveCountAsync(2);
        await Expect(cards.Nth(1)).ToContainTextAsync("Not a link");
        await Expect(cards.Nth(1).Locator("a")).ToHaveCountAsync(0);
        await Expect(page.Locator("a[href^='javascript:']")).ToHaveCountAsync(0);

        await Expect(page.GetByTestId("hosted-card")).ToHaveCountAsync(1);
        await Expect(page.GetByTestId("hosted-card")).ToContainTextAsync("Web search");
        await Expect(page.GetByTestId("context-note")).ToContainTextAsync(new Regex("The model saw 1 message\\b", RegexOptions.None, TimeSpan.FromSeconds(1)));
    }

    /// <summary>A model that runs a web search and cites two sources, one of them with an address that is a script.</summary>
    internal static ContentModelProvider CitingProvider() => new(
        [
            new WebSearchToolCallContent("ws-1") { Queries = ["release date"] },
            new WebSearchToolResultContent("ws-1"),
            new TextContent("The release is out.")
            {
                Annotations =
                [
                    new CitationAnnotation { Title = "Release notes", Url = new Uri("https://docs.example.com/notes?sig=SECRET"), ToolName = "web_search" },
                    new CitationAnnotation { Title = "Not a link", Url = new Uri("javascript:alert(document.domain)") },
                ],
            },
        ],
        name: "citing");
}
