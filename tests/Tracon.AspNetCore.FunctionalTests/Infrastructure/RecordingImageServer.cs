using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// A local server that answers the image calls of the three image providers with a PNG and keeps, per call, the
/// credential it was sent and the prompt.
/// </summary>
/// <remarks>
/// OpenAI and Azure OpenAI post to <c>images/generations</c> with an <c>Authorization</c> header; the Google SDK posts
/// to <c>:generateContent</c> with <c>x-goog-api-key</c>. Everything else (a health probe, a catalog read) is answered
/// with an empty object and not counted, so a count of <see cref="Calls"/> counts image generations alone.
/// </remarks>
internal sealed class RecordingImageServer : IAsyncDisposable
{
    // The PNG signature and no more: the attachment type check reads the signature.
    private static readonly string Png = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0]);

    private readonly WebApplication _app;
    private readonly List<ImageCall> _calls = [];

    private RecordingImageServer(WebApplication app, Uri baseAddress)
    {
        _app = app;
        BaseAddress = baseAddress;
    }

    /// <summary>Gets the address a provider's endpoint option is set to.</summary>
    public Uri BaseAddress { get; }

    /// <summary>Gets every image call, in arrival order.</summary>
    public IReadOnlyList<ImageCall> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>Starts the server on a random loopback port.</summary>
    /// <returns>The running server.</returns>
    public static async Task<RecordingImageServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        RecordingImageServer? server = null;

        app.Map("/{**path}", async (HttpContext context) => await server!.AnswerAsync(context));

        await app.StartAsync();

        server = new RecordingImageServer(app, new Uri($"{app.Urls.First()}/"));

        return server;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private async Task AnswerAsync(HttpContext context)
    {
        var request = context.Request;
        var path = request.Path.Value ?? string.Empty;
        var openAI = path.EndsWith("/images/generations", StringComparison.Ordinal);
        var google = path.Contains(":generateContent", StringComparison.Ordinal);

        context.Response.ContentType = "application/json";

        if (!openAI && !google)
        {
            await context.Response.WriteAsync("{}", context.RequestAborted);

            return;
        }

        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync(context.RequestAborted);
        var credential = string.Join(
            " | ",
            new[] { "Authorization", "api-key", "x-goog-api-key" }
                .Select(name => request.Headers[name].ToString())
                .Where(static value => value.Length > 0));

        lock (_calls)
        {
            _calls.Add(new ImageCall(path, credential, body));
        }

        var answer = openAI
            ? JsonSerializer.Serialize(new { created = 1, output_format = "png", data = new[] { new { b64_json = Png } } })
            : "{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"inlineData\":{\"mimeType\":\"image/png\",\"data\":\""
              + Png + "\"}}]},\"finishReason\":\"STOP\",\"index\":0}]}";

        await context.Response.WriteAsync(answer, context.RequestAborted);
    }

    /// <summary>One image call as the server saw it.</summary>
    /// <param name="Path">The request path.</param>
    /// <param name="Credential">The credential headers, joined.</param>
    /// <param name="Body">The request body.</param>
    internal sealed record ImageCall(string Path, string Credential, string Body);
}
