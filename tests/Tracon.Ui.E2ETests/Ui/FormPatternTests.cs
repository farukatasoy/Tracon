using System.Collections.Concurrent;
using Microsoft.Playwright;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The name rules the console's forms state with <c>pattern</c>. A browser ignores a pattern it cannot compile, without a
/// word, so only a real browser shows that a field refuses what its rule refuses.
/// </summary>
public sealed class FormPatternTests(BrowserFixture browsers)
{
    /// <summary>A space is outside every name rule the console states.</summary>
    private const string Refused = "a b";

    /// <summary>A hyphen and an underscore are inside every one of them.</summary>
    private const string Accepted = "a-b_1";

    [Fact]
    public async Task The_mcp_server_form_does_not_send_a_name_its_pattern_refuses()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);
        var writes = WritesUnder(session.Page, "/api/mcp-servers/");

        await session.Page.GotoAsync($"{host.UiAddress}/mcp");
        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Add server", Exact = true }).ClickAsync();
        await session.Page.GetByPlaceholder("https://mcp.example.com/mcp", new() { Exact = true })
            .FillAsync("https://mcp.sample.test/mcp");

        await RefusesThenSendsAsync(
            session.Page,
            session.Page.GetByPlaceholder("github", new() { Exact = true }),
            session.Page.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }),
            $"/api/mcp-servers/{Accepted}",
            writes);
    }

    [Fact]
    public async Task The_schedule_form_does_not_send_a_name_its_pattern_refuses()
    {
        await using var host = await UiHost.StartAsync(configureTracon: static tracon => tracon.UseScheduling());
        await using var session = await Session.OpenAsync(browsers, host);
        var writes = WritesUnder(session.Page, "/api/schedules/");

        await OpenScheduleFormAsync(session.Page, host);

        await RefusesThenSendsAsync(
            session.Page,
            session.Page.GetByPlaceholder("nightly-report", new() { Exact = true }),
            session.Page.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }),
            $"/api/schedules/{Accepted}",
            writes);
    }

    [Fact]
    public async Task The_schedule_form_does_not_send_a_lane_its_pattern_refuses()
    {
        await using var host = await UiHost.StartAsync(configureTracon: static tracon => tracon.UseScheduling());
        await using var session = await Session.OpenAsync(browsers, host);
        var writes = WritesUnder(session.Page, "/api/schedules/");

        await OpenScheduleFormAsync(session.Page, host);
        await session.Page.GetByPlaceholder("nightly-report", new() { Exact = true }).FillAsync(Accepted);

        await RefusesThenSendsAsync(
            session.Page,
            session.Page.GetByPlaceholder("default", new() { Exact = true }),
            session.Page.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }),
            $"/api/schedules/{Accepted}",
            writes);
    }

    [Fact]
    public async Task The_eval_suite_form_does_not_send_a_name_its_pattern_refuses()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);
        var writes = WritesUnder(session.Page, "/api/evals/");

        await session.Page.GotoAsync($"{host.UiAddress}/evals");
        await session.Page.GetByRole(AriaRole.Button, new() { Name = "New suite", Exact = true }).ClickAsync();
        await session.Page.GetByPlaceholder("customer-support-agent", new() { Exact = true }).FillAsync("support");

        await RefusesThenSendsAsync(
            session.Page,
            session.Page.GetByPlaceholder("customer-support-suite", new() { Exact = true }),
            session.Page.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }),
            $"/api/evals/{Accepted}",
            writes);
    }

    [Fact]
    public async Task The_experiment_form_does_not_send_a_name_its_pattern_refuses()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);
        var writes = WritesUnder(session.Page, "/api/experiments/");

        await session.Page.GotoAsync($"{host.UiAddress}/experiments");
        await session.Page.GetByTestId("new-experiment").ClickAsync();
        await session.Page.GetByTestId("experiment-agent-name").FillAsync("support");

        // Save stays disabled until the weights add up to 100.
        await session.Page.GetByTestId("variant-weight-0").FillAsync("100");

        await RefusesThenSendsAsync(
            session.Page,
            session.Page.GetByTestId("experiment-name"),
            session.Page.GetByTestId("experiment-save"),
            $"/api/experiments/{Accepted}",
            writes);
    }

    private static async Task OpenScheduleFormAsync(IPage page, UiHost host)
    {
        await page.GotoAsync($"{host.UiAddress}/jobs");
        await page.GetByRole(AriaRole.Button, new() { Name = "New schedule", Exact = true }).ClickAsync();
        await page.GetByTestId("schedule-handler-key").SelectOptionAsync(JobHandlerKeys.AgentBatch);
        await page.GetByPlaceholder("summarizer", new() { Exact = true }).FillAsync("support");
        await page.Locator("textarea").FillAsync("[\"hello\"]");
    }

    /// <summary>The paths of the requests the page sends to change something under <paramref name="route"/>.</summary>
    private static ConcurrentQueue<string> WritesUnder(IPage page, string route)
    {
        var writes = new ConcurrentQueue<string>();

        page.Request += (_, request) =>
        {
            if (request.Method is "POST" or "PUT" && request.Url.Contains(route, StringComparison.Ordinal))
            {
                writes.Enqueue(new Uri(request.Url).AbsolutePath);
            }
        };

        return writes;
    }

    private static async Task RefusesThenSendsAsync(
        IPage page,
        ILocator field,
        ILocator submit,
        string sentPath,
        ConcurrentQueue<string> writes)
    {
        await field.FillAsync(Refused);

        // The browser fires `invalid` on the field when it refuses to submit the form; its message bubble is not part of
        // the page, so the event and the field's message are what can be read.
        await field.EvaluateAsync("element => element.addEventListener('invalid', () => { element.dataset.refused = 'yes'; })");
        await submit.ClickAsync();
        await Expect(field).ToHaveAttributeAsync("data-refused", "yes");
        (await field.EvaluateAsync<string>("element => element.validationMessage")).ShouldNotBeNullOrEmpty();

        // The accepted name goes out, and it is the only write of the page: the refused one was never sent.
        await field.FillAsync(Accepted);
        await page.RunAndWaitForRequestAsync(
            () => submit.ClickAsync(),
            request => string.Equals(request.Method, "PUT", StringComparison.Ordinal) && request.Url.EndsWith(sentPath, StringComparison.Ordinal));

        writes.ShouldHaveSingleItem().ShouldEndWith(sentPath);
    }
}
