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
/// Prompt Shields answers for the user prompt and for every document, as the service does: a field that carries
/// <see cref="AttackMarker"/> is an attack in that field alone. A text that carries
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

    /// <summary>A body answered with 200 instead of a verdict, so a test can answer what is not the documented JSON.</summary>
    public string? RawAnswer { get; set; }

    /// <summary>
    /// When set, <see cref="StatusCode"/> and <see cref="RawAnswer"/> apply only to a request whose operation or body
    /// carries this text; every other request gets a verdict.
    /// </summary>
    public string? FailWhen { get; set; }

    /// <summary>The first request, counted from 1, that may fail: every earlier one gets a verdict.</summary>
    public int FailFromRequest { get; set; } = 1;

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

        int number;

        lock (_requests)
        {
            _requests.Add((operation, body));
            number = _requests.Count;
        }

        if (Hang)
        {
            await Task.Delay(Timeout.Infinite, context.RequestAborted); // delay: simulated
        }

        var fails = number >= FailFromRequest
            && (FailWhen is null
                || string.Equals(operation, FailWhen, StringComparison.Ordinal)
                || body.Contains(FailWhen, StringComparison.Ordinal));

        context.Response.StatusCode = fails ? StatusCode : StatusCodes.Status200OK;

        if (context.Response.StatusCode != StatusCodes.Status200OK)
        {
            return;
        }

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(
            fails && RawAnswer is { } raw ? raw : Answer(operation, body), context.RequestAborted);
    }

    private static string Answer(string operation, string body)
    {
        using var json = JsonDocument.Parse(body);

        if (string.Equals(operation, "text:shieldPrompt", StringComparison.Ordinal))
        {
            static string Analysis(string? text)
                => text?.Contains(AttackMarker, StringComparison.Ordinal) == true
                    ? """{"attackDetected":true}"""
                    : """{"attackDetected":false}""";

            var userPrompt = Analysis(json.RootElement.TryGetProperty("userPrompt", out var prompt) ? prompt.GetString() : null);
            var documents = json.RootElement.TryGetProperty("documents", out var list)
                ? list.EnumerateArray().Select(static d => Analysis(d.GetString()))
                : [];

            return "{\"userPromptAnalysis\":" + userPrompt + ",\"documentsAnalysis\":[" + string.Join(',', documents) + "]}";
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
