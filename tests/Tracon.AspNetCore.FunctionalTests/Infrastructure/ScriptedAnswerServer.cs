using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>A local HTTP server that answers every request with what the test writes and keeps the JSON it was sent.</summary>
internal sealed class ScriptedAnswerServer(WebApplication app, Uri baseAddress, ConcurrentQueue<JsonNode> bodies) : IAsyncDisposable
{
    /// <summary>Gets the address of the server.</summary>
    public Uri BaseAddress { get; } = baseAddress;

    /// <summary>Gets the JSON bodies received, in order.</summary>
    public IReadOnlyCollection<JsonNode> Bodies => bodies;

    /// <summary>Starts a server on a free loopback port.</summary>
    /// <param name="answer">Writes the response; the status is <c>200</c> and the type JSON until it says otherwise.</param>
    /// <returns>The running server.</returns>
    public static async Task<ScriptedAnswerServer> StartAsync(Func<HttpContext, Task> answer)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var bodies = new ConcurrentQueue<JsonNode>();
        var app = builder.Build();

        app.Run(async context =>
        {
            // The answer may depend on the body, so it stays readable after it was recorded.
            context.Request.EnableBuffering();

            if (await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted) is { } body)
            {
                bodies.Enqueue(body);
            }

            context.Response.ContentType = "application/json";
            await answer(context);
        });

        await app.StartAsync();

        return new ScriptedAnswerServer(app, new Uri($"{app.Urls.First()}/v1/"), bodies);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
