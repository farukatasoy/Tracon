using System.Net.Http.Json;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The run detail names the culture a run was requested with, and says nothing for a run that asked for none.
/// </summary>
public sealed class RunCultureTests(BrowserFixture browsers)
{
    [Fact]
    public async Task Run_detail_shows_the_culture_the_run_was_requested_with()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);
        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };

        var withCulture = await RunAsync(api, culture: "tr-TR");
        var without = await RunAsync(api, culture: null);

        await session.Page.GotoAsync($"{host.UiAddress}/runs/{withCulture}");

        await Expect(session.Page.GetByTestId("run-culture")).ToHaveTextAsync("culture tr-TR");

        await session.Page.GotoAsync($"{host.UiAddress}/runs/{without}");

        // The page is loaded before the absence means anything.
        await Expect(session.Page.GetByText("run.completed", new() { Exact = true }).First).ToBeVisibleAsync();
        await Expect(session.Page.GetByTestId("run-culture")).ToHaveCountAsync(0);
    }

    /// <summary>Runs the support agent without streaming and returns the id of the run.</summary>
    private static async Task<string> RunAsync(HttpClient api, string? culture)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/agents/support/run")
        {
            Content = JsonContent.Create(new { message = "where is ORD-7", culture }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        using var response = await api.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();

        return body.GetProperty("runId").GetString()!;
    }
}
