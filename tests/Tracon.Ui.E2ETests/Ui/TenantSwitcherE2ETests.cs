using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// A platform operator switches the console to another tenant from the top bar, reads its runs and their event stream
/// under a read-only band, survives a reload, and comes back to its own tenant with one click.
/// </summary>
/// <remarks>
/// The host separates tenants by the tenant header and turns cross-tenant access on in read-only mode. The browser sends
/// no tenant header of its own, so it is the anonymous local operator of the default tenant, which has platform
/// authority. Each tenant holds one run, seeded through the API, so a list answered from the wrong tenant opens the
/// wrong run.
/// </remarks>
public sealed class TenantSwitcherE2ETests(BrowserFixture browsers)
{
    private const string Visited = "tenant-a";

    [Fact]
    public async Task An_operator_reads_another_tenant_read_only_and_returns_to_its_own()
    {
        await using var host = await UiHost.StartAsync(
            configureTracon: static builder => builder.UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
            }),
            configureEndpoints: static options => options.CrossTenantAccess = CrossTenantAccessMode.ReadOnly);

        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };
        var visitedRun = await RunInAsync(api, Visited);
        var ownRun = await RunInAsync(api, tenant: null);

        using (var record = new HttpRequestMessage(HttpMethod.Put, $"api/tenants/{Visited}")
        {
            Content = JsonContent.Create(new { displayName = "Tenant A" }),
        })
        {
            (await api.SendAsync(record)).EnsureSuccessStatusCode();
        }

        await using var session = await Session.OpenAsync(browsers, host);
        var page = session.Page;

        await page.GotoAsync($"{host.UiAddress}/agents");
        await Expect(page.GetByRole(AriaRole.Link, new() { Name = "New agent", Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByTestId("tenant-banner")).ToHaveCountAsync(0);

        // Switch from the top bar.
        await page.GetByTestId("tenant-switcher").ClickAsync();
        await page.GetByTestId("tenant-search").FillAsync("tenant a");
        await page.GetByTestId($"tenant-option-{Visited}").ClickAsync();

        var banner = page.GetByTestId("tenant-banner");
        await Expect(banner).ToContainTextAsync("Tenant A (tenant-a)");
        await Expect(page.GetByTestId("tenant-banner-mode")).ToContainTextAsync("Read-only");

        // Read-only: the write action of the screen is gone; the server would refuse it anyway.
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Agents", Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Link, new() { Name = "New agent", Exact = true })).ToHaveCountAsync(0);

        // The playground talks through routes that always run in the caller's own tenant: not offered here.
        await page.GotoAsync($"{host.UiAddress}/playground/support");
        await Expect(page.GetByText("The playground runs in your own tenant").First).ToBeVisibleAsync();
        await Expect(page.GetByTestId("playground-input")).ToHaveCountAsync(0);

        // The visited tenant's run, and its event stream through the same header.
        await page.GotoAsync($"{host.UiAddress}/runs");
        // Only the visited tenant's run is listed; the operator's own is not.
        await Expect(page.Locator($"a[href*='{ownRun}']")).ToHaveCountAsync(0);
        await page.Locator($"a[href*='{visitedRun}']").First.ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex(visitedRun, RegexOptions.None, TimeSpan.FromSeconds(1)));
        await Expect(page.GetByText("run.completed", new() { Exact = true }).First).ToBeVisibleAsync();

        // A reload stays in the chosen tenant.
        await page.ReloadAsync();
        await Expect(banner).ToContainTextAsync("Tenant A (tenant-a)");
        await Expect(page.GetByText("run.completed", new() { Exact = true }).First).ToBeVisibleAsync();

        // One click back.
        await page.GetByTestId("tenant-return").ClickAsync();
        await Expect(banner).ToHaveCountAsync(0);
        (await page.EvaluateAsync<string?>("() => window.sessionStorage.getItem('tracon.targetTenant')")).ShouldBeNull();

        await page.GotoAsync($"{host.UiAddress}/runs");
        await Expect(page.Locator($"a[href*='{visitedRun}']")).ToHaveCountAsync(0);
        await page.Locator($"a[href*='{ownRun}']").First.ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex(ownRun, RegexOptions.None, TimeSpan.FromSeconds(1)));

        await page.GotoAsync($"{host.UiAddress}/agents");
        await Expect(page.GetByRole(AriaRole.Link, new() { Name = "New agent", Exact = true })).ToBeVisibleAsync();
    }

    /// <summary>Runs the support agent once in a tenant (the default one for <see langword="null"/>) and returns the run's id.</summary>
    private static async Task<string> RunInAsync(HttpClient api, string? tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/agents/support/run")
        {
            Content = JsonContent.Create(new { message = $"hello from {tenant ?? "the host"}" }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        if (tenant is not null)
        {
            request.Headers.Add("X-Tracon-Tenant", tenant);
        }

        (await api.SendAsync(request)).EnsureSuccessStatusCode();

        using var list = new HttpRequestMessage(HttpMethod.Get, "api/runs");

        if (tenant is not null)
        {
            list.Headers.Add("X-Tracon-Tenant", tenant);
        }

        using var response = await api.SendAsync(list);
        response.EnsureSuccessStatusCode();

        using var runs = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return runs.RootElement.EnumerateArray().Single().GetProperty("id").GetString()!;
    }
}
