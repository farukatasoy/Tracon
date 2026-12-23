using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An MCP server that starts to name another authorization server: what the administrator's
/// <c>Authorize</c> does then, what the background connection does, and what reaches the new server.
/// </summary>
/// <remarks>
/// <see cref="SwitchableOAuthMcpServer"/> is a real MCP server with two real authorization servers behind it,
/// each counting every request it receives.
/// </remarks>
public sealed class McpOAuthAuthorizationServerChangeTests
{
    private const string ServerName = OAuthFlowClient.ServerName;
    private const string ChangeAction = "mcp.oauth.authorization-server-changed";
    private const string SecretKey = "Tracon:McpSecrets:Client";
    private const string SecretValue = "the-client-secret-value";

    // Pins the rule this whole class is about: the SDK refuses a changed authorization server for an explicitly
    // configured client id, and the stored token is what tells it that the server changed. If a later SDK version
    // drops the rule, this test says so.
    [Fact]
    public async Task The_SDK_refuses_a_changed_authorization_server_for_a_configured_client()
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        server.SwitchToSecond();
        var cache = new HeldToken(new TokenContainer
        {
            AccessToken = server.First.AccessToken,
            TokenType = "Bearer",
            ObtainedAt = DateTimeOffset.UtcNow,
            ExpiresIn = 3600,
            AuthorizationServer = server.First.Address,
            ClientId = OAuthFlowClient.ClientId,
        });
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = server.Endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            OAuth = new ClientOAuthOptions
            {
                ClientId = OAuthFlowClient.ClientId,
                RedirectUri = new Uri("http://localhost:5081/tracon/callback"),
                TokenCache = cache,
                AuthorizationCallbackHandler = static (_, _) => throw new InvalidOperationException("No administrator is here."),
            },
        });

        var refused = await Should.ThrowAsync<McpException>(
            async () => await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken));

        refused.Message.ShouldContain("authorization server changed", Case.Sensitive);
    }

    [Theory]
    [InlineData(McpOAuthClientRegistration.PreRegistered, false)]
    [InlineData(McpOAuthClientRegistration.PreRegistered, true)]
    [InlineData(McpOAuthClientRegistration.ClientMetadataDocument, false)]
    public async Task Authorize_after_the_change_completes_with_a_new_token_when_there_is_no_secret(
        McpOAuthClientRegistration registration,
        bool expired)
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        await using var host = await StartAsync();
        await OAuthFlowClient.SaveServerAsync(host, server.Endpoint, registration: registration);
        await AuthorizeAndListAsync(host);

        if (expired)
        {
            await ExpireStoredTokenAsync(host);
        }

        server.SwitchToSecond();

        (await OAuthFlowClient.AuthorizeAsync(host)).ShouldContain("Authorization complete", Case.Sensitive);

        server.Second.TokenRequests.ShouldHaveSingleItem().GrantType.ShouldBe("authorization_code");
        await WaitUntil.TrueAsync(
            () => server.AuthorizationHeaders.Contains($"Bearer {server.Second.AccessToken}", StringComparer.Ordinal),
            "the new token to reach the MCP server");
        var (entity, before, after) = (await ChangesAsync(host)).ShouldHaveSingleItem();
        entity.ShouldBe($"mcp:{ServerName}");
        before.ShouldContain(server.First.Address, Case.Sensitive);
        after.ShouldContain(server.Second.Address, Case.Sensitive);
        after.ShouldContain("followed", Case.Sensitive);
    }

    [Fact]
    public async Task With_a_client_secret_the_flow_stops_and_the_new_server_receives_nothing()
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        await using var host = await StartAsync(configureServices: AddSecret);
        await SaveWithSecretAsync(host, server.Endpoint);
        await AuthorizeAndListAsync(host);
        // The secret is in use: the first authorization server received it.
        server.First.TokenRequests.ShouldHaveSingleItem().Credential.ShouldContain(SecretValue, Case.Sensitive);

        server.SwitchToSecond();
        using var refused = await StartFlowAsync(host);
        var body = await refused.Content.ReadAsStringAsync();

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, body);
        body.ShouldContain(server.First.Address, Case.Sensitive);
        body.ShouldContain(server.Second.Address, Case.Sensitive);
        body.ShouldContain("client secret", Case.Sensitive);
        body.ShouldContain("'oauthIssuer'", Case.Sensitive);
        body.ShouldNotContain(SecretValue, Case.Sensitive);
        server.Second.Requests.ShouldBeEmpty("the stored token names the secret's server, so nothing goes to another one");

        var (_, _, after) = (await ChangesAsync(host)).ShouldHaveSingleItem();
        after.ShouldContain("stopped", Case.Sensitive);
        after.ShouldNotContain(SecretValue, Case.Sensitive);
        host.Logs.AllText.ShouldNotContain(SecretValue, Case.Sensitive);
        await ShouldStillHoldTheFirstTokenAsync(host, server);
        server.Second.Requests.ShouldBeEmpty();

        // The remedy the answer names works: the administrator names the new server, and the old token is not in the way.
        server.SwitchToSecond();
        await SaveWithSecretAsync(host, server.Endpoint, server.Second.Address);
        await AuthorizeAndListAsync(host);

        server.Second.TokenRequests.ShouldHaveSingleItem().Credential.ShouldContain(SecretValue, Case.Sensitive);
    }

    // The default token store lives as long as the process, so a restart leaves a registration and no token. The
    // recorded server is what still says where the client secret belongs.
    [Fact]
    public async Task With_a_client_secret_the_flow_stops_when_no_token_is_left()
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        await using var host = await StartAsync(configureServices: AddSecret);
        await SaveWithSecretAsync(host, server.Endpoint);
        await AuthorizeAndListAsync(host);
        (await RecordedIssuerAsync(host)).ShouldBe(server.First.Address);
        await ForgetTokenAsync(host);

        server.SwitchToSecond();
        using var refused = await StartFlowAsync(host);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        server.Second.Requests.ShouldBeEmpty("the registration names the secret's server");
        var (_, before, after) = (await ChangesAsync(host)).ShouldHaveSingleItem();
        before.ShouldContain(server.First.Address, Case.Sensitive);
        after.ShouldContain("stopped", Case.Sensitive);
        (await RecordedIssuerAsync(host)).ShouldBe(server.First.Address);
    }

    [Fact]
    public async Task An_issuer_set_before_the_first_authorization_keeps_the_secret_from_another_server()
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        await using var host = await StartAsync(configureServices: AddSecret);
        await SaveWithSecretAsync(host, server.Endpoint, server.Second.Address);

        using var refused = await StartFlowAsync(host);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        server.First.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("login.example.test")]
    [InlineData("ftp://login.example.test")]
    [InlineData("https://user:pass@login.example.test")]
    [InlineData("https://login.example.test/?tenant=a")]
    [InlineData("https://login.example.test/#a")]
    public async Task An_issuer_that_is_not_an_authorization_server_address_is_refused(string issuer)
    {
        await using var host = await StartAsync();

        using var refused = await SaveIssuerAsync(host, issuer);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).ShouldContain("'oauthIssuer'", Case.Sensitive);
    }

    [Fact]
    public async Task A_save_that_leaves_the_issuer_out_keeps_it_and_an_empty_one_removes_it()
    {
        await using var host = await StartAsync();

        foreach (var (sent, stored) in new[] { ("https://login.example.test/a", "https://login.example.test/a"), (null, "https://login.example.test/a"), ("", null) })
        {
            using var saved = await SaveIssuerAsync(host, sent);

            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            (await RecordedIssuerAsync(host)).ShouldBe(stored);
        }
    }

    [Fact]
    public async Task A_followed_change_records_the_new_server()
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        await using var host = await StartAsync();
        await OAuthFlowClient.SaveServerAsync(host, server.Endpoint);
        await AuthorizeAndListAsync(host);
        await ForgetTokenAsync(host);
        server.SwitchToSecond();

        await AuthorizeAndListAsync(host);

        (await RecordedIssuerAsync(host)).ShouldBe(server.Second.Address);
        (await ChangesAsync(host)).ShouldHaveSingleItem().After.ShouldContain("followed", Case.Sensitive);
    }

    [Fact]
    public async Task A_registration_that_is_replaced_during_the_flow_gets_no_token_and_no_issuer()
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        await using var host = await StartAsync();
        await OAuthFlowClient.SaveServerAsync(host, server.Endpoint);
        var state = await OAuthFlowClient.StartFlowAsync(host);
        using var deleted = await host.Client.DeleteAsync(new Uri($"/tracon/api/mcp-servers/{ServerName}", UriKind.Relative));
        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await OAuthFlowClient.SaveServerAsync(host, server.Endpoint);

        (await OAuthFlowClient.CallbackAsync(host, state)).ShouldContain("Authorization failed", Case.Sensitive);

        (await RecordedIssuerAsync(host)).ShouldBeNull();
    }

    [Fact]
    public async Task Authorize_with_a_token_that_still_works_says_so()
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        await using var host = await StartAsync();
        await OAuthFlowClient.SaveServerAsync(host, server.Endpoint);
        await AuthorizeAndListAsync(host);

        using var answer = await StartFlowAsync(host);

        var body = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.ShouldBe(HttpStatusCode.Conflict, body);
        body.ShouldContain("Already authorized", Case.Sensitive);
        server.First.TokenRequests.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_flow_the_administrator_does_not_finish_leaves_the_old_token(bool declined)
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        await using var host = await StartAsync();
        await OAuthFlowClient.SaveServerAsync(host, server.Endpoint);
        await AuthorizeAndListAsync(host);

        server.SwitchToSecond();
        var state = await OAuthFlowClient.StartFlowAsync(host);

        if (declined)
        {
            using var answer = await host.Client.GetAsync(new Uri(
                $"/tracon/api/mcp-servers/{ServerName}/oauth/callback?error=access_denied&state={Uri.EscapeDataString(state)}",
                UriKind.Relative));
            (await answer.Content.ReadAsStringAsync()).ShouldContain("Authorization failed", Case.Sensitive);
        }

        server.Second.TokenRequests.ShouldBeEmpty();
        await ShouldStillHoldTheFirstTokenAsync(host, server);
    }

    [Fact]
    public async Task A_start_the_administrator_cancels_leaves_the_old_token_and_records_the_change()
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        await using var host = await StartAsync();
        await OAuthFlowClient.SaveServerAsync(host, server.Endpoint);
        await AuthorizeAndListAsync(host);

        server.SwitchToSecond();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Second.HoldMetadata = hold.Task;
        using var cancel = new CancellationTokenSource();
        var starting = host.Client.PostAsync(StartUri, content: null, cancel.Token);
        await WaitUntil.TrueAsync(() => server.Second.Requests.Count > 0, "the flow to ask the new server");
        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await starting);

        await WaitUntil.ValueAsync(
            () => ChangesAsync(host),
            static changes => changes.Count == 1,
            "the change to reach the audit trail");
        await ShouldStillHoldTheFirstTokenAsync(host, server);
        hold.SetResult();
    }

    [Fact]
    public async Task The_background_connection_does_not_follow_the_change_and_says_why()
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        await using var host = await StartAsync(configureServices: static services =>
            services.Configure<TraconMcpOptions>(static options => options.StaleToolRetention = TimeSpan.Zero));
        await OAuthFlowClient.SaveServerAsync(host, server.Endpoint);
        await AuthorizeAndListAsync(host);

        server.SwitchToSecond();
        await OAuthFlowClient.RefreshAsync(host);

        OAuthFlowClient.HasLookup(await OAuthFlowClient.ToolNamesAsync(host)).ShouldBeFalse();
        server.Second.Requests.ShouldBeEmpty();
        var line = host.Logs.Entries
            .First(static entry => entry.Contains("The authorization server of MCP server", StringComparison.Ordinal));
        line.ShouldStartWith("Warning");
        line.ShouldContain(server.First.Address, Case.Sensitive);
        line.ShouldContain(server.Second.Address, Case.Sensitive);
        line.ShouldContain("'Authorize'", Case.Sensitive);
        // Nobody asked for it, so nothing is recorded as an administrator's action.
        (await ChangesAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_new_flow_completes_when_the_redirect_reaches_the_other_instance()
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        await using var pair = await StartPairAsync();
        await OAuthFlowClient.SaveServerAsync(pair.A, server.Endpoint);
        await AuthorizeAndListAsync(pair.A);

        server.SwitchToSecond();
        var state = await OAuthFlowClient.StartFlowAsync(pair.A);
        var page = await OAuthFlowClient.CallbackAsync(pair.B, state);

        page.ShouldContain("Authorization complete", Case.Sensitive);
        server.Second.TokenRequests.ShouldHaveSingleItem();
        await OAuthFlowClient.RefreshAsync(pair.B);
        await WaitUntil.ValueAsync(() => OAuthFlowClient.ToolNamesAsync(pair.B), OAuthFlowClient.HasLookup);
    }

    // The instance that is asked to authorize never held the token itself: it reads the shared one, so it can
    // compare the servers and hold the secret back.
    [Fact]
    public async Task With_a_client_secret_the_other_instance_stops_the_flow_too()
    {
        await using var server = await SwitchableOAuthMcpServer.StartAsync();
        await using var pair = await StartPairAsync(AddSecret);
        await SaveWithSecretAsync(pair.A, server.Endpoint);
        await AuthorizeAndListAsync(pair.A);

        server.SwitchToSecond();
        using var refused = await StartFlowAsync(pair.B);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        server.Second.Requests.ShouldBeEmpty();
        var (_, _, after) = (await ChangesAsync(pair.B)).ShouldHaveSingleItem();
        after.ShouldContain("stopped", Case.Sensitive);
    }

    [Fact]
    public async Task Another_tenants_server_of_the_same_name_keeps_its_token()
    {
        await using var changed = await SwitchableOAuthMcpServer.StartAsync();
        await using var other = await SwitchableOAuthMcpServer.StartAsync();
        await using var host = await StartAsync(configure: static builder => builder.UseTenancy(static options =>
        {
            options.Enabled = true;
            options.AllowHeaderResolution = true;
        }));

        foreach (var (tenant, endpoint) in new[] { ("tenant-a", changed.Endpoint), ("tenant-b", other.Endpoint) })
        {
            using var created = await host.Client.PutAsJsonAsync(
                new Uri($"/tracon/api/tenants/{tenant}", UriKind.Relative),
                new { displayName = tenant });
            created.StatusCode.ShouldBe(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
            await OAuthFlowClient.SaveServerAsync(host, endpoint, tenant);
            await AuthorizeAndListAsync(host, tenant);
        }

        changed.SwitchToSecond();
        var state = await OAuthFlowClient.StartFlowAsync(host, "tenant-a");
        (await OAuthFlowClient.CallbackAsync(host, state)).ShouldContain("Authorization complete", Case.Sensitive);
        await OAuthFlowClient.RefreshAsync(host);

        await WaitUntil.ValueAsync(() => OAuthFlowClient.ToolNamesAsync(host, "tenant-b"), OAuthFlowClient.HasLookup);
        other.First.TokenRequests.ShouldHaveSingleItem();
        other.Second.Requests.ShouldBeEmpty();
        other.AuthorizationHeaders.Contains($"Bearer {changed.Second.AccessToken}", StringComparer.Ordinal).ShouldBeFalse();
        (await ChangesAsync(host, "tenant-b")).ShouldBeEmpty();
        (await ChangesAsync(host, "tenant-a")).ShouldHaveSingleItem();
    }

    private static Uri StartUri => new($"/tracon/api/mcp-servers/{ServerName}/oauth/start", UriKind.Relative);

    private static void AddSecret(IServiceCollection services)
        => services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { [SecretKey] = SecretValue })
            .Build());

    /// <summary>Two instances that share the token cache, as two replicas with one Redis do.</summary>
    private static Task<TwoHostFixture> StartPairAsync(Action<IServiceCollection>? configureServices = null)
    {
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var protector = McpOAuthKit.Protector();

        return TwoHostFixture.StartAsync(
            configure: static builder => builder.UseMcp(),
            configureServices: services =>
            {
                services.Configure<TraconEgressOptions>(static options => options.AllowPrivateNetworkTargets = true);
                services.Configure<TraconMcpOptions>(static options =>
                {
                    options.OAuthCallbackBaseUri = new Uri("http://localhost:5081/tracon/");
                    options.OAuthTokenStore = McpOAuthTokenStore.DistributedCache;
                });
                services.AddSingleton<IDistributedCache>(cache);
                services.AddSingleton(protector);
                services.AddSingleton(new McpOAuthDistributedTiming
                {
                    CallbackPoll = TimeSpan.FromMilliseconds(50),
                    OutcomePoll = TimeSpan.FromMilliseconds(50),
                    RefreshPoll = TimeSpan.FromMilliseconds(50),
                });
                configureServices?.Invoke(services);
            });
    }

    private static Task<HttpResponseMessage> StartFlowAsync(TraconTestHost host)
        => host.Client.PostAsync(StartUri, content: null);

    private static async Task AuthorizeAndListAsync(TraconTestHost host, string? tenant = null)
    {
        var state = await OAuthFlowClient.StartFlowAsync(host, tenant);
        (await OAuthFlowClient.CallbackAsync(host, state)).ShouldContain("Authorization complete", Case.Sensitive);

        // The catalog refresh that follows the exchange is over once the tool shows.
        await WaitUntil.ValueAsync(() => OAuthFlowClient.ToolNamesAsync(host, tenant), OAuthFlowClient.HasLookup);
    }

    /// <summary>
    /// Points the MCP server back at the first authorization server and refreshes: the first token serves again,
    /// without a new authorization.
    /// </summary>
    private static async Task ShouldStillHoldTheFirstTokenAsync(TraconTestHost host, SwitchableOAuthMcpServer server)
    {
        server.SwitchToFirst();
        var seen = server.AuthorizationHeaders.Count;

        await OAuthFlowClient.RefreshAsync(host);

        server.AuthorizationHeaders.Skip(seen).Contains($"Bearer {server.First.AccessToken}", StringComparer.Ordinal).ShouldBeTrue();
        server.First.TokenRequests.ShouldHaveSingleItem();
        OAuthFlowClient.HasLookup(await OAuthFlowClient.ToolNamesAsync(host)).ShouldBeTrue();
    }

    private static async Task ExpireStoredTokenAsync(TraconTestHost host)
    {
        var server = (await host.Services.GetRequiredService<IMcpServerStore>()
            .GetAsync("default", ServerName, TestContext.Current.CancellationToken)).ShouldNotBeNull();
        var cache = host.Services.GetRequiredService<McpOAuthTokenCacheRegistry>().GetOrCreate("default", server);
        var token = (await cache.GetTokensAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
        token.ObtainedAt = DateTimeOffset.UtcNow.AddHours(-2);

        await cache.StoreTokensAsync(token, TestContext.Current.CancellationToken);
    }

    private static Task<HttpResponseMessage> SaveIssuerAsync(TraconTestHost host, string? issuer)
        => host.Client.PutAsJsonAsync(
            new Uri($"/tracon/api/mcp-servers/{ServerName}", UriKind.Relative),
            new { endpoint = "https://mcp.example.test/mcp", oauthEnabled = true, oauthClientId = OAuthFlowClient.ClientId, oauthIssuer = issuer },
            TestContext.Current.CancellationToken);

    private static async Task<string?> RecordedIssuerAsync(TraconTestHost host)
    {
        using var document = JsonDocument.Parse(
            await host.Client.GetStringAsync(new Uri("/tracon/api/mcp-servers", UriKind.Relative), TestContext.Current.CancellationToken));

        return document.RootElement.EnumerateArray().ShouldHaveSingleItem().GetProperty("oauthIssuer").GetString();
    }

    /// <summary>Drops the stored token, as a restart does with the in-memory token store.</summary>
    private static async Task ForgetTokenAsync(TraconTestHost host)
    {
        var registry = host.Services.GetRequiredService<McpOAuthTokenCacheRegistry>();

        foreach (var (key, binding) in registry.Bindings)
        {
            await registry.RemoveAsync(key, binding, TestContext.Current.CancellationToken);
        }
    }

    private static async Task SaveWithSecretAsync(TraconTestHost host, Uri endpoint, string? issuer = null)
    {
        using var saved = await host.Client.PutAsJsonAsync(
            new Uri($"/tracon/api/mcp-servers/{ServerName}", UriKind.Relative),
            new
            {
                endpoint = endpoint.ToString(),
                enabled = true,
                oauthEnabled = true,
                oauthClientId = OAuthFlowClient.ClientId,
                oauthClientSecretConfigurationKey = SecretKey,
                oauthIssuer = issuer,
                requiresApproval = false,
            });

        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
    }

    private static async Task<IReadOnlyList<(string Entity, string Before, string After)>> ChangesAsync(
        TraconTestHost host,
        string? tenant = null)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri($"/tracon/api/audit?action={ChangeAction}", UriKind.Relative));

        if (tenant is not null)
        {
            request.Headers.Add("X-Tracon-Tenant", tenant);
        }

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var entries = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement
            : document.RootElement.GetProperty("items");

        return [.. entries.EnumerateArray().Select(static entry => (
            entry.GetProperty("entity").GetString()!,
            entry.GetProperty("before").ToString(),
            entry.GetProperty("after").ToString()))];
    }

    private static Task<TraconTestHost> StartAsync(
        Action<IServiceCollection>? configureServices = null,
        Action<ITraconBuilder>? configure = null)
        => TraconTestHost.StartAsync(
            builder =>
            {
                builder.UseMcp();
                configure?.Invoke(builder);
            },
            configureServices: services =>
            {
                services.Configure<TraconEgressOptions>(static options => options.AllowPrivateNetworkTargets = true);

                // HTTPS, so that a client ID metadata document can be published under it.
                services.Configure<TraconMcpOptions>(static options =>
                    options.OAuthCallbackBaseUri = new Uri("https://tracon.example.test/tracon/"));
                configureServices?.Invoke(services);
            });

    private sealed class HeldToken(TokenContainer token) : ITokenCache
    {
        public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult<TokenContainer?>(token);

        public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }
}
