using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Testing;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An identifier the caller chose can hold <c>/</c>: a session or a conversation of a chat application, the entity of an
/// audit entry about it, a prompt an MCP server names, an agent or a workflow of the code. Sent percent-encoded in a path, each route acts on it.
/// </summary>
/// <remarks>Kestrel, not the test server: the server reads the id from the request target, which the test server does not give.</remarks>
public sealed class SlashIdRouteTests
{
    private const string SessionId = "team/alpha";
    private const string Encoded = "team%2Falpha";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_session_is_read_branched_and_deleted_under_its_own_id()
    {
        // A branch copies the stored history, which needs a SQL provider.
        using var database = new TempSqliteDatabase("slash-id");
        await using var app = await StartAsync(tracon: builder => builder.UseSqlite(database.ConnectionString));
        using var client = Client(app);
        await RunAsync(client, SessionId);

        (await ReadAsync(client, $"sessions/{Encoded}")).GetProperty("id").GetString().ShouldBe(SessionId);

        using (var branched = await client.PostAsJsonAsync(Route($"sessions/{Encoded}/branch"), new { newSessionId = "team/beta" }, Token))
        {
            branched.StatusCode.ShouldBe(HttpStatusCode.Created, await branched.Content.ReadAsStringAsync(Token));
        }

        (await ReadAsync(client, "sessions/team%2Fbeta")).GetProperty("id").GetString().ShouldBe("team/beta");
        (await ReadAsync(client, $"sessions/{Encoded}/workspace")).GetProperty("files").GetArrayLength().ShouldBe(0);

        // The file is missing, and the session is not: the answer names the file.
        using (var file = await client.GetAsync(Route($"sessions/{Encoded}/workspace/file?agent=kod-agent&path=a.md"), Token))
        {
            (await file.Content.ReadAsStringAsync(Token)).ShouldNotContain("Session not found");
        }

        using (var deleted = await client.DeleteAsync(Route($"sessions/{Encoded}"), Token))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync(Token));
        }

        using var gone = await client.GetAsync(Route($"sessions/{Encoded}"), Token);
        gone.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ReadAsync(client, "sessions/team%2Fbeta")).GetProperty("id").GetString().ShouldBe("team/beta", "the branch stays");
    }

    [Fact]
    public async Task A_literal_escape_in_an_id_stays_literal()
    {
        await using var app = await StartAsync();
        using var client = Client(app);
        await RunAsync(client, "a%2Fb");

        (await ReadAsync(client, "sessions/a%252Fb")).GetProperty("id").GetString().ShouldBe("a%2Fb");
        using var other = await client.GetAsync(Route("sessions/a%2Fb"), Token);
        other.StatusCode.ShouldBe(HttpStatusCode.NotFound, "'a/b' is another session");
    }

    [Fact]
    public async Task The_history_of_an_audited_entity_is_found_by_its_own_id()
    {
        await using var app = await StartAsync();
        using var client = Client(app);
        await app.Services.GetRequiredService<IAuditLog>().WriteAsync(
            new AuditEntry
            {
                Id = Guid.NewGuid(),
                TenantId = "default",
                Actor = "operator",
                Action = "session.branch",
                Entity = $"session:{SessionId}",
                CreatedAt = DateTimeOffset.UtcNow,
            },
            Token);

        (await ReadAsync(client, $"audit/session:{Encoded}")).EnumerateArray().ShouldHaveSingleItem()
            .GetProperty("entity").GetString().ShouldBe($"session:{SessionId}");
    }

    [Fact]
    public async Task A_conversation_answers_with_the_id_the_caller_sent()
    {
        await using var app = await StartAsync();
        using var client = Client(app);
        await RunAsync(client, SessionId);

        foreach (var path in new[] { $"/tracon/v1/conversations/{Encoded}", $"/tracon/v1/conversations/{Encoded}/items" })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Token);
            var body = await response.Content.ReadAsStringAsync(Token);

            response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
            body.ShouldNotContain("%2F");
        }

        using var items = await client.GetAsync(new Uri($"/tracon/v1/conversations/{Encoded}/items", UriKind.Relative), Token);
        (await items.Content.ReadAsStringAsync(Token)).ShouldContain("Echo: hello");

        using var deleted = await client.DeleteAsync(new Uri($"/tracon/v1/conversations/{Encoded}", UriKind.Relative), Token);
        (await deleted.Content.ReadAsStringAsync(Token)).ShouldContain($"\"{SessionId}\"");
        using var gone = await client.GetAsync(Route($"sessions/{Encoded}"), Token);
        gone.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_MCP_prompt_is_asked_for_by_the_name_the_server_gave()
    {
        var prompts = new RecordingPromptClient();
        await using var app = await StartAsync(tracon: builder => builder.Services.AddSingleton<IMcpPromptClient>(prompts));
        using var client = Client(app);

        using var response = await client.PostAsync(Route("mcp-servers/library/prompts/review%2Fcode"), content: null, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        prompts.Asked.ShouldBe(["review/code"]);
    }

    [Fact]
    public async Task An_agent_of_the_code_is_read_estimated_and_run_under_its_own_name()
    {
        await using var app = await StartAsync(tracon: static builder => builder.AddAgent(TestData.Definition("support/v2")));
        using var client = Client(app);

        (await ReadAsync(client, "agents/support%2Fv2")).GetProperty("descriptor").GetProperty("name").GetString().ShouldBe("support/v2");

        using (var estimate = await client.PostAsJsonAsync(Route("agents/support%2Fv2/estimate"), new { message = "hello" }, Token))
        {
            estimate.StatusCode.ShouldBe(HttpStatusCode.OK, await estimate.Content.ReadAsStringAsync(Token));
        }

        using (var run = await client.PostAsJsonAsync(Route("agents/support%2Fv2/run"), new { message = "hello" }, Token))
        {
            var body = await run.Content.ReadAsStringAsync(Token);
            run.StatusCode.ShouldBe(HttpStatusCode.OK, body);
            body.ShouldNotContain("event: error");
        }

        (await ReadAsync(client, "runs")).EnumerateArray().ShouldHaveSingleItem()
            .GetProperty("agentName").GetString().ShouldBe("support/v2");

        // The refusal names the rule: the agent is found, and it is the code's.
        using var deleted = await client.DeleteAsync(Route("agents/support%2Fv2"), Token);
        deleted.StatusCode.ShouldBe(HttpStatusCode.Conflict, await deleted.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task A_workflow_is_saved_read_and_deleted_under_the_name_the_caller_sent()
    {
        await using var app = await StartAsync();
        using var client = Client(app);

        using (var saved = await client.PutAsJsonAsync(
            Route("workflows/support%2Fv2"), new { kind = "Sequential", nodes = new[] { new { name = "kod-agent", kind = "Agent" } } }, Token))
        {
            saved.IsSuccessStatusCode.ShouldBeTrue(await saved.Content.ReadAsStringAsync(Token));
        }

        (await ReadAsync(client, "workflows")).EnumerateArray().ShouldHaveSingleItem()
            .GetProperty("name").GetString().ShouldBe("support/v2");
        (await ReadAsync(client, "workflows/support%2Fv2")).GetRawText().ShouldNotContain("%2F");
        (await ReadAsync(client, "workflows/support%2Fv2/versions")).GetArrayLength().ShouldBe(1);

        using (var deleted = await client.DeleteAsync(Route("workflows/support%2Fv2"), Token))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync(Token));
        }

        (await ReadAsync(client, "workflows")).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Every_named_record_is_stored_under_the_name_the_caller_sent()
    {
        await using var app = await StartAsync();
        using var client = Client(app);

        using (var suite = await client.PutAsJsonAsync(Route("evals/nightly%2Feu"), new { agentName = "kod-agent" }, Token))
        {
            suite.IsSuccessStatusCode.ShouldBeTrue(await suite.Content.ReadAsStringAsync(Token));
        }

        (await ReadAsync(client, "evals")).EnumerateArray().ShouldHaveSingleItem().GetProperty("name").GetString().ShouldBe("nightly/eu");
        (await ReadAsync(client, "evals/nightly%2Feu/cases")).GetArrayLength().ShouldBe(0);
    }

    /// <summary>
    /// No endpoint of Tracon meets a route value that is still encoded, in whichever group it is mapped: a request is sent
    /// to every one of them and stopped right before the endpoint, where its route values are read.
    /// </summary>
    [Fact]
    public async Task No_route_value_reaches_an_endpoint_still_encoded()
    {
        const string Sent = "a%2Fx";
        RouteEndpoint? matched = null;
        RouteValueDictionary? values = null;
        await using var app = await StartAsync(
            tracon: static builder => builder.UseVoiceConversation(),
            afterMap: mapped => mapped.Use((HttpContext context, RequestDelegate _) =>
            {
                matched = context.GetEndpoint() as RouteEndpoint;
                values = new RouteValueDictionary(context.Request.RouteValues);

                return Task.CompletedTask;
            }));
        using var client = Client(app);
        var checkedParameters = 0;

        foreach (var endpoint in app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            // A constrained parameter (a GUID, a number) can hold no slash, so it gets a value that matches.
            var segments = endpoint.RoutePattern.PathSegments.Select(static segment => segment.Parts[0] switch
            {
                RoutePatternParameterPart { IsCatchAll: true } => "all",
                RoutePatternParameterPart { ParameterPolicies.Count: 0 } => Sent,
                RoutePatternParameterPart { ParameterPolicies: [{ Content: "guid" }] } => Guid.Empty.ToString(),
                RoutePatternParameterPart => "1",
                RoutePatternLiteralPart literal => literal.Content,
                var other => throw new InvalidOperationException($"Teach this test the segment '{other}'."),
            }).ToList();

            if (!segments.Contains(Sent, StringComparer.Ordinal))
            {
                continue;
            }

            matched = null;
            var method = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods[0] ?? "GET";
            using var request = new HttpRequestMessage(new HttpMethod(method), new Uri("/" + string.Join('/', segments), UriKind.Relative));

            if (method is "POST" or "PUT")
            {
                request.Content = JsonContent.Create(new { });
            }

            using var response = await client.SendAsync(request, Token);

            if (matched is null)
            {
                // A route that takes a form refuses the JSON body before the endpoint; the same request without one matches.
                using var bare = new HttpRequestMessage(new HttpMethod(method), request.RequestUri);
                using var second = await client.SendAsync(bare, Token);
            }

            matched?.DisplayName.ShouldBe(endpoint.DisplayName, "the request reached another endpoint");
            matched.ShouldNotBeNull($"{endpoint.DisplayName}: no endpoint was reached");

            foreach (var parameter in endpoint.RoutePattern.Parameters.Where(static part => part is { IsCatchAll: false, ParameterPolicies.Count: 0 }))
            {
                values.ShouldNotBeNull()[parameter.Name].ShouldBe("a/x", $"{endpoint.DisplayName}: '{parameter.Name}' is still encoded");
                checkedParameters++;
            }
        }

        checkedParameters.ShouldBeGreaterThan(80);
    }

    private static async Task<WebApplication> StartAsync(
        Action<ITraconBuilder>? tracon = null,
        Action<WebApplication>? afterMap = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(static options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        var configured = builder.Services.AddTracon();
        configured.AddModelProvider(new FakeModelProvider("echo").EchoesUserMessage());
        configured.AddAgent(TestData.Definition());
        tracon?.Invoke(configured);
        var app = builder.Build();
        app.MapTracon("/tracon");
        afterMap?.Invoke(app);
        await app.StartAsync(Token);

        return app;
    }

    private static HttpClient Client(WebApplication app) => new() { BaseAddress = new Uri(app.Urls.First()) };

    private static Uri Route(string path) => new($"/tracon/api/{path}", UriKind.Relative);

    private static async Task<JsonElement> ReadAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(Route(path), Token);
        var body = await response.Content.ReadAsStringAsync(Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{path}: {body}");

        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task RunAsync(HttpClient client, string sessionId)
    {
        using var response = await client.PostAsJsonAsync(Route("agents/kod-agent/run"), new { message = "hello", sessionId }, Token);
        var body = await response.Content.ReadAsStringAsync(Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        body.ShouldNotContain("event: error");
    }

    private sealed class RecordingPromptClient : IMcpPromptClient
    {
        public List<string> Asked { get; } = [];

        public ValueTask<McpPromptListResult> ListPromptsAsync(string tenantId, string serverName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<(McpOperationStatus Status, McpPromptContent? Content)> GetPromptAsync(
            string tenantId,
            string serverName,
            string promptName,
            IReadOnlyDictionary<string, string>? arguments,
            CancellationToken cancellationToken = default)
        {
            Asked.Add(promptName);

            return new((McpOperationStatus.ItemNotFound, null));
        }
    }
}
