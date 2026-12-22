using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Tracon.Tests.Shared;

/// <summary>
/// A real MCP server on loopback whose one tool, <c>work</c>, does what the test scripts and reports progress
/// with awaited notifications, so the reports leave the server in order.
/// </summary>
/// <remarks>
/// <see cref="Work"/> gets each call with its arguments and its progress token; a test reports through it and
/// holds the call until it has seen what it waits for. <see cref="Tokens"/> keeps the progress token every call
/// came with, <see langword="null"/> for a call without one: that is the wire-level proof that Tracon asked for
/// progress, or did not.
/// </remarks>
internal sealed class ProgressMcpServer : IAsyncDisposable
{
    /// <summary>The server's one tool.</summary>
    public const string Tool = "work";

    private readonly WebApplication _app;
    private readonly ConcurrentQueue<string?> _tokens = new();
    private int _disposed;

    private ProgressMcpServer(WebApplication app, Uri endpoint)
    {
        _app = app;
        Endpoint = endpoint;
    }

    /// <summary>The MCP endpoint address.</summary>
    public Uri Endpoint { get; private set; }

    /// <summary>What a call does; its return value is the tool's result.</summary>
    public Func<ProgressCall, Task<string>> Work { get; set; } = static _ => Task.FromResult("done");

    /// <summary>The progress token of every call, in order; <see langword="null"/> for a call without one.</summary>
    public IReadOnlyList<string?> Tokens => [.. _tokens];

    /// <summary>Starts a server.</summary>
    /// <param name="configure">More of the server's setup, such as the Tasks extension.</param>
    /// <param name="received">Sees the body of every request the server gets, before it is handled.</param>
    /// <returns>The running server.</returns>
    public static async Task<ProgressMcpServer> StartAsync(
        Action<IMcpServerBuilder>? configure = null,
        Action<string>? received = null)
    {
        ProgressMcpServer? server = null;

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();

        var mcp = builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools(
            [
                McpServerTool.Create(
                    [Description("Does a long piece of work.")] async (RequestContext<CallToolRequestParams> context, string? who = null) =>
                    {
                        var call = new ProgressCall(context, who);
                        server!._tokens.Enqueue(call.Token);

                        return await server.Work(call);
                    },
                    new McpServerToolCreateOptions { Name = Tool }),
            ]);

        configure?.Invoke(mcp);

        var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");

        if (received is not null)
        {
            app.Use(async (context, next) =>
            {
                context.Request.EnableBuffering();

                using (var reader = new StreamReader(context.Request.Body, leaveOpen: true))
                {
                    received(await reader.ReadToEndAsync(context.RequestAborted));
                }

                context.Request.Body.Position = 0;
                await next();
            });
        }

        app.MapMcp("/mcp");

        server = new ProgressMcpServer(app, new Uri("http://127.0.0.1/"));
        await app.StartAsync();
        server.Endpoint = new Uri(app.Urls.First().TrimEnd('/') + "/mcp");

        return server;
    }

    /// <summary>Stops the server.</summary>
    /// <returns>A task that completes when the server is stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>One call of the tool.</summary>
    internal sealed class ProgressCall(RequestContext<CallToolRequestParams> context, string? who)
    {
        /// <summary>The <c>who</c> argument.</summary>
        public string? Who => who;

        /// <summary>The progress token the request carried.</summary>
        public string? Token => context.Params?.ProgressToken?.ToString();

        /// <summary>The request the call came with, for a tool that asks for input.</summary>
        public CallToolRequestParams Request => context.Params!;

        /// <summary>Sends a progress notification for this call; a call without a token sends none.</summary>
        /// <param name="progress">The progress.</param>
        /// <param name="total">The total.</param>
        /// <param name="message">The message.</param>
        /// <returns>A task that completes when the notification is written.</returns>
        public Task ReportAsync(float progress, float? total = null, string? message = null)
            => context.Params?.ProgressToken is { } token
                ? context.Server.NotifyProgressAsync(token, new ProgressNotificationValue { Progress = progress, Total = total, Message = message })
                : Task.CompletedTask;
    }
}
