using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The dashboard screen.
/// </summary>
public sealed class DashboardTests(BrowserFixture browsers)
{
    [Fact]
    public async Task Dashboard_charts_render_and_range_can_be_changed()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.GotoAsync(host.UiAddress);
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard" })).ToBeVisibleAsync();

        // Buckets are filled with zeros even for an empty store; charts still render.
        await Expect(session.Page.GetByTestId("timeseries-chart")).ToBeVisibleAsync();
        await Expect(session.Page.GetByTestId("status-distribution-chart")).ToBeVisibleAsync();

        // 🚨 `.First` is REQUIRED: the empty-state text is shared by every chart
        // panel, and an empty dashboard now shows it in two of them (the model
        // breakdown and, the token breakdown). A bare
        // GetByText resolves to both and fails Playwright's strict mode.
        await Expect(session.Page.GetByText("No run in this window").First).ToBeVisibleAsync();

        // Changing the range must trigger a new /api/stats/timeseries request
        // (the 30d range switches from an hour bucket to a day bucket, to stay
        // under the 500-bucket limit).
        var timeseriesRefetched = session.Page.WaitForResponseAsync(response =>
            response.Url.Contains("/api/stats/timeseries", StringComparison.Ordinal) &&
            response.Url.Contains("bucket=Day", StringComparison.Ordinal));

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "30d" }).ClickAsync();

        await timeseriesRefetched;

        await Expect(session.Page.GetByTestId("timeseries-chart")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task An_error_class_row_opens_the_runs_it_counted_and_back_returns_to_that_filter()
    {
        IRunStore? runs = null;
        await using var host = await UiHost.StartAsync(
            configureApp: app => runs = app.Services.GetRequiredService<IRunStore>());

        var now = DateTimeOffset.UtcNow;
        await SeedRunAsync(runs!, now.AddMinutes(-20), RunErrorClass.ProviderError);
        await SeedRunAsync(runs!, now.AddMinutes(-10), RunErrorClass.ProviderError);
        await SeedRunAsync(runs!, now.AddDays(-40), RunErrorClass.ProviderError);
        await SeedRunAsync(runs!, now.AddMinutes(-5), errorClass: null);

        await using var session = await Session.OpenAsync(browsers, host);
        await session.Page.GotoAsync(host.UiAddress);

        // The default range is 24h: the run of 40 days ago is in neither the count nor the list.
        var errors = session.Page.Locator("section").Filter(new() { HasText = "Error breakdown" });
        await Expect(errors.GetByText("2 failed", new() { Exact = true })).ToBeVisibleAsync();
        await errors.GetByRole(AriaRole.Link, new() { Name = "Provider error", Exact = true }).ClickAsync();

        var rows = session.Page.GetByRole(AriaRole.Group, new() { Name = "Runs", Exact = true }).Locator("tbody tr");
        await Expect(rows).ToHaveCountAsync(2);
        await Expect(session.Page.GetByLabel("Error class", new() { Exact = true })).ToHaveValueAsync("ProviderError");

        // The address carries the whole filter: a new tab opens the same list.
        var other = await session.Page.Context.NewPageAsync();
        await other.GotoAsync(session.Page.Url);
        await Expect(other.GetByRole(AriaRole.Group, new() { Name = "Runs", Exact = true }).Locator("tbody tr")).ToHaveCountAsync(2);
        await other.CloseAsync();

        // The plain Runs link opens the list without filters; back returns to the filtered one.
        await session.Page.GetByRole(AriaRole.Link, new() { Name = "Runs", Exact = true }).ClickAsync();
        await Expect(rows).ToHaveCountAsync(4);

        await session.Page.GoBackAsync();
        await Expect(rows).ToHaveCountAsync(2);
        await Expect(session.Page.GetByLabel("Error class", new() { Exact = true })).ToHaveValueAsync("ProviderError");

        await session.Page.GoBackAsync();
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard", Exact = true })).ToBeVisibleAsync();
    }

    /// <summary>
    /// A run that finished before its model had a price is filled in from the dashboard; a run that already had one keeps
    /// it, whatever today's price list says.
    /// </summary>
    [Fact]
    public async Task An_administrator_fills_in_the_missing_costs_and_a_known_cost_stays()
    {
        IRunStore? runs = null;
        await using var host = await UiHost.StartAsync(
            configureServices: static services => services.Configure<TraconOptions>(static options =>
                options.Pricing.Providers[ScriptedModels.ProviderName] = new Dictionary<string, ModelPriceOverride>(StringComparer.Ordinal)
                {
                    [ScriptedModels.Default] = new() { InputCostPerMillionTokens = 1m, OutputCostPerMillionTokens = 2m },
                }),
            configureApp: app => runs = app.Services.GetRequiredService<IRunStore>());

        var unpriced = await SeedPricedRunAsync(runs!, new RunCost { Source = PricingSource.Unknown });
        var priced = await SeedPricedRunAsync(
            runs!,
            new RunCost { Source = PricingSource.Catalog, InputCost = 5m, OutputCost = 7m });

        await using var session = await Session.OpenAsync(browsers, host);
        await session.Page.GotoAsync(host.UiAddress);
        await Expect(session.Page.GetByText("1 run with an unpriced model", new() { Exact = true })).ToBeVisibleAsync();

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Fill in missing costs", Exact = true }).ClickAsync();

        await Expect(session.Page.GetByTestId("cost-recalculation-result"))
            .ToHaveTextAsync("Checked 1 · priced 1 · still unknown 0 · left unchanged 1");
        await Expect(session.Page.GetByText("1 run with an unpriced model", new() { Exact = true })).ToHaveCountAsync(0);

        var filled = await runs!.GetRunAsync(unpriced);
        filled!.Cost!.Source.ShouldBe(PricingSource.Configuration);
        filled.Cost.InputCost.ShouldBe(1m);
        filled.Cost.OutputCost.ShouldBe(1m);

        var kept = await runs.GetRunAsync(priced);
        kept!.Cost!.InputCost.ShouldBe(5m);
        kept.Cost.OutputCost.ShouldBe(7m);
    }

    /// <summary>A completed run of one million input and half a million output tokens, carrying <paramref name="cost"/>.</summary>
    private static async Task<Guid> SeedPricedRunAsync(IRunStore runs, RunCost cost)
    {
        var runId = TraconId.NewId();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "support",
            StartedAt = startedAt,
            ModelProvider = ScriptedModels.ProviderName,
            ModelId = ScriptedModels.Default,
        });
        await runs.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = startedAt.AddSeconds(1),
            Usage = new RunUsage { InputTokens = 1_000_000, OutputTokens = 500_000 },
            Cost = cost,
        });

        return runId;
    }

    private static async Task SeedRunAsync(IRunStore runs, DateTimeOffset startedAt, RunErrorClass? errorClass)
    {
        var runId = TraconId.NewId();
        await runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = "support", StartedAt = startedAt });
        await runs.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = errorClass is null ? RunStatus.Completed : RunStatus.Failed,
            CompletedAt = startedAt.AddSeconds(1),
            Error = errorClass is null ? null : new RunError { Type = "upstream_error", Message = "boom", Class = errorClass },
        });
    }
}
