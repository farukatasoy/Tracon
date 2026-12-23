using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The evals screen.
/// </summary>
public sealed class EvalTests(BrowserFixture browsers)
{
    /// <summary>Pattern that matches the eval run detail heading.</summary>
    private static readonly Regex EvalRunHeadingPattern =
        new("^Eval run ", RegexOptions.None, TimeSpan.FromSeconds(1));

    private static readonly Regex CompareCheckboxPattern =
        new("to compare$", RegexOptions.None, TimeSpan.FromSeconds(1));

    private static readonly Regex BaselineQueryPattern =
        new("\\?baseline=", RegexOptions.None, TimeSpan.FromSeconds(1));

    [Fact]
    public async Task Eval_suite_is_created_case_added_and_run_passes()
    {
        await using var host = await UiHost.StartAsync(
            configureTracon: tracon => tracon.UseScheduling(options =>
            {
                // The test does not need to wait in real time; the worker polls immediately.
                options.PollInterval = TimeSpan.FromMilliseconds(200);
                options.LeaseDuration = TimeSpan.FromSeconds(10);
            }));
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.GotoAsync($"{host.UiAddress}/evals");
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Evals", Exact = true })).ToBeVisibleAsync();

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "New suite" }).ClickAsync();

        await session.Page.GetByPlaceholder("customer-support-suite", new() { Exact = true }).FillAsync("e2e-eval-suite");
        // The "support" scripted model runs without a tool and reflects the
        // input verbatim as "Echo: {query}" (FakeModelProvider) — so the
        // default nonEmpty check reliably passes.
        await session.Page.GetByPlaceholder("customer-support-agent", new() { Exact = true }).FillAsync("support");

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await session.Page.GetByRole(AriaRole.Link, new() { Name = "e2e-eval-suite" }).ClickAsync();

        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "e2e-eval-suite", Exact = true })).ToBeVisibleAsync();

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Add case" }).ClickAsync();
        var query = session.Page.GetByPlaceholder("What is your return policy?", new() { Exact = true });
        await Expect(query).ToBeEditableAsync();
        await query.FillAsync("Where is my order, can you help?");

        var casesSaved = session.Page.WaitForResponseAsync(response =>
            response.Url.Contains("/api/evals/e2e-eval-suite/cases", StringComparison.Ordinal) &&
            string.Equals(response.Request.Method, "PUT", StringComparison.Ordinal));
        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Save cases" }).ClickAsync();
        await casesSaved;

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Run now" }).ClickAsync();

        // The worker leases and runs the job on its fast poll interval; the
        // completion badge appears in the "Runs" panel.
        await Expect(session.Page.GetByText("completed", new() { Exact = true })).ToBeVisibleAsync();

        await session.Page.Locator("table").Last.Locator("tbody tr").First
            .GetByRole(AriaRole.Link).ClickAsync();

        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { NameRegex = EvalRunHeadingPattern })).ToBeVisibleAsync();
        await Expect(session.Page.GetByText("passed", new() { Exact = true })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Two_models_run_the_same_suite_from_the_console_and_are_compared()
    {
        await using var host = await UiHost.StartAsync(
            configureTracon: tracon => tracon.UseScheduling(options =>
            {
                options.PollInterval = TimeSpan.FromMilliseconds(200);
                options.LeaseDuration = TimeSpan.FromSeconds(10);
            }));
        await using var session = await Session.OpenAsync(browsers, host);

        // The suite is set up over the API: the screen's case editor is covered above.
        using (var client = new HttpClient { BaseAddress = new Uri(host.BaseAddress) })
        {
            using var suite = await client.PutAsJsonAsync(
                $"{host.Prefix}/api/evals/e2e-models-suite",
                new { agentName = "support", checks = new object[] { new { kind = "nonEmpty" } } },
                TestContext.Current.CancellationToken);
            suite.EnsureSuccessStatusCode();

            using var cases = await client.PutAsJsonAsync(
                $"{host.Prefix}/api/evals/e2e-models-suite/cases",
                new object[] { new { query = "Where is my order?" } },
                TestContext.Current.CancellationToken);
            cases.EnsureSuccessStatusCode();
        }

        await session.Page.GotoAsync($"{host.UiAddress}/evals/e2e-models-suite");
        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Run now", Exact = true }).ClickAsync();
        await Expect(session.Page.GetByText("completed", new() { Exact = true })).ToBeVisibleAsync();

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Run options", Exact = true }).ClickAsync();
        await session.Page.GetByTestId("eval-options-model").FillAsync(ScriptedModels.Default);
        await session.Page.GetByTestId("eval-options-repetitions").FillAsync("2");
        await Expect(session.Page.GetByTestId("eval-options-calls")).ToContainTextAsync("Agent calls: 2 (cases: 1, repetitions: 2)");

        // "support" is a code agent: it has no version history to choose from.
        await Expect(session.Page.GetByTestId("eval-options-version")).ToHaveCountAsync(0);
        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Run with options", Exact = true }).ClickAsync();

        await Expect(session.Page.GetByText("completed", new() { Exact = true })).ToHaveCountAsync(2);
        await Expect(session.Page.GetByRole(AriaRole.Cell, new() { Name = ScriptedModels.Default, Exact = true })).ToBeVisibleAsync();
        await Expect(session.Page.GetByRole(AriaRole.Cell, new() { Name = ScriptedModels.Support, Exact = true })).ToBeVisibleAsync();

        await session.Page.GetByRole(AriaRole.Checkbox, new() { NameRegex = CompareCheckboxPattern }).Nth(0).CheckAsync();
        await session.Page.GetByRole(AriaRole.Checkbox, new() { NameRegex = CompareCheckboxPattern }).Nth(1).CheckAsync();
        await session.Page.GetByRole(AriaRole.Link, new() { Name = "Compare the two runs", Exact = true }).ClickAsync();

        await Expect(session.Page).ToHaveURLAsync(BaselineQueryPattern);
        await Expect(session.Page.GetByTestId("eval-diff-group-Unchanged")).ToContainTextAsync("1");
    }
}
