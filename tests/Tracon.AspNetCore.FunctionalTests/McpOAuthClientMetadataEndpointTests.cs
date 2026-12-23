using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The anonymous client ID metadata document endpoint: off unless the host turns it on, open to the
/// authorization server without any credential, built from the configured address only, and silent about
/// which servers or tenants exist.
/// </summary>
public sealed class McpOAuthClientMetadataEndpointTests
{
    private const string CallbackBase = "https://tracon.example.test/tracon/";

    private const string NobodyPolicy = "Nobody";

    private const string Token = "a-static-token-of-this-test";

    [Fact]
    public async Task The_document_endpoint_is_off_by_default()
    {
        await using var host = await StartAsync(map: false, withOpenApi: true);

        using var response = await host.Client.GetAsync(Path("secured"));
        var document = await host.Client.GetStringAsync(new Uri("/openapi/v1.json", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        document.ShouldContain("/oauth/callback", Case.Sensitive);
        document.ShouldNotContain("client-metadata");
    }

    [Fact]
    public async Task The_document_is_served_without_a_credential_behind_a_token_and_a_policy()
    {
        await using var host = await StartAsync(secured: true);

        using var protectedRoute = await host.Client.GetAsync(new Uri("/tracon/api/agents", UriKind.Relative));
        using var response = await host.Client.GetAsync(Path("jira"));

        protectedRoute.StatusCode.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/json");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        root.GetProperty("client_id").GetString().ShouldBe(CallbackBase + "api/mcp-servers/jira/oauth/client-metadata");
        root.GetProperty("redirect_uris").EnumerateArray().Select(static uri => uri.GetString())
            .ShouldBe([CallbackBase + "api/mcp-servers/jira/oauth/callback"]);
        root.GetProperty("client_name").GetString().ShouldNotBeNullOrWhiteSpace();
        root.GetProperty("grant_types").EnumerateArray().Select(static value => value.GetString())
            .ShouldBe(["authorization_code", "refresh_token"]);
        root.GetProperty("response_types").EnumerateArray().Select(static value => value.GetString()).ShouldBe(["code"]);
        root.GetProperty("token_endpoint_auth_method").GetString().ShouldBe("none");
        root.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Select(static value => value.GetString())
            .ShouldBe(["none"]);
        root.TryGetProperty("client_secret", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task A_remote_caller_reads_the_document_while_remote_access_is_off()
    {
        await using var host = await StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Get, Path("jira"));
        request.Headers.Add(TraconTestHost.RemoteIpHeader, "203.0.113.20");
        request.Headers.Add("X-Forwarded-For", "203.0.113.20");

        using var response = await host.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_request_host_does_not_change_the_document()
    {
        await using var host = await StartAsync();

        var plain = await host.Client.GetStringAsync(Path("jira"));

        using var request = new HttpRequestMessage(HttpMethod.Get, Path("jira"));
        request.Headers.Host = "attacker.example";
        request.Headers.Add("X-Forwarded-Host", "attacker.example");
        request.Headers.Add("X-Forwarded-Proto", "http");

        using var spoofed = await host.Client.SendAsync(request);

        (await spoofed.Content.ReadAsStringAsync()).ShouldBe(plain);
        plain.ShouldNotContain("attacker.example");
    }

    [Fact]
    public async Task The_answer_reads_no_store_and_is_the_same_for_every_server_name()
    {
        var servers = new CountingMcpServerStore();
        await using var host = await StartAsync(store: servers);

        foreach (var tenant in new[] { "default", "another-tenant" })
        {
            await servers.SaveAsync(new McpServerDefinition
            {
                Id = Guid.Empty,
                TenantId = tenant,
                Name = tenant + "-server",
                Endpoint = new Uri("https://mcp.example.com/mcp"),
                OAuthEnabled = true,
                OAuthClientRegistration = McpOAuthClientRegistration.ClientMetadataDocument,
                Enabled = false,
            });
        }

        // The catalog's own first listing has happened once it lists; nothing else reads the store afterwards.
        await WaitUntil.ValueAsync(() => Task.FromResult(servers.Lists), static count => count > 0);
        var lists = servers.Lists;
        var gets = servers.Gets;

        var mine = await ReadAsync(host, "default-server");
        var foreign = await ReadAsync(host, "another-tenant-server");
        var missing = await ReadAsync(host, "no-such-server");

        mine.Replace("default-server", "X", StringComparison.Ordinal).ShouldBe(missing.Replace("no-such-server", "X", StringComparison.Ordinal));
        foreign.Replace("another-tenant-server", "X", StringComparison.Ordinal).ShouldBe(missing.Replace("no-such-server", "X", StringComparison.Ordinal));
        servers.Lists.ShouldBe(lists);
        servers.Gets.ShouldBe(gets);
    }

    [Theory]
    [InlineData("a.b")]
    [InlineData("name with space")]
    [InlineData("caf%C3%A9")]
    public async Task A_name_that_is_not_a_server_name_has_no_document(string name)
    {
        await using var host = await StartAsync();

        using var response = await host.Client.GetAsync(Path(name));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_name_longer_than_a_stored_name_has_no_document()
    {
        await using var host = await StartAsync();

        using var longest = await host.Client.GetAsync(Path(new string('a', 200)));
        using var tooLong = await host.Client.GetAsync(Path(new string('a', 201)));

        longest.StatusCode.ShouldBe(HttpStatusCode.OK);
        tooLong.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://tracon.example.test/tracon/")]
    [InlineData("https://someone:something@tracon.example.test/tracon/")]
    public async Task A_callback_base_that_cannot_carry_a_document_answers_not_found(string? callbackBase)
    {
        await using var host = await StartAsync(callbackBase: callbackBase);

        using var response = await host.Client.GetAsync(Path("jira"));
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, body);
        body.ShouldNotContain("something");
    }

    private static Uri Path(string name) => new($"/tracon/api/mcp-servers/{name}/oauth/client-metadata", UriKind.Relative);

    private static async Task<string> ReadAsync(TraconTestHost host, string name)
    {
        using var response = await host.Client.GetAsync(Path(name));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return await response.Content.ReadAsStringAsync();
    }

    private static Task<TraconTestHost> StartAsync(
        bool map = true,
        bool secured = false,
        bool withOpenApi = false,
        string? callbackBase = CallbackBase,
        IMcpServerStore? store = null)
        => TraconTestHost.StartAsync(
            static builder => builder.UseMcp(),
            withOpenApi: withOpenApi,
            configureEndpoints: options =>
            {
                options.MapMcpOAuthClientMetadata = map;

                if (secured)
                {
                    options.AuthToken = Token;
                    options.RequireAuthorization(NobodyPolicy);
                }
            },
            configureServices: services =>
            {
                services.Configure<TraconMcpOptions>(options =>
                {
                    options.OAuthCallbackBaseUri = callbackBase is null ? null : new Uri(callbackBase);
                    options.RefreshInterval = TimeSpan.FromHours(1);
                });

                if (store is not null)
                {
                    services.AddSingleton(store);
                }

                if (secured)
                {
                    services
                        .AddAuthentication(EndpointAuthorizationMatrixTests.RoleHeaderAuthenticationHandler.SchemeName)
                        .AddScheme<AuthenticationSchemeOptions, EndpointAuthorizationMatrixTests.RoleHeaderAuthenticationHandler>(
                            EndpointAuthorizationMatrixTests.RoleHeaderAuthenticationHandler.SchemeName,
                            configureOptions: null);
                    services.AddAuthorizationBuilder()
                        .AddPolicy(NobodyPolicy, static builder => builder.RequireRole("nobody"))
                        .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireRole("nobody").Build());
                }
            });

    /// <summary>The in-memory MCP server store, counting every read.</summary>
    private sealed class CountingMcpServerStore : IMcpServerStore
    {
        private readonly InMemoryMcpServerStore _inner = new();
        private int _lists;
        private int _gets;

        public int Lists => Volatile.Read(ref _lists);

        public int Gets => Volatile.Read(ref _gets);

        public ValueTask<IReadOnlyList<McpServerDefinition>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _lists);

            return _inner.ListAsync(tenantId, cancellationToken);
        }

        public ValueTask<McpServerDefinition?> GetAsync(string tenantId, string name, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _gets);

            return _inner.GetAsync(tenantId, name, cancellationToken);
        }

        public ValueTask<McpServerDefinition> SaveAsync(McpServerDefinition server, CancellationToken cancellationToken = default)
            => _inner.SaveAsync(server, cancellationToken);

        public ValueTask<bool> TrySetOAuthIssuerAsync(
            string tenantId,
            Guid serverId,
            string? expected,
            string issuer,
            CancellationToken cancellationToken = default)
            => _inner.TrySetOAuthIssuerAsync(tenantId, serverId, expected, issuer, cancellationToken);

        public ValueTask<bool> DeleteAsync(string tenantId, string name, CancellationToken cancellationToken = default)
            => _inner.DeleteAsync(tenantId, name, cancellationToken);
    }
}
