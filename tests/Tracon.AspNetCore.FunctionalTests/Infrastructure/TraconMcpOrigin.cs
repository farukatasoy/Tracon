using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// A second Tracon on a real loopback socket that publishes its agents as MCP tools, with every MCP request it got.
/// </summary>
/// <remarks>
/// The client under test connects over a real socket (its egress guard works on one), so the in-memory test server
/// cannot be the other side.
/// </remarks>
internal sealed class TraconMcpOrigin : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<McpRequest> _requests;

    private TraconMcpOrigin(WebApplication app, Uri endpoint, ConcurrentQueue<McpRequest> requests)
    {
        _app = app;
        Endpoint = endpoint;
        _requests = requests;
    }

    /// <summary>The MCP endpoint address.</summary>
    public Uri Endpoint { get; }

    public IServiceProvider Services => _app.Services;

    /// <summary>The MCP requests received, in order.</summary>
    public IReadOnlyList<McpRequest> Requests => [.. _requests];

    /// <summary>The requests of one JSON-RPC method.</summary>
    /// <param name="method">The method name.</param>
    public IReadOnlyList<McpRequest> Sent(string method)
        => [.. _requests.Where(request => string.Equals(request.Method, method, StringComparison.Ordinal))];

    /// <summary>Starts the host.</summary>
    /// <param name="configureTracon">Registers the models, tools and agents.</param>
    /// <param name="configureMcp">The MCP server options; every agent is exposed before this runs.</param>
    /// <returns>The running host.</returns>
    public static async Task<TraconMcpOrigin> StartAsync(
        Action<ITraconBuilder> configureTracon,
        Action<TraconMcpServerOptions> configureMcp)
    {
        var requests = new ConcurrentQueue<McpRequest>();

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(static options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();

        var tracon = builder.Services.AddTracon();
        configureTracon(tracon);
        tracon.UseMcpServer(options =>
        {
            options.ExposeAllAgents = true;
            configureMcp(options);
        });

        var app = builder.Build();

        // The 2026-07-28 client names the method and, for a task request, the task id in headers.
        app.Use((context, next) =>
        {
            if (context.Request.Headers.TryGetValue("Mcp-Method", out var method))
            {
                requests.Enqueue(new McpRequest(
                    method.ToString(),
                    context.Request.Headers["Mcp-Name"].ToString(),
                    context.Request.Headers["X-Tracon-Tenant"].ToString()));
            }

            return next(context);
        });

        app.MapTracon("/tracon");
        app.MapTraconMcpServer();

        await app.StartAsync();

        return new TraconMcpOrigin(app, new Uri(app.Urls.First().TrimEnd('/') + "/tracon/mcp"), requests);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>One MCP request: its method, its <c>Mcp-Name</c> header and the tenant header it came with.</summary>
    internal sealed record McpRequest(string Method, string Name, string Tenant);
}
