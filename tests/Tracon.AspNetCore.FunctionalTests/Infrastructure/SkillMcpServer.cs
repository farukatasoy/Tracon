using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

#pragma warning disable MCPEXP005 // ModelContextProtocol.Extensions.Skills marks its types experimental in 2.5.0.

/// <summary>
/// A real MCP server on loopback that publishes skills through the Skills extension and can serve a file that
/// does not match the digest it declares, which Tracon's own publisher never does.
/// </summary>
internal sealed class SkillMcpServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Store _store;

    private SkillMcpServer(WebApplication app, Uri endpoint, Store store)
    {
        _app = app;
        Endpoint = endpoint;
        _store = store;
    }

    /// <summary>The MCP endpoint address.</summary>
    public Uri Endpoint { get; }

    /// <summary>The URIs asked of <c>resources/read</c>.</summary>
    public IReadOnlyList<string> Reads => [.. _store.Reads];

    /// <summary>Publishes a skill; its manifest declares the digests of the given texts.</summary>
    public string Publish(string name, string body, params (string Path, string Text)[] resources)
    {
        var markdown = Markdown(name, body);
        var root = $"skill://remote/{name}/";
        var files = new List<(string Uri, string Text)> { (root + "SKILL.md", markdown) };
        files.AddRange(resources.Select(file => (root + file.Path, file.Text)));

        foreach (var (uri, text) in files)
        {
            _store.Served[uri] = text;
        }

        _store.Skills[name] = new Skill
        {
            Uri = root + "SKILL.md",
            Frontmatter = new JsonObject { ["name"] = name, ["description"] = Description(name) },
            Resources = SkillResources.FromResources(files.Select(static file => Entry(file.Uri, file.Text))),
        };

        return markdown;
    }

    /// <summary>
    /// Puts entries that break the specification next to the published skills in every later list, which the SDK's own
    /// server cannot write.
    /// </summary>
    /// <param name="entries">The JSON of each entry.</param>
    public void ListAlso(params string[] entries) => _store.Broken = entries;

    /// <summary>Serves another text for a file, without changing what the manifest declares.</summary>
    public void Corrupt(string uri, string text) => _store.Served[uri] = text;

    /// <summary>Makes every later <c>resources/read</c> wait until the caller gives up or the server stops.</summary>
    public void HoldReads() => _store.Held = true;

    public static string Description(string name) => $"Rules about {name}.";

    public static string Markdown(string name, string body)
        => $"---\nname: {name}\ndescription: {Description(name)}\n---\n\n{body}";

    public static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Starts a server.</summary>
    public static async Task<SkillMcpServer> StartAsync()
    {
        var store = new Store();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();

        builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithReadResourceHandler(async (request, cancellationToken) =>
            {
                var uri = request.Params!.Uri;
                store.Reads.Enqueue(uri);

                if (store.Held)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // delay: simulated
                }

                return store.Served.TryGetValue(uri, out var text)
                    ? new ReadResourceResult
                    {
                        Contents = [new TextResourceContents { Uri = uri, MimeType = "text/markdown", Text = text }],
                    }
                    : throw new McpProtocolException($"'{uri}' was not found.", McpErrorCode.ResourceNotFound);
            })
            .WithSkills(skills =>
            {
                skills.ListSkillsHandler = (_, _) => ValueTask.FromResult(new ListSkillsResult { Skills = [.. store.Skills.Values] });
                skills.GetSkillHandler = (request, _) =>
                {
                    var uri = request.Params!.Uri;
                    var skill = store.Skills.Values.FirstOrDefault(candidate => string.Equals(candidate.Uri, uri, StringComparison.Ordinal))
                        ?? throw new McpProtocolException($"'{uri}' was not found.", McpErrorCode.ResourceNotFound);

                    return ValueTask.FromResult(new GetSkillResult { Skill = skill });
                };
            });

        var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.Use((context, next) => AddBrokenEntriesAsync(context, next, store));
        app.MapMcp("/mcp");
        await app.StartAsync();

        return new SkillMcpServer(app, new Uri(app.Urls.First().TrimEnd('/') + "/mcp"), store);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    // The list is answered by the SDK and rewritten on its way out: the marker is the start of the list's own array.
    private static async Task AddBrokenEntriesAsync(HttpContext context, RequestDelegate next, Store store)
    {
        if (store.Broken is not { Length: > 0 } broken)
        {
            await next(context);

            return;
        }

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        await next(context);

        context.Response.Body = original;
        context.Response.ContentLength = null;
        var text = Encoding.UTF8.GetString(buffer.ToArray())
            .Replace("\"skills\":[", $"\"skills\":[{string.Join(',', broken)},", StringComparison.Ordinal);
        await context.Response.WriteAsync(text);
    }

    private static SkillResource Entry(string uri, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);

        return new SkillResource { Uri = uri, Digest = SkillVerifier.ComputeDigest(bytes), Size = bytes.LongLength };
    }

    private sealed class Store
    {
        public ConcurrentDictionary<string, Skill> Skills { get; } = new(StringComparer.Ordinal);

        public string[] Broken { get; set; } = [];

        public ConcurrentDictionary<string, string> Served { get; } = new(StringComparer.Ordinal);

        public ConcurrentQueue<string> Reads { get; } = new();

        public volatile bool Held;
    }
}
#pragma warning restore MCPEXP005
