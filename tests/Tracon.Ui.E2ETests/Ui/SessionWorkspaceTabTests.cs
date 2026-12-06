using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The Workspace tab of a session: the files its agents wrote, the quota they use, the text of one file and its download.
/// </summary>
/// <remarks>
/// The session is real (a playground run writes it); the listing and the file are answered by <c>RouteAsync</c>, because the
/// echo agent of the host has no file tools. The endpoints themselves are covered by the functional tests; this proves the
/// screen draws what they answer. The empty-state case reads the real endpoint.
/// </remarks>
public sealed class SessionWorkspaceTabTests(BrowserFixture browsers)
{
    /// <summary>A file text that would run a script if the screen drew it as HTML.</summary>
    private const string HostileText = "# Plan\n<b>bold</b>\n<script>window.__pwned = true</script>\n<img src=x onerror=\"window.__pwned = true\">\n";

    private const string ListingBody = """
        {
          "sessionId": "SESSION",
          "files": [
            { "agent": "drafter", "path": "notes/plan.md", "bytes": 120, "updatedAt": "2026-11-13T10:02:00Z" },
            { "agent": "drafter", "path": "outline.md", "bytes": 2048, "updatedAt": "2026-11-13T10:03:00Z" },
            { "agent": "reviewer", "path": "review.md", "bytes": 4096, "updatedAt": "2026-11-13T10:04:00Z" }
          ],
          "totalFiles": 3,
          "usage": {
            "sessionFiles": 3,
            "sessionBytes": 9336,
            "maxSessionBytes": 52428800,
            "tenantBytes": 9336,
            "maxTenantBytes": 524288000,
            "maxFileBytes": 1048576
          }
        }
        """;

    /// <summary>Runs the echo agent once in the playground and returns the id of the session it wrote.</summary>
    private static async Task<string> CreateSessionAsync(Session session, UiHost host)
    {
        await session.Page.GotoAsync($"{host.UiAddress}/playground/support");
        await session.Page.GetByTestId("playground-input").FillAsync("hello");
        await session.Page.GetByTestId("playground-send").ClickAsync();
        await Expect(session.Page.GetByText("Echo:").First).ToBeVisibleAsync();

        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };
        string? id = null;

        // The echo streams before the run ends, and the session row is written with the run.
        await WaitUntil.TrueAsync(
            async () =>
            {
                var sessions = await api.GetFromJsonAsync<JsonElement>("api/sessions");

                if (sessions.GetArrayLength() == 0)
                {
                    return false;
                }

                id = sessions[0].GetProperty("id").GetString();
                return true;
            },
            "the playground run to write its session");

        return id!;
    }

    /// <summary>Answers the listing and the file of the workspace with the fixtures above.</summary>
    private static async Task RouteWorkspaceAsync(IPage page, string sessionId)
    {
        await page.RouteAsync(
            url => new Uri(url).AbsolutePath.EndsWith($"/api/sessions/{sessionId}/workspace", StringComparison.Ordinal),
            route => route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json",
                Body = ListingBody.Replace("SESSION", sessionId, StringComparison.Ordinal),
            }));

        await page.RouteAsync(
            url => new Uri(url).AbsolutePath.EndsWith($"/api/sessions/{sessionId}/workspace/file", StringComparison.Ordinal),
            route => route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "text/plain; charset=utf-8",
                Headers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Content-Disposition"] = "attachment; filename=plan.md",
                    ["X-Content-Type-Options"] = "nosniff",
                },
                BodyBytes = Encoding.UTF8.GetBytes(HostileText),
            }));
    }

    [Fact]
    public async Task The_tab_lists_the_files_by_agent_and_draws_a_file_as_text()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host, locale: "en-US");

        var sessionId = await CreateSessionAsync(session, host);
        await RouteWorkspaceAsync(session.Page, sessionId);

        await session.Page.GotoAsync($"{host.UiAddress}/sessions/{sessionId}");
        await session.Page.GetByRole(AriaRole.Tab, new() { Name = "Workspace", Exact = true }).ClickAsync();

        var files = session.Page.GetByTestId("workspace-file");
        await Expect(files).ToHaveTextAsync(["notes/plan.md", "outline.md", "review.md"]);
        await Expect(session.Page.GetByRole(AriaRole.Cell, new() { Name = "Agent drafter", Exact = true })).ToBeVisibleAsync();
        await Expect(session.Page.GetByRole(AriaRole.Cell, new() { Name = "Agent reviewer", Exact = true })).ToBeVisibleAsync();
        await Expect(session.Page.GetByText("Session quota used", new() { Exact = true })).ToBeVisibleAsync();

        await files.First.ClickAsync();

        // The tags stay text: the view is a <pre>, and no element was made from the file.
        var view = session.Page.Locator("pre").Filter(new() { HasText = "<script>window.__pwned = true</script>" });
        await Expect(view).ToBeVisibleAsync();
        await Expect(session.Page.Locator("main script, main img")).ToHaveCountAsync(0);
        (await session.Page.EvaluateAsync<bool>("() => window.__pwned === true"))
            .ShouldBeFalse("A script held in a workspace file ran in the console.");
    }

    [Fact]
    public async Task Download_saves_the_file_under_its_own_name_with_the_text_the_view_shows()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host, locale: "en-US");

        var sessionId = await CreateSessionAsync(session, host);
        await RouteWorkspaceAsync(session.Page, sessionId);

        await session.Page.GotoAsync($"{host.UiAddress}/sessions/{sessionId}");
        await session.Page.GetByRole(AriaRole.Tab, new() { Name = "Workspace", Exact = true }).ClickAsync();
        await session.Page.GetByTestId("workspace-file").First.ClickAsync();

        var download = await session.Page.RunAndWaitForDownloadAsync(
            () => session.Page.GetByTestId("workspace-download").ClickAsync());

        download.SuggestedFilename.ShouldBe("plan.md");

        await using var stream = await download.CreateReadStreamAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        (await reader.ReadToEndAsync()).ShouldBe(HostileText);
    }

    [Fact]
    public async Task A_session_whose_agent_has_no_workspace_shows_the_empty_state_in_turkish()
    {
        // The real endpoint: the echo agent never wrote a file, so the listing is empty.
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host, locale: "tr-TR");

        var sessionId = await CreateSessionAsync(session, host);

        await session.Page.GotoAsync($"{host.UiAddress}/sessions/{sessionId}");
        // The tab is found by its id, the text by its ASCII start: the test source carries no translated words.
        await Expect(session.Page.Locator("html")).ToHaveAttributeAsync("lang", "tr");
        await session.Page.Locator("[role=tab][id$='-workspace-tab']").ClickAsync();

        await Expect(session.Page.GetByText(new Regex("^Bu oturumun ", RegexOptions.None, TimeSpan.FromSeconds(1))).First).ToBeVisibleAsync();
        await Expect(session.Page.GetByText("This session has no workspace files", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(session.Page.GetByTestId("workspace-file")).ToHaveCountAsync(0);
    }
}
