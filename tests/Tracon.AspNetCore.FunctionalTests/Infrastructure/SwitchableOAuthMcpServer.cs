using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// A real MCP server on loopback that names one of TWO real authorization servers, and can be moved from
/// the first to the second while a test runs.
/// </summary>
/// <remarks>
/// <para>
/// The MCP server answers <c>/mcp</c> only with the access token of the authorization server it names now,
/// so a token of the other one is refused with <c>401</c>. Each authorization server counts every request
/// that reaches it, whatever the path: "the new server received nothing" is that count being zero.
/// </para>
/// </remarks>
internal sealed class SwitchableOAuthMcpServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<string> _authorizationHeaders;
    private volatile FakeAuthorizationServer _current;

    private SwitchableOAuthMcpServer(
        WebApplication app,
        Uri endpoint,
        FakeAuthorizationServer first,
        FakeAuthorizationServer second,
        ConcurrentQueue<string> authorizationHeaders)
    {
        _app = app;
        Endpoint = endpoint;
        First = first;
        Second = second;
        _current = first;
        _authorizationHeaders = authorizationHeaders;
    }

    /// <summary>The MCP endpoint address.</summary>
    public Uri Endpoint { get; }

    /// <summary>The authorization server the MCP server names until <see cref="SwitchToSecond"/>.</summary>
    public FakeAuthorizationServer First { get; }

    /// <summary>The authorization server the MCP server names after <see cref="SwitchToSecond"/>.</summary>
    public FakeAuthorizationServer Second { get; }

    /// <summary>Every <c>Authorization</c> header value that reached <c>/mcp</c>, empty when absent.</summary>
    public IReadOnlyCollection<string> AuthorizationHeaders => [.. _authorizationHeaders];

    /// <summary>Makes the MCP server name the second authorization server and refuse the first one's token.</summary>
    public void SwitchToSecond() => _current = Second;

    /// <summary>Makes the MCP server name the first authorization server again.</summary>
    public void SwitchToFirst() => _current = First;

    public static async Task<SwitchableOAuthMcpServer> StartAsync()
    {
        var first = await FakeAuthorizationServer.StartAsync("first");
        var second = await FakeAuthorizationServer.StartAsync("second");
        var authorizationHeaders = new ConcurrentQueue<string>();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();

        builder.Services.AddMcpServer()
            .WithHttpTransport()
            .WithTools([McpServerTool.Create(
                [Description("Looks the value up.")] () => "forty-two",
                new McpServerToolCreateOptions { Name = "lookup" })]);

        var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");

        string Base() => app.Urls.First().TrimEnd('/');

        SwitchableOAuthMcpServer? self = null;

        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/mcp", StringComparison.Ordinal))
            {
                await next(context);

                return;
            }

            var header = context.Request.Headers.Authorization.ToString();
            authorizationHeaders.Enqueue(header);

            if (!string.Equals(header, $"Bearer {self!._current.AccessToken}", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate =
                    $"Bearer resource_metadata=\"{Base()}/.well-known/oauth-protected-resource/mcp\"";

                return;
            }

            await next(context);
        });

        IResult Metadata() => Results.Json(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["resource"] = $"{Base()}/mcp",
            ["authorization_servers"] = new[] { self!._current.Address },
        });

        app.MapGet("/.well-known/oauth-protected-resource/{**rest}", Metadata);
        app.MapGet("/.well-known/oauth-protected-resource", Metadata);
        app.MapMcp("/mcp");
        await app.StartAsync();

        self = new SwitchableOAuthMcpServer(app, new Uri($"{Base()}/mcp"), first, second, authorizationHeaders);

        return self;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await First.DisposeAsync();
        await Second.DisposeAsync();
    }
}

/// <summary>A real authorization server on loopback that issues one access token and records what it is asked.</summary>
internal sealed class FakeAuthorizationServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<string> _paths;
    private readonly ConcurrentQueue<TokenRequest> _tokenRequests;

    private FakeAuthorizationServer(
        WebApplication app,
        string address,
        string accessToken,
        ConcurrentQueue<string> paths,
        ConcurrentQueue<TokenRequest> tokenRequests)
    {
        _app = app;
        Address = address;
        AccessToken = accessToken;
        _paths = paths;
        _tokenRequests = tokenRequests;
    }

    /// <summary>The issuer: what the MCP server names in <c>authorization_servers</c>.</summary>
    public string Address { get; }

    /// <summary>The access token this server issues.</summary>
    public string AccessToken { get; }

    /// <summary>The path of every request that reached the server, whatever it was.</summary>
    public IReadOnlyCollection<string> Requests => [.. _paths];

    /// <summary>Every request that reached the token endpoint.</summary>
    public IReadOnlyCollection<TokenRequest> TokenRequests => [.. _tokenRequests];

    /// <summary>When set, the metadata document waits for it before it answers.</summary>
    public Task? HoldMetadata { get; set; }

    public static async Task<FakeAuthorizationServer> StartAsync(string name)
    {
        var accessToken = $"access-{name}-{Guid.NewGuid():N}";
        var paths = new ConcurrentQueue<string>();
        var tokenRequests = new ConcurrentQueue<TokenRequest>();
        FakeAuthorizationServer? self = null;

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();

        var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");

        string Base() => app.Urls.First().TrimEnd('/');

        app.Use(async (context, next) =>
        {
            paths.Enqueue(context.Request.Path.Value ?? string.Empty);
            await next(context);
        });

        async Task<IResult> Metadata(HttpContext context)
        {
            if (self!.HoldMetadata is { } hold)
            {
                await hold.WaitAsync(context.RequestAborted);
            }

            return Results.Json(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["issuer"] = Base(),
                ["authorization_endpoint"] = $"{Base()}/authorize",
                ["token_endpoint"] = $"{Base()}/token",
                ["response_types_supported"] = new[] { "code" },
                ["code_challenge_methods_supported"] = new[] { "S256" },
            });
        }

        app.MapGet("/.well-known/oauth-authorization-server", (Delegate)Metadata);
        app.MapGet("/.well-known/openid-configuration", (Delegate)Metadata);
        app.MapPost("/token", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();

            tokenRequests.Enqueue(new TokenRequest(
                form["grant_type"].ToString(),
                form["client_id"].ToString(),
                $"{form["client_secret"]} {context.Request.Headers.Authorization}".Trim()));

            return Results.Json(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["access_token"] = accessToken,
                ["token_type"] = "Bearer",
                ["expires_in"] = 3600,
                ["refresh_token"] = $"refresh-{name}",
            });
        });

        await app.StartAsync();

        self = new FakeAuthorizationServer(app, Base(), accessToken, paths, tokenRequests);

        return self;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>One request that reached the token endpoint.</summary>
    /// <param name="GrantType">The <c>grant_type</c> form value.</param>
    /// <param name="ClientId">The <c>client_id</c> form value.</param>
    /// <param name="Credential">The client secret as sent: the form value and the header.</param>
    internal sealed record TokenRequest(string GrantType, string ClientId, string Credential);
}
