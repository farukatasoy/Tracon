using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An installation that names its own identity (<c>Tracon:Identity:Name = "acme"</c>) shows that name on every wire
/// surface and no longer answers to the default names: headers, the API key prefix, the voice sub-protocols and the
/// MCP server's name and tool prefix.
/// </summary>
public sealed class ExternalIdentityOverrideTests
{
    private const string Agent = "kod-agent";
    private const string TriggerSecretKey = "Tracon:TriggerSecrets:Slack";
    private const string TriggerSecret = "whsec_identity";
    private const string HostScheme = "HostSession";
    private const string HostUserHeader = "X-Test-Host-User";

    [Fact]
    public async Task A_known_caller_reads_the_protocol_names_and_an_unknown_one_reads_none()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: Acme,
            configureEndpoints: static options =>
            {
                options.AllowRemoteAccess = true;
                options.AuthToken = "identity-token-41c2";
            });

        using var known = Meta("identity-token-41c2", remote: null);
        using var unknown = Meta(token: null, remote: "203.0.113.20");

        var protocol = (await SendJsonAsync(host, known)).GetProperty("protocol");
        var narrow = await SendJsonAsync(host, unknown);

        protocol.GetProperty("targetTenantHeader").GetString().ShouldBe("X-Acme-Target-Tenant");
        protocol.GetProperty("voiceSubProtocol").GetString().ShouldBe("acme.voice.v1");
        protocol.GetProperty("voiceTokenSubProtocolPrefix").GetString().ShouldBe("acme.token.");
        protocol.GetProperty("unresolvedConversationsHeader").GetString().ShouldBe("X-Acme-Unresolved-Conversations");
        narrow.GetProperty("protocol").ValueKind.ShouldBe(JsonValueKind.Null, "the names are installation detail");
    }

    [Fact]
    public async Task A_new_api_key_starts_with_the_identity_prefix_and_a_key_issued_before_keeps_working()
    {
        var before = new InMemoryApiKeyStore();
        var issuedBefore = await before.CreateAsync(
            new ApiKeyDraft { TenantId = "default", Name = "before", Scopes = [ApiKeyScope.RunsRead] },
            TestContext.Current.CancellationToken);

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: Acme,
            configureServices: services => services.AddSingleton<IApiKeyStore>(before));

        // The store the application registered keeps its own prefix: what is checked here is that the request path
        // does not ask for the installation's prefix before it looks a key up.
        using var read = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/runs", UriKind.Relative));
        read.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuedBefore.PlaintextKey);

        using var accepted = await host.Client.SendAsync(read, TestContext.Current.CancellationToken);

        accepted.StatusCode.ShouldBe(HttpStatusCode.OK, "a key is found by its hash, whatever it starts with");

        await using var fresh = await TraconTestHost.StartAsync(configureTracon: Acme);

        using var response = await fresh.Client.PostAsJsonAsync(
            "/tracon/api/api-keys",
            new { name = "ci", scopes = new[] { "RunsRead" } },
            TestContext.Current.CancellationToken);

        var created = (await response.Content.ReadFromJsonAsync<ApiKeyCreationResult>(TestContext.Current.CancellationToken)).ShouldNotBeNull();

        created.PlaintextKey.ShouldStartWith("acme_default_");
        created.Record.KeyPrefix.ShouldStartWith("acme_");
    }

    [Fact]
    public async Task An_identified_caller_with_a_key_shaped_value_is_judged_by_the_identity_prefix()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: Acme,
            configureServices: static services => services
                .AddAuthentication(HostScheme)
                .AddScheme<AuthenticationSchemeOptions, HostSessionHandler>(HostScheme, configureOptions: null));

        var store = host.Services.GetRequiredService<IApiKeyStore>();
        var revoked = await store.CreateAsync(
            new ApiKeyDraft { TenantId = "default", Name = "old", Scopes = [ApiKeyScope.RunsRead] },
            TestContext.Current.CancellationToken);
        await store.RevokeAsync("default", revoked.Record.Id, TestContext.Current.CancellationToken);

        var (refused, _) = await SendAsHostUserAsync(host, revoked.PlaintextKey);
        var (hostToken, _) = await SendAsHostUserAsync(host, "ap_not-a-key-of-this-installation");

        refused.ShouldBe(HttpStatusCode.Unauthorized, "a revoked key of this installation never runs with the caller's wider rights");
        hostToken.ShouldBe(HttpStatusCode.OK, "under another identity the default prefix is no key shape: the value is the host's");
    }

    [Fact]
    public async Task The_tenant_header_follows_the_identity_unless_the_application_names_one()
    {
        await using var derived = await TraconTestHost.StartAsync(builder =>
        {
            Acme(builder);
            builder.UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
            });
        });

        (await ReadTenantAsync(derived, "X-Acme-Tenant", "tenant-b")).ShouldBe("tenant-b");
        (await ReadTenantAsync(derived, "X-Tracon-Tenant", "tenant-b")).ShouldBe("default", "the default name is no header of this installation");

        await using var named = await TraconTestHost.StartAsync(builder =>
        {
            Acme(builder);
            builder.UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
                options.HeaderName = "X-Org";
            });
        });

        (await ReadTenantAsync(named, "X-Org", "tenant-c")).ShouldBe("tenant-c");
        (await ReadTenantAsync(named, "X-Acme-Tenant", "tenant-c")).ShouldBe("default", "the header the application named wins");
    }

    [Fact]
    public async Task An_inbound_trigger_is_signed_with_the_identity_headers()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: Acme,
            configureServices: static services => services.AddSingleton<IConfiguration>(
                new ConfigurationBuilder().AddInMemoryCollection([new(TriggerSecretKey, TriggerSecret)]).Build()));

        using var saved = await host.Client.PutAsJsonAsync(
            "/tracon/api/triggers/slack",
            new { targetKind = "agent", targetName = "demo", signingSecretConfigurationName = TriggerSecretKey, enabled = true },
            TestContext.Current.CancellationToken);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK);

        var acmeNames = await SendTriggerAsync(host, "X-Acme-Timestamp", "X-Acme-Signature");
        var defaultNames = await SendTriggerAsync(host, "X-Tracon-Timestamp", "X-Tracon-Signature");

        defaultNames.ShouldBe(HttpStatusCode.Unauthorized, "the default names carry no signature for this installation");
        acmeNames.ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task A_webhook_subscription_may_not_carry_the_identity_headers_and_may_carry_the_default_names()
    {
        await using var host = await TraconTestHost.StartAsync(configureTracon: Acme);

        var reserved = await SaveSubscriptionAsync(host, "X-Acme-Signature");
        var ordinary = await SaveSubscriptionAsync(host, "X-Tracon-Signature");

        reserved.Status.ShouldBe(HttpStatusCode.BadRequest, reserved.Body);
        reserved.Body.ShouldContain("names a header the server sets itself");
        ordinary.Status.ShouldBe(HttpStatusCode.OK, "under another identity the default name is an ordinary header");
    }

    [Fact]
    public async Task The_export_counts_unresolved_conversations_in_the_identity_header()
    {
        using var database = new TempSqliteDatabase("identity-data-subject-export");
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                Acme(builder);
                builder.UseSqlite(database.ConnectionString);
            },
            configureServices: static services => services.AddSingleton<IDataSubjectResolver>(new EmptyScopeResolver()));

        using var response = await host.Client.GetAsync(
            new Uri("/tracon/api/data-subjects/subject/export", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.GetValues("X-Acme-Unresolved-Conversations").ShouldHaveSingleItem().ShouldBe("0");
        response.Headers.Contains("X-Tracon-Unresolved-Conversations").ShouldBeFalse();
    }

    [Fact]
    public async Task The_voice_socket_speaks_the_identity_sub_protocols_and_refuses_the_default_ones()
    {
        var provider = new StubVoiceProvider();

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                Acme(builder);
                builder.AddAgent(TestData.Definition(Agent))
                    .UseVoiceConversation(static options => options.OutputMediaType = "audio/mpeg");
            },

            // A static token makes a credential required, so a sub-protocol the socket does not read is a missing one.
            configureEndpoints: static options => options.AuthToken = "voice-static-token-9d0e",
            configureServices: services =>
            {
                services.AddSingleton<ISpeechTranscriber>(provider);
                services.AddSingleton<ISpeechSynthesizer>(provider);
            });

        var key = (await host.Services.GetRequiredService<IApiKeyStore>().CreateAsync(
            new ApiKeyDraft { TenantId = "default", Name = "voice", Scopes = [ApiKeyScope.RunsWrite] },
            TestContext.Current.CancellationToken)).PlaintextKey;

        using var socket = await ConnectVoiceAsync(host, "acme.voice.v1", "acme.token." + key);

        socket.State.ShouldBe(WebSocketState.Open);
        socket.SubProtocol.ShouldBe("acme.voice.v1");

        var refused = await Should.ThrowAsync<InvalidOperationException>(
            async () => await ConnectVoiceAsync(host, "tracon.voice.v1", "tracon.token." + key));

        refused.Message.ShouldContain("401", customMessage: "the default token prefix carries no credential for this installation");
    }

    [Fact]
    public async Task The_mcp_server_reports_the_identity_and_prefixes_its_tools_with_it()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                Acme(builder);
                builder.AddAgent(TestData.Definition(Agent))
                    .UseMcpServer(static options => options.ExposedAgents.Add(Agent));
            },
            configureAfterMap: static app => app.MapTraconMcpServer());

        var serverInfo = await InitializeAsync(host);
        var (_, tools) = await McpTestClient.SendAsync(host.Client, "/tracon/mcp", "tools/list");

        serverInfo.GetProperty("name").GetString().ShouldBe("acme");
        serverInfo.GetProperty("version").GetString().ShouldBe("1.0.0", "the library build is not shown");
        tools!.Value.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(static tool => tool.GetProperty("name").GetString())
            .ShouldBe([$"acme_{Agent}"]);
    }

    [Fact]
    public async Task What_the_application_sets_on_the_mcp_server_wins_over_the_identity()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                Acme(builder);
                builder.AddAgent(TestData.Definition(Agent))
                    .UseMcpServer(static options =>
                    {
                        options.ExposedAgents.Add(Agent);
                        options.ToolNamePrefix = "agents";
                    });

                // Registered after UseMcpServer, as an application that configures the SDK itself usually does.
                builder.Services.Configure<McpServerOptions>(static options =>
                    options.ServerInfo = new Implementation { Name = "acme-gateway", Version = "9.1" });
            },
            configureAfterMap: static app => app.MapTraconMcpServer());

        var serverInfo = await InitializeAsync(host);
        var (_, tools) = await McpTestClient.SendAsync(host.Client, "/tracon/mcp", "tools/list");

        serverInfo.GetProperty("name").GetString().ShouldBe("acme-gateway");
        tools!.Value.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(static tool => tool.GetProperty("name").GetString())
            .ShouldBe([$"agents_{Agent}"]);
    }

    [Fact]
    public async Task The_mcp_server_of_the_default_identity_does_not_name_the_host_application()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder => builder
                .AddAgent(TestData.Definition(Agent))
                .UseMcpServer(static options => options.ExposedAgents.Add(Agent)),
            configureAfterMap: static app => app.MapTraconMcpServer());

        var serverInfo = await InitializeAsync(host);

        serverInfo.GetProperty("name").GetString().ShouldBe("tracon");
        serverInfo.GetProperty("version").GetString().ShouldBe("1.0.0");
    }

    [Fact]
    public async Task The_live_document_names_the_export_header_of_the_identity()
    {
        await using var host = await OpenApiSnapshotTests.StartFullSurfaceHostAsync(configureMoreTracon: Acme);

        using var response = await host.Client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative), TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        var document = await TraconTestHost.ReadJsonAsync(response);
        var headers = OpenApiTestHelpers.FindByOperationId(document, "TraconExportDataSubject")
            .GetProperty("responses").GetProperty("200").GetProperty("headers");

        headers.EnumerateObject().Select(static header => header.Name).ShouldBe(["X-Acme-Unresolved-Conversations"]);
    }

    private static void Acme(ITraconBuilder builder)
        => builder.Services.Configure<TraconOptions>(static options => options.Identity.Name = "acme");

    private static HttpRequestMessage Meta(string? token, string? remote)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/meta", UriKind.Relative));

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (remote is not null)
        {
            request.Headers.Add(TraconTestHost.RemoteIpHeader, remote);
        }

        return request;
    }

    private static async Task<JsonElement> SendJsonAsync(TraconTestHost host, HttpRequestMessage request)
    {
        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        return await TraconTestHost.ReadJsonAsync(response);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsHostUserAsync(TraconTestHost host, string bearer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/runs", UriKind.Relative));
        request.Headers.Add(HostUserHeader, "operator");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<(HttpStatusCode Status, string Body)> SaveSubscriptionAsync(TraconTestHost host, string header)
    {
        using var response = await host.Client.PutAsJsonAsync(
            "/tracon/api/webhooks/orders",
            new
            {
                url = "https://8.8.8.8/orders",
                events = new[] { WebhookEvents.RunCompleted },
                headerConfigurationKeys = new Dictionary<string, string>(StringComparer.Ordinal) { [header] = "Tracon:WebhookSecrets:orders-header" },
            },
            TestContext.Current.CancellationToken);

        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<string> ReadTenantAsync(TraconTestHost host, string header, string tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/tenants/current", UriKind.Relative));
        request.Headers.Add(header, tenant);

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        return (await response.Content.ReadFromJsonAsync<CurrentTenantResponse>(TestContext.Current.CancellationToken)).ShouldNotBeNull().TenantId;
    }

    private static async Task<HttpStatusCode> SendTriggerAsync(TraconTestHost host, string timestampHeader, string signatureHeader)
    {
        const string body = """{"event":{"text":"hello"}}""";
        var timestamp = DateTimeOffset.UtcNow;

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/triggers/default/slack", UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        request.Headers.Add(timestampHeader, timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(signatureHeader, WebhookSigner.Sign(body, timestamp, TriggerSecret));

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        return response.StatusCode;
    }

    private static async Task<WebSocket> ConnectVoiceAsync(TraconTestHost host, string subProtocol, string tokenProtocol)
    {
        var client = host.CreateWebSocketClient();
        client.SubProtocols.Add(subProtocol);
        client.SubProtocols.Add(tokenProtocol);

        return await client.ConnectAsync(
            new Uri("http://localhost/tracon/api/voice/sessions/session-1/stream"),
            TestContext.Current.CancellationToken);
    }

    private static async Task<JsonElement> InitializeAsync(TraconTestHost host)
    {
        var (response, body) = await McpTestClient.SendAsync(
            host.Client,
            "/tracon/mcp",
            "initialize",
            new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { },
                clientInfo = new { name = "probe", version = "1" },
            });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return body.ShouldNotBeNull().GetProperty("result").GetProperty("serverInfo");
    }

    private sealed class EmptyScopeResolver : IDataSubjectResolver
    {
        public ValueTask<DataSubjectScope> ResolveAsync(string subjectId, string tenantId, CancellationToken cancellationToken = default)
            => new(new DataSubjectScope { SessionIds = [], RunIds = [], ConversationIds = [] });
    }

    /// <summary>Identifies a caller the way a cookie session does: from a header of its own, never from the bearer value.</summary>
    private sealed class HostSessionHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers[HostUserHeader].ToString() is not { Length: > 0 } user)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], HostScheme);

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), HostScheme)));
        }
    }
}
