using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// The three Azure AI Content Safety operations on a real local HTTP server, for a host that runs the real guard.
/// </summary>
/// <remarks>
/// A text that carries <see cref="AttackMarker"/> is an attack to Prompt Shields, one that carries
/// <see cref="HarmMarker"/> is rated violent, and an image whose bytes carry <see cref="HarmMarker"/> is rated violent.
/// Everything else is clean. No test reaches Azure.
/// </remarks>
internal sealed class FakeContentSafetyServer : IAsyncDisposable
{
    internal const string AttackMarker = "ATTACK-MARKER";
    internal const string HarmMarker = "HARM-MARKER";

    private readonly WebApplication _app;
    private readonly List<(string Operation, string Body)> _requests = [];

    private FakeContentSafetyServer(WebApplication app) => _app = app;

    public Uri Endpoint { get; private set; } = null!;

    /// <summary>The HTTP status every operation answers with; 200 answers a verdict.</summary>
    public int StatusCode { get; set; } = StatusCodes.Status200OK;

    /// <summary>Whether a request is held open instead of answered.</summary>
    public bool Hang { get; set; }

    public IReadOnlyList<(string Operation, string Body)> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public static async Task<FakeContentSafetyServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var server = new FakeContentSafetyServer(app);

        app.MapPost("/contentsafety/{operation}", server.AnswerAsync);

        await app.StartAsync();
        server.Endpoint = new Uri(app.Urls.Single() + "/");

        return server;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task AnswerAsync(HttpContext context, string operation)
    {
        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync(context.RequestAborted);

        lock (_requests)
        {
            _requests.Add((operation, body));
        }

        if (Hang)
        {
            await Task.Delay(Timeout.Infinite, context.RequestAborted); // delay: simulated
        }

        context.Response.StatusCode = StatusCode;

        if (StatusCode != StatusCodes.Status200OK)
        {
            return;
        }

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(Answer(operation, body), context.RequestAborted);
    }

    private static string Answer(string operation, string body)
    {
        using var json = JsonDocument.Parse(body);

        if (string.Equals(operation, "text:shieldPrompt", StringComparison.Ordinal))
        {
            var analysis = body.Contains(AttackMarker, StringComparison.Ordinal)
                ? """{"attackDetected":true}"""
                : """{"attackDetected":false}""";

            return json.RootElement.TryGetProperty("documents", out _)
                ? "{\"documentsAnalysis\":[" + analysis + "]}"
                : "{\"userPromptAnalysis\":" + analysis + "}";
        }

        var harmful = string.Equals(operation, "image:analyze", StringComparison.Ordinal)
            ? Convert.FromBase64String(json.RootElement.GetProperty("image").GetProperty("content").GetString()!)
                .AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(HarmMarker)) >= 0
            : body.Contains(HarmMarker, StringComparison.Ordinal);

        return $$"""
            {"categoriesAnalysis":[{"category":"Hate","severity":0},{"category":"SelfHarm","severity":0},
            {"category":"Sexual","severity":0},{"category":"Violence","severity":{{(harmful ? 6 : 0)}}}]}
            """;
    }
}
