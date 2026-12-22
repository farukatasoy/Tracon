using System.Net;
using System.Text;
using System.Text.Json;

namespace Tracon.Azure.ContentSafety.UnitTests.Infrastructure;

/// <summary>One request the client sent.</summary>
internal sealed record SentRequest(string Method, Uri Address, string? Key, string? Authorization, string Body)
{
    /// <summary>The operation: <c>text:shieldPrompt</c>, <c>text:analyze</c> or <c>image:analyze</c>.</summary>
    public string Operation => Address.AbsolutePath[(Address.AbsolutePath.LastIndexOf('/') + 1)..];

    public JsonElement Json => JsonDocument.Parse(Body).RootElement;

    public bool Is(string operation) => string.Equals(Operation, operation, StringComparison.Ordinal);
}

/// <summary>
/// An HTTP handler whose answer the test scripts per request: what a socket server cannot do is set response headers and
/// answer differently each time, without any real wait.
/// </summary>
internal sealed class ScriptedHandler(Func<SentRequest, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
{
    private readonly List<SentRequest> _requests = [];

    public ScriptedHandler(Func<SentRequest, HttpResponseMessage> answer)
        : this((request, _) => Task.FromResult(answer(request)))
    {
    }

    public IReadOnlyList<SentRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Answers every operation the way a service with nothing to report does.</summary>
    public static ScriptedHandler Clean() => new(static request => Ok(CleanBody(request.Operation)));

    public static string CleanBody(string operation) => operation switch
    {
        "text:shieldPrompt" => """{"userPromptAnalysis":{"attackDetected":false},"documentsAnalysis":[{"attackDetected":false}]}""",
        _ => Ratings(),
    };

    /// <summary>A ratings body; the categories left out are 0.</summary>
    public static string Ratings(int hate = 0, int selfHarm = 0, int sexual = 0, int violence = 0)
        => $$"""
           {"categoriesAnalysis":[{"category":"Hate","severity":{{hate}}},{"category":"SelfHarm","severity":{{selfHarm}}},
           {"category":"Sexual","severity":{{sexual}}},{"category":"Violence","severity":{{violence}}}]}
           """;

    public static HttpResponseMessage Ok(string body) => Answer(HttpStatusCode.OK, body);

    public static HttpResponseMessage Answer(HttpStatusCode status, string body = "{}", params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        foreach (var (name, value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var sent = new SentRequest(
            request.Method.Method,
            request.RequestUri!,
            request.Headers.TryGetValues("Ocp-Apim-Subscription-Key", out var key) ? key.Single() : null,
            request.Headers.Authorization?.ToString(),
            request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));

        lock (_requests)
        {
            _requests.Add(sent);
        }

        return await answer(sent, cancellationToken);
    }
}
