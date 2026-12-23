using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Playwright;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The tenant records screen: add, rename and remove a record, and open the tenant panel with its key filled in.
/// </summary>
/// <remarks>
/// The browser is the anonymous local operator of a multi-tenant host, which has platform authority. Each step is read back
/// through the API, so the screen cannot show a change the server does not hold.
/// </remarks>
public sealed class TenantScreenTests(BrowserFixture browsers)
{
    private const string Key = "tenant-e2e";

    [Fact]
    public async Task A_platform_administrator_adds_renames_and_removes_a_tenant_record()
    {
        await using var host = await UiHost.StartAsync(
            configureTracon: static builder => builder.UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
            }));
        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };
        await using var session = await Session.OpenAsync(browsers, host);
        var page = session.Page;

        await page.GotoAsync($"{host.UiAddress}/dashboard");
        await page.GetByRole(AriaRole.Navigation, new() { Name = "Primary navigation", Exact = true })
            .GetByRole(AriaRole.Link, new() { Name = "Tenants", Exact = true })
            .ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Tenants", Exact = true })).ToBeVisibleAsync();

        await page.GetByTestId("tenant-record-key").FillAsync(Key);
        await page.GetByTestId("tenant-record-name").FillAsync("Tenant E2E");
        await page.GetByTestId("tenant-record-add").ClickAsync();

        var row = page.GetByTestId($"tenant-record-row-{Key}");
        await Expect(row).ToContainTextAsync("Tenant E2E");
        (await DisplayNameAsync(api)).ShouldBe("Tenant E2E");

        await page.GetByTestId($"tenant-rename-{Key}").ClickAsync();
        await page.GetByTestId("tenant-rename-input").FillAsync("Renamed tenant");
        await page.GetByTestId("tenant-rename-save").ClickAsync();

        await Expect(row).ToContainTextAsync("Renamed tenant");
        (await DisplayNameAsync(api)).ShouldBe("Renamed tenant");

        await page.GetByTestId($"tenant-settings-{Key}").ClickAsync();
        await Expect(page.GetByTestId("tenant-provider-tenant-id")).ToHaveValueAsync(Key);

        await page.GoBackAsync();
        await page.GetByTestId($"tenant-remove-{Key}").ClickAsync();

        await Expect(row).ToHaveCountAsync(0);
        (await DisplayNameAsync(api)).ShouldBeNull();
    }

    private static async Task<string?> DisplayNameAsync(HttpClient api)
    {
        var records = await api.GetFromJsonAsync<JsonElement>("api/tenants");

        return records.EnumerateArray()
            .Where(static record => string.Equals(record.GetProperty("slug").GetString(), Key, StringComparison.Ordinal))
            .Select(static record => record.GetProperty("displayName").GetString())
            .SingleOrDefault();
    }
}
