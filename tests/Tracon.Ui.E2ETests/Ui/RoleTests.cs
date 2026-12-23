using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// What a reader-role user can and cannot see.
/// </summary>
public sealed class RoleTests(BrowserFixture browsers)
{
    [Fact]
    public async Task Write_buttons_are_hidden_for_reader_role()
    {
        // When the Admin policy fails, the UI must hide write
        // buttons — server-side authorization is still the only real
        // enforcement, this only prevents a bad experience (show it, get a 403).
        await using var host = await UiHost.StartAsync(
            configureServices: services => TestAuthenticationHandler.Add(services)
                .AddAuthorizationBuilder()
                .AddPolicy(TraconPolicies.Admin, policy => policy.RequireAssertion(_ => false)));

        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.GotoAsync($"{host.UiAddress}/agents");
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Agents" })).ToBeVisibleAsync();

        await Expect(session.Page.GetByRole(AriaRole.Link, new() { Name = "New agent" })).ToHaveCountAsync(0);

        // Because the Admin role is not satisfied, the Audit tab must also not
        // appear in the navigation bar.
        await Expect(session.Page.GetByRole(AriaRole.Link, new() { Name = "Audit" })).ToHaveCountAsync(0);

        await session.Page.GotoAsync($"{host.UiAddress}/mcp");

        // Anchor on the rendered screen first: the button is absent before the
        // screen has rendered too.
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "MCP and approvals", Exact = true })).ToBeVisibleAsync();
        await Expect(session.Page.GetByRole(AriaRole.Button, new() { Name = "Add server" })).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Reader_role_is_refused_on_admin_screens_rather_than_shown_an_empty_one()
    {
        // 🚨 The misreading this closes: a reader who opened /audit used to see
        // "Nothing is recorded yet" and conclude the trail was empty. The
        // server is still the enforcement; this is the explanation.
        await using var host = await UiHost.StartAsync(
            configureServices: services => TestAuthenticationHandler.Add(services)
                .AddAuthorizationBuilder()
                .AddPolicy(TraconPolicies.Admin, policy => policy.RequireAssertion(_ => false)));

        await using var session = await Session.OpenAsync(browsers, host);

        foreach (var path in new[] { "audit", "diagnostics" })
        {
            await session.Page.GotoAsync($"{host.UiAddress}/{path}");
            await Expect(session.Page.GetByTestId("unauthorized")).ToBeVisibleAsync();

            await Expect(session.Page.GetByText("Nothing is recorded yet", new() { Exact = true }), $"/{path} showed an empty state to a reader instead of refusing.").ToHaveCountAsync(0);
        }
    }

    [Fact]
    public async Task An_administrator_without_platform_authority_sees_no_tenant_screen_and_sends_no_tenant_request()
    {
        // Tenants are separated and no Tracon.PlatformAdmin policy is registered: the signed-in administrator manages
        // its own tenant only.
        await using var host = await UiHost.StartAsync(
            configureServices: services => TestAuthenticationHandler.Add(services)
                .AddAuthorizationBuilder()
                .AddPolicy(TraconPolicies.Admin, policy => policy.RequireAuthenticatedUser()),
            configureTracon: static builder => builder.UseTenancy(static options => options.Enabled = true));

        await using var session = await Session.OpenAsync(browsers, host);
        var tenantRequests = new List<string>();
        session.Page.Request += (_, request) =>
        {
            if (new Uri(request.Url).AbsolutePath.EndsWith("/api/tenants", StringComparison.Ordinal))
            {
                tenantRequests.Add(request.Url);
            }
        };

        await session.Page.GotoAsync($"{host.UiAddress}/tenants");
        await Expect(session.Page.GetByTestId("unauthorized")).ToBeVisibleAsync();

        var navigation = session.Page.GetByRole(AriaRole.Navigation, new() { Name = "Primary navigation", Exact = true });
        // The administrator screens are offered; the installation-wide one is not.
        await Expect(navigation.GetByRole(AriaRole.Link, new() { Name = "Privacy", Exact = true })).ToBeVisibleAsync();
        await Expect(navigation.GetByRole(AriaRole.Link, new() { Name = "Tenants", Exact = true })).ToHaveCountAsync(0);
        tenantRequests.ShouldBeEmpty();
    }
}
