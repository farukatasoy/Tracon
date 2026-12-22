using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Authentication;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An MCP server saved with a client ID metadata document: Tracon presents the address of the document it
/// publishes as the client id, sends no client secret, and never registers a client dynamically, whatever the
/// authorization server announces.
/// </summary>
/// <remarks>
/// The fixture is a real MCP server that is its own authorization server. It offers a registration endpoint
/// and counts every request that reaches it: a registration could hand back a client secret, which the SDK
/// would then keep with the token.
/// </remarks>
public sealed class McpOAuthClientMetadataFlowTests
{
    private const string ServerName = "secured";

    private const string CallbackBase = "https://tracon.example.test/tracon/";

    private const string DocumentAddress = CallbackBase + "api/mcp-servers/" + ServerName + "/oauth/client-metadata";

    private const string CallbackAddress = CallbackBase + "api/mcp-servers/" + ServerName + "/oauth/callback";

    private static readonly OAuthProtectedMcpServer.AuthorizationServerFeatures AnnouncesDocuments = new()
    {
        ClientIdMetadataDocumentSupported = true,
        OffersRegistration = true,
    };

    [Fact]
    public async Task The_flow_presents_the_document_address_as_the_client_id_and_registers_nothing()
    {
        await using var server = await OAuthProtectedMcpServer.StartAsync(features: AnnouncesDocuments);
        await using var host = await StartAsync();

        await SaveDocumentClientAsync(host, server.Endpoint);

        var authorization = await StartFlowAsync(host);

        authorization.ClientId.ShouldBe(DocumentAddress);
        authorization.RedirectUri.ShouldBe(CallbackAddress);

        // What the provider does next: read the document at the client id, without a credential.
        using var document = JsonDocument.Parse(await host.Client.GetStringAsync(new Uri(new Uri(authorization.ClientId).PathAndQuery, UriKind.Relative)));
        document.RootElement.GetProperty("client_id").GetString().ShouldBe(authorization.ClientId);
        document.RootElement.GetProperty("redirect_uris").EnumerateArray().Select(static uri => uri.GetString())
            .ShouldBe([authorization.RedirectUri]);

        (await CallbackAsync(host, authorization.State)).ShouldContain("Authorization complete", Case.Sensitive);

        var exchange = server.TokenRequests.ShouldHaveSingleItem();
        exchange.ClientId.ShouldBe(DocumentAddress);
        exchange.RedirectUri.ShouldBe(CallbackAddress);
        exchange.HasCodeVerifier.ShouldBeTrue();
        exchange.SentClientSecret.ShouldBeFalse("a public client sends no client secret");
        exchange.SentAuthorizationHeader.ShouldBeFalse("a public client does not authenticate to the token endpoint");

        await WaitUntil.ValueAsync(() => ToolNamesAsync(host), static names => names.Any(IsLookup));

        var cached = await CachedTokenAsync(host);
        cached.ShouldNotBeNull().ClientId.ShouldBe(DocumentAddress);
        cached.ClientSecret.ShouldBeNullOrEmpty();
        server.RegistrationRequests.ShouldBe(0);
    }

    [Fact]
    public async Task A_provider_that_announces_no_document_support_gets_no_registration_request()
    {
        await using var server = await OAuthProtectedMcpServer.StartAsync(
            features: new OAuthProtectedMcpServer.AuthorizationServerFeatures { OffersRegistration = true });
        await using var host = await StartAsync();

        await SaveDocumentClientAsync(host, server.Endpoint);

        var authorization = await StartFlowAsync(host);

        authorization.ClientId.ShouldBe(DocumentAddress);
        (await CallbackAsync(host, authorization.State)).ShouldContain("Authorization complete", Case.Sensitive);
        server.TokenRequests.ShouldHaveSingleItem().ClientId.ShouldBe(DocumentAddress);
        server.RegistrationRequests.ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_background_connection_without_an_authorization_registers_nothing(bool announcesDocuments)
    {
        await using var server = await OAuthProtectedMcpServer.StartAsync(
            features: AnnouncesDocuments with { ClientIdMetadataDocumentSupported = announcesDocuments });
        await using var host = await StartAsync();

        await SaveDocumentClientAsync(host, server.Endpoint);

        await RefreshAsync(host);
        await RefreshAsync(host);

        // The short-lived connection of the prompt list takes the same path.
        using var prompts = await host.Client.GetAsync(new Uri($"/tracon/api/mcp-servers/{ServerName}/prompts", UriKind.Relative));

        prompts.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        server.AuthorizationHeaders.ShouldNotBeEmpty("the background connection reaches the server and meets its 401.");
        (await ToolNamesAsync(host)).ShouldNotContain(static name => IsLookup(name));
        server.RegistrationRequests.ShouldBe(0);
        server.TokenRequests.ShouldBeEmpty();
    }

    /// <summary>
    /// The MCP SDK picks the authentication method of the token request from the first entry of the provider's list
    /// and has no option to choose <c>none</c>. A provider that lists <c>client_secret_basic</c> first gets the client
    /// id in a Basic header with an empty password and no <c>client_id</c> in the form. This pins that wire, which the
    /// documentation warns about; an SDK that lets the method be chosen turns this test red.
    /// </summary>
    [Fact]
    public async Task A_provider_that_lists_client_secret_basic_first_gets_an_empty_password_as_Basic()
    {
        await using var server = await OAuthProtectedMcpServer.StartAsync(
            features: AnnouncesDocuments with { TokenEndpointAuthMethods = ["client_secret_basic", "none"] });
        await using var host = await StartAsync();

        await SaveDocumentClientAsync(host, server.Endpoint);
        var authorization = await StartFlowAsync(host);
        await CallbackAsync(host, authorization.State);

        var exchange = server.TokenRequests.ShouldHaveSingleItem();
        var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(DocumentAddress) + ":"));

        exchange.AuthorizationHeader.ShouldBe("Basic " + expected);
        exchange.ClientId.ShouldBeEmpty();
        exchange.SentClientSecret.ShouldBeFalse();
    }

    [Fact]
    public async Task A_provider_that_rejects_the_client_ends_the_flow_as_a_failed_authorization()
    {
        await using var server = await OAuthProtectedMcpServer.StartAsync(features: AnnouncesDocuments with { RejectsTheClient = true });
        await using var host = await StartAsync();

        await SaveDocumentClientAsync(host, server.Endpoint);

        var authorization = await StartFlowAsync(host);
        var page = await CallbackAsync(host, authorization.State);

        page.ShouldContain("Authorization failed", Case.Sensitive);
        page.ShouldNotContain("invalid_client");
        (await ToolNamesAsync(host)).ShouldNotContain(static name => IsLookup(name));
        server.RegistrationRequests.ShouldBe(0);
    }

    [Fact]
    public async Task A_document_client_without_an_https_callback_base_is_not_connected()
    {
        await using var server = await OAuthProtectedMcpServer.StartAsync(features: AnnouncesDocuments);
        await using var host = await StartAsync(new Uri("http://localhost:5081/tracon/"));

        await SaveDocumentClientAsync(host, server.Endpoint);

        using var started = await host.Client.PostAsync(new Uri($"/tracon/api/mcp-servers/{ServerName}/oauth/start", UriKind.Relative), content: null);

        started.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await RefreshAsync(host);
        server.AuthorizationHeaders.ShouldBeEmpty("a server with no client id to present is skipped.");
        server.RegistrationRequests.ShouldBe(0);
    }

    [Fact]
    public async Task A_stored_pre_registered_server_without_a_client_id_is_not_connected()
    {
        await using var server = await OAuthProtectedMcpServer.StartAsync(features: AnnouncesDocuments);
        await using var host = await StartAsync();

        // The HTTP save refuses this; a row written by other code can still hold it.
        await host.Services.GetRequiredService<IMcpServerStore>().SaveAsync(new McpServerDefinition
        {
            Id = Guid.Empty,
            TenantId = "default",
            Name = ServerName,
            Endpoint = server.Endpoint,
            OAuthEnabled = true,
        });

        using var started = await host.Client.PostAsync(new Uri($"/tracon/api/mcp-servers/{ServerName}/oauth/start", UriKind.Relative), content: null);

        started.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await RefreshAsync(host);
        server.AuthorizationHeaders.ShouldBeEmpty();
        server.RegistrationRequests.ShouldBe(0);
    }

    [Fact]
    public async Task Changing_the_registration_kind_sends_the_old_token_no_more()
    {
        await using var server = await OAuthProtectedMcpServer.StartAsync(features: AnnouncesDocuments);
        await using var host = await StartAsync();

        await SaveAsync(host, server.Endpoint, new { oauthEnabled = true, oauthClientId = "tracon-client" });
        (await CallbackAsync(host, (await StartFlowAsync(host)).State)).ShouldContain("Authorization complete", Case.Sensitive);
        await WaitUntil.ValueAsync(() => ToolNamesAsync(host), static names => names.Any(IsLookup));

        await SaveDocumentClientAsync(host, server.Endpoint);
        var before = server.AuthorizationHeaders.Count;

        await RefreshAsync(host);

        server.AuthorizationHeaders.Skip(before).ShouldNotBeEmpty("the changed definition is connected again.");
        server.AuthorizationHeaders.Skip(before).ShouldNotContain(
            header => string.Equals(header, $"Bearer {server.AccessToken}", StringComparison.Ordinal));
        (await ToolNamesAsync(host)).ShouldNotContain(static name => IsLookup(name));
    }

    private static Task<TraconTestHost> StartAsync(Uri? callbackBase = null)
        => TraconTestHost.StartAsync(
            static builder => builder.UseMcp(),
            configureEndpoints: static options => options.MapMcpOAuthClientMetadata = true,
            configureServices: services =>
            {
                services.Configure<TraconEgressOptions>(static options => options.AllowPrivateNetworkTargets = true);
                services.Configure<TraconMcpOptions>(options => options.OAuthCallbackBaseUri = callbackBase ?? new Uri(CallbackBase));
            });

    private static Task SaveDocumentClientAsync(TraconTestHost host, Uri endpoint)
        => SaveAsync(host, endpoint, new { oauthEnabled = true, oauthClientRegistration = "ClientMetadataDocument" });

    private static async Task SaveAsync(TraconTestHost host, Uri endpoint, object oauth)
    {
        var body = JsonSerializer.SerializeToNode(oauth)!.AsObject();
        body["endpoint"] = endpoint.ToString();
        body["enabled"] = true;
        body["requiresApproval"] = false;

        using var saved = await host.Client.PutAsJsonAsync(new Uri($"/tracon/api/mcp-servers/{ServerName}", UriKind.Relative), body);

        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
    }

    private static async Task<(string ClientId, string RedirectUri, string State)> StartFlowAsync(TraconTestHost host)
    {
        using var started = await host.Client.PostAsync(new Uri($"/tracon/api/mcp-servers/{ServerName}/oauth/start", UriKind.Relative), content: null);

        started.StatusCode.ShouldBe(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());

        using var body = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(body.RootElement.GetProperty("authorizationUri").GetString()!).Query);

        return (query["client_id"].ShouldNotBeNull(), query["redirect_uri"].ShouldNotBeNull(), query["state"].ShouldNotBeNull());
    }

    private static async Task<string> CallbackAsync(TraconTestHost host, string state)
    {
        using var callback = await host.Client.GetAsync(new Uri(
            $"/tracon/api/mcp-servers/{ServerName}/oauth/callback?code=the-code&state={Uri.EscapeDataString(state)}",
            UriKind.Relative));

        callback.StatusCode.ShouldBe(HttpStatusCode.OK);

        return await callback.Content.ReadAsStringAsync();
    }

    private static async Task<TokenContainer?> CachedTokenAsync(TraconTestHost host)
    {
        var server = (await host.Services.GetRequiredService<IMcpServerStore>().GetAsync("default", ServerName)).ShouldNotBeNull();

        return await host.Services.GetRequiredService<McpOAuthTokenCacheRegistry>()
            .GetOrCreate("default", server)
            .GetTokensAsync(CancellationToken.None);
    }

    private static Task RefreshAsync(TraconTestHost host) => OAuthFlowClient.RefreshAsync(host);

    private static Task<IReadOnlyList<string>> ToolNamesAsync(TraconTestHost host) => OAuthFlowClient.ToolNamesAsync(host);

    private static bool IsLookup(string name) => name.Contains("lookup", StringComparison.Ordinal);
}
