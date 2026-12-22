using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The MCP screen.
/// </summary>
public sealed class McpTests(BrowserFixture browsers)
{
    [Fact]
    public async Task Mcp_screen_states_security_boundary_and_server_can_be_added()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.GotoAsync($"{host.UiAddress}/mcp");

        // The security boundary must be STATED on screen: adding an MCP
        // server means accepting tool definitions from an external source.
        await Expect(session.Page.GetByText("Security boundary")).ToBeVisibleAsync();

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Add server" }).ClickAsync();

        // The placeholder "github" also matches "Tracon:McpSecrets:GithubToken";
        // an exact match must be requested.
        await session.Page.GetByPlaceholder("github", new() { Exact = true }).FillAsync("sample");
        await session.Page.GetByPlaceholder("https://mcp.example.com/mcp", new() { Exact = true })
            .FillAsync("https://mcp.sample.test/mcp");

        // The key name travels as a headerConfigurationKeys entry, and the list
        // reads it back from the same map.
        await session.Page.GetByTestId("header-key-add").ClickAsync();
        await session.Page.GetByTestId("header-key-name-0").FillAsync("Authorization");
        await session.Page.GetByPlaceholder("Tracon:McpSecrets:GithubToken", new() { Exact = true })
            .FillAsync("Tracon:McpSecrets:SampleToken");

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Expect(session.Page.GetByText("sample").First).ToBeVisibleAsync();
        await Expect(session.Page.GetByText("Tracon:McpSecrets:SampleToken", new() { Exact = true })).ToBeVisibleAsync();

        // The approval badge must appear: MCP tools require approval by default.
        await Expect(session.Page.GetByText("approval", new() { Exact = true }).First).ToBeVisibleAsync();
    }

    /// <summary>
    /// The address of a stored server is edited in the console: the form names the headers that follow it to the
    /// new host, and both header maps survive the save although the console never saw the plain value.
    /// </summary>
    [Fact]
    public async Task An_mcp_server_address_edited_in_the_console_keeps_its_header_maps()
    {
        IServiceProvider? services = null;
        await using var host = await UiHost.StartAsync(configureApp: app => services = app.Services);
        await using var session = await Session.OpenAsync(browsers, host);
        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };

        using (var created = await api.PutAsJsonAsync(
            "api/mcp-servers/search",
            new
            {
                endpoint = "https://mcp.sample.test/mcp",
                headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Team"] = "search" },
                headerConfigurationKeys = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Api-Key"] = "Tracon:McpSecrets:SearchKey" },
            }))
        {
            created.EnsureSuccessStatusCode();
        }

        await session.Page.GotoAsync($"{host.UiAddress}/mcp");
        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Edit", Exact = true }).ClickAsync();

        var endpoint = session.Page.GetByPlaceholder("https://mcp.example.com/mcp", new() { Exact = true });

        await Expect(endpoint).ToHaveValueAsync("https://mcp.sample.test/mcp");
        await endpoint.FillAsync("https://mcp.other.test/mcp");

        await Expect(session.Page.GetByTestId("header-host-warning")).ToContainTextAsync("X-Team, X-Api-Key");

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
        await Expect(session.Page.GetByText("https://mcp.other.test/mcp", new() { Exact = true })).ToBeVisibleAsync();

        var saved = await services!.GetRequiredService<IMcpServerStore>().GetAsync("default", "search");

        saved.ShouldNotBeNull();
        saved.Endpoint.AbsoluteUri.ShouldBe("https://mcp.other.test/mcp");
        saved.Headers["X-Team"].ShouldBe("search");
        saved.HeaderConfigurationKeys["X-Api-Key"].ShouldBe("Tracon:McpSecrets:SearchKey");
        saved.Enabled.ShouldBeTrue();
        saved.RequiresApproval.ShouldBeTrue();
    }
}
