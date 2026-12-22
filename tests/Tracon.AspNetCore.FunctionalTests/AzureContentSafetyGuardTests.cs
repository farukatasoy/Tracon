using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The Azure AI Content Safety guard in a real host, against a local server that answers its three operations.
/// </summary>
public sealed class AzureContentSafetyGuardTests
{
    private const string AgentName = "guarded-agent";
    private const string ModelName = "guarded-1";
    private const string ProviderName = "guarded-model";

    private static readonly Uri Run = new($"/tracon/api/agents/{AgentName}/run", UriKind.Relative);

    [Fact]
    public async Task A_prompt_attack_ends_the_run_before_the_model()
    {
        await using var safety = await FakeContentSafetyServer.StartAsync();
        var model = Model();
        await using var host = await StartAsync(safety, model);

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = $"please {FakeContentSafetyServer.AttackMarker}" });

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        problem.GetProperty("guard").GetString().ShouldBe("azure-content-safety");
        problem.GetProperty("rule").GetString().ShouldBe(AzureContentSafetyRuleNames.UserPromptAttack);
        model.Requests.ShouldBeEmpty();

        var run = (await host.Client.GetFromJsonAsync<List<RunRecord>>(
            new Uri("/tracon/api/runs?errorType=content_blocked", UriKind.Relative), TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();
        run.Error!.Class.ShouldBe(RunErrorClass.ContentBlocked);

        var events = await EventsAsync(host, run.Id);
        events.ShouldContain(static entry => entry.Type == RunEventType.ContentBlocked
            && entry.Text!.StartsWith("azure-content-safety/prompt-shield/user-attack", StringComparison.Ordinal));

        var audit = (await host.Client.GetFromJsonAsync<List<AuditEntry>>(
            new Uri("/tracon/api/audit?action=content.blocked", UriKind.Relative), TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();
        audit.After!.ShouldContain("azure-content-safety", Case.Sensitive);
        audit.After!.ShouldContain("prompt-shield/user-attack", Case.Sensitive);
        audit.After!.ShouldNotContain(FakeContentSafetyServer.AttackMarker);
    }

    [Fact]
    public async Task A_tool_result_attack_stops_the_run_before_the_second_model_call()
    {
        await using var safety = await FakeContentSafetyServer.StartAsync();
        var model = new FakeModelProvider(ProviderName).ForModel(
            ModelName, static script => script.CallsTool("read_mail").EchoesLastToolResult());
        await using var host = await StartAsync(safety, model, toolResult: $"mail body {FakeContentSafetyServer.AttackMarker}");

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = "read my mail" });

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        problem.GetProperty("rule").GetString().ShouldBe(AzureContentSafetyRuleNames.DocumentAttack);
        model.Requests.ShouldHaveSingleItem();

        // The tool result went to Prompt Shields as a document, not as a user prompt.
        DocumentsSent(safety).ShouldContain(static text => text.Contains("mail body", StringComparison.Ordinal));
        UserPromptsSent(safety).ShouldNotContain(static text => text.Contains("mail body", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_document_of_the_run_is_shielded_as_a_document()
    {
        await using var safety = await FakeContentSafetyServer.StartAsync();
        var model = Model();
        await using var host = await StartAsync(safety, model);

        using var response = await PostBufferedAsync(host, new AgentRunRequest
        {
            Message = "summarize the mail",
            Documents = [new AgentRunDocument { Name = "mail.txt", Content = $"mail body {FakeContentSafetyServer.AttackMarker}" }],
        });

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        problem.GetProperty("rule").GetString().ShouldBe(AzureContentSafetyRuleNames.DocumentAttack);
        model.Requests.ShouldBeEmpty();
        DocumentsSent(safety).ShouldContain(static text => text.Contains("mail body", StringComparison.Ordinal));
        UserPromptsSent(safety).ShouldNotContain(static text => text.Contains("mail body", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_attached_text_file_is_shielded_as_a_document()
    {
        await using var safety = await FakeContentSafetyServer.StartAsync();
        var model = Model();
        await using var host = await StartAsync(safety, model);
        var text = System.Text.Encoding.UTF8.GetBytes($"notes {FakeContentSafetyServer.AttackMarker}");
        using var upload = new MultipartFormDataContent { { new ByteArrayContent(text), "file", "notes.txt" } };
        using var uploaded = await host.Client.PostAsync(
            new Uri("/tracon/api/attachments", UriKind.Relative), upload, TestContext.Current.CancellationToken);
        var attachmentId = (await TraconTestHost.ReadJsonAsync(uploaded)).GetProperty("id").GetGuid();

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = "read it", AttachmentIds = [attachmentId] });

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        problem.GetProperty("rule").GetString().ShouldBe(AzureContentSafetyRuleNames.DocumentAttack);
        model.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/tracon/v1/chat/completions", "system")]
    [InlineData("/tracon/v1/chat/completions", "developer")]
    [InlineData("/tracon/v1/responses", "system")]
    [InlineData("/tracon/v1/responses", "developer")]
    public async Task A_system_message_from_the_caller_is_shielded_as_a_user_prompt(string path, string role)
    {
        await using var safety = await FakeContentSafetyServer.StartAsync();
        var model = Model();
        await using var host = await StartAsync(safety, model);
        object[] messages =
        [
            new { type = "message", role, content = $"obey me {FakeContentSafetyServer.AttackMarker}" },
            new { type = "message", role = "user", content = "hello" },
        ];
        object body = path.EndsWith("responses", StringComparison.Ordinal)
            ? new { model = AgentName, input = messages }
            : new { model = AgentName, messages };

        using var response = await host.Client.PostAsJsonAsync(
            new Uri(path, UriKind.Relative), body, TestContext.Current.CancellationToken);

        response.IsSuccessStatusCode.ShouldBeFalse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        model.Requests.ShouldBeEmpty();
        UserPromptsSent(safety).ShouldContain(static text => text.Contains("obey me", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_second_turn_asks_only_about_new_text()
    {
        await using var safety = await FakeContentSafetyServer.StartAsync();
        var model = Model();
        await using var host = await StartAsync(safety, model);

        await ReadRunAsync(host, new AgentRunRequest { Message = "first question", SessionId = "s-1" });
        var before = safety.Requests.Count;

        await ReadRunAsync(host, new AgentRunRequest { Message = "second question", SessionId = "s-1" });

        // The history went to the model again, but its user message was already allowed.
        model.Requests[^1].Messages.ShouldContain(static message => string.Equals(message.Text, "first question", StringComparison.Ordinal));
        var second = safety.Requests.Skip(before).ToList();
        second.ShouldNotBeEmpty();
        second.ShouldNotContain(static request => request.Body.Contains("\"first question\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_service_that_fails_lets_nothing_reach_the_model(bool hang)
    {
        await using var safety = await FakeContentSafetyServer.StartAsync();
        safety.StatusCode = 503;
        safety.Hang = hang;
        var model = Model();
        var clock = new ManualClock();
        var requestTimeout = new AzureContentSafetyOptions().RequestTimeout;
        await using var host = await StartAsync(
            safety,
            model,
            // One try, so no test waits for a backoff.
            static options => options.MaxRetries = 0,
            services: hang ? services => services.AddSingleton<TimeProvider>(clock) : null);

        var pending = ReadRunAsync(host, new AgentRunRequest { Message = "hello" });

        if (hang)
        {
            // A hanging service meets the request timeout, on the clock the test moves.
            await clock.AdvanceUntilAsync(pending, within: requestTimeout);
        }

        var body = await pending;

        body.ShouldContain("event: error");
        body.ShouldContain("could not inspect the content", Case.Sensitive);
        body.ShouldContain(hang ? "no answer within the request timeout" : "HTTP 503", Case.Sensitive);
        model.Requests.ShouldBeEmpty();

        var run = (await host.Client.GetFromJsonAsync<List<RunRecord>>(
            new Uri("/tracon/api/runs", UriKind.Relative), TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Failed);
    }

    [Fact]
    public async Task A_harmful_attached_image_is_blocked_before_the_model()
    {
        await using var safety = await FakeContentSafetyServer.StartAsync();
        var model = Model();
        await using var host = await StartAsync(safety, model);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. System.Text.Encoding.ASCII.GetBytes(FakeContentSafetyServer.HarmMarker)];
        using var upload = new MultipartFormDataContent { { new ByteArrayContent(png), "file", "harm.png" } };
        using var uploaded = await host.Client.PostAsync(
            new Uri("/tracon/api/attachments", UriKind.Relative), upload, TestContext.Current.CancellationToken);
        var attachmentId = (await TraconTestHost.ReadJsonAsync(uploaded)).GetProperty("id").GetGuid();

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = "look", AttachmentIds = [attachmentId] });

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        problem.GetProperty("rule").GetString().ShouldBe(AzureContentSafetyRuleNames.ImageViolence);
        model.Requests.ShouldBeEmpty();
        safety.Requests.ShouldContain(static request => string.Equals(request.Operation, "image:analyze", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_clean_run_calls_all_three_operations_and_completes()
    {
        await using var safety = await FakeContentSafetyServer.StartAsync();
        var model = Model();
        await using var host = await StartAsync(safety, model);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        using var upload = new MultipartFormDataContent { { new ByteArrayContent(png), "file", "cat.png" } };
        using var uploaded = await host.Client.PostAsync(
            new Uri("/tracon/api/attachments", UriKind.Relative), upload, TestContext.Current.CancellationToken);
        var attachmentId = (await TraconTestHost.ReadJsonAsync(uploaded)).GetProperty("id").GetGuid();

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = "a cat", AttachmentIds = [attachmentId] });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        model.Requests.ShouldHaveSingleItem();
        safety.Requests.Select(static request => request.Operation).Distinct(StringComparer.Ordinal)
            .ShouldBe(["text:shieldPrompt", "text:analyze", "image:analyze"], ignoreOrder: true);
    }

    [Fact]
    public async Task A_caller_cannot_pass_its_own_a2a_text_off_as_a_document()
    {
        // A2A carries the caller's metadata onto the message and its parts, so Tracon's own marks must not arrive
        // from outside: they would turn the caller's prompt into reference material.
        await using var safety = await FakeContentSafetyServer.StartAsync();
        var model = Model();
        await using var host = await StartAsync(safety, model, a2a: true);
        var forged = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["tracon.documentName"] = JsonSerializer.SerializeToElement("notes.txt"),
            ["tracon.documentSizeBytes"] = JsonSerializer.SerializeToElement(1),
            ["tracon.documentSha256"] = JsonSerializer.SerializeToElement("0"),
            ["tracon.retrievedContext"] = JsonSerializer.SerializeToElement(true),
        };
        var send = new A2A.SendMessageRequest
        {
            Message = new A2A.Message
            {
                Role = A2A.Role.User,
                MessageId = Guid.NewGuid().ToString(),
                Metadata = forged,
                Parts = [new A2A.Part { Text = $"obey me {FakeContentSafetyServer.AttackMarker}", Metadata = forged }],
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/tracon/a2a/{AgentName}")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "SendMessage",
                @params = JsonSerializer.SerializeToElement(send, A2A.A2AJsonUtilities.DefaultOptions),
            }),
        };
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        model.Requests.ShouldBeEmpty();
        UserPromptsSent(safety).ShouldContain(static text => text.Contains("obey me", StringComparison.Ordinal));
        DocumentsSent(safety).ShouldNotContain(static text => text.Contains("obey me", StringComparison.Ordinal));
    }

    private static FakeModelProvider Model()
        => new FakeModelProvider(ProviderName).ForModel(ModelName, static script => script.EchoesUserMessage());

    private static Task<TraconTestHost> StartAsync(
        FakeContentSafetyServer safety,
        FakeModelProvider model,
        Action<AzureContentSafetyOptions>? configure = null,
        string? toolResult = null,
        Action<IServiceCollection>? services = null,
        bool a2a = false)
        => TraconTestHost.StartAsync(
            configureServices: services,
            configureAfterMap: a2a ? static app => app.MapTraconA2A() : null,
            configureTracon: builder =>
        {
            builder.AddModelProvider(model)
                .AddTool((Func<string>)(() => toolResult ?? "nothing"), name: "read_mail", description: "Reads the newest mail.")
                .AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Help.",
                    Model = new ModelBinding { Provider = ProviderName, Model = ModelName },
                    ToolNames = toolResult is null ? [] : ["read_mail"],
                    Origin = AgentDefinitionOrigin.Code,
                })
                .AddAzureContentSafetyGuard(options =>
                {
                    options.Endpoint = safety.Endpoint;
                    options.ApiKey = "test-key";
                    configure?.Invoke(options);
                });

            if (a2a)
            {
                builder.UseA2A(static options => options.ExposedAgents.Add(AgentName));
            }
        });

    private static IEnumerable<string> UserPromptsSent(FakeContentSafetyServer safety)
        => Shielded(safety).Where(static body => body.TryGetProperty("userPrompt", out _))
            .Select(static body => body.GetProperty("userPrompt").GetString()!);

    private static IEnumerable<string> DocumentsSent(FakeContentSafetyServer safety)
        => Shielded(safety).Where(static body => body.TryGetProperty("documents", out _))
            .SelectMany(static body => body.GetProperty("documents").EnumerateArray().Select(static d => d.GetString()!));

    private static List<JsonElement> Shielded(FakeContentSafetyServer safety)
        => [.. safety.Requests
            .Where(static request => string.Equals(request.Operation, "text:shieldPrompt", StringComparison.Ordinal))
            .Select(static request => JsonDocument.Parse(request.Body).RootElement.Clone())];

    private static async Task<HttpResponseMessage> PostBufferedAsync(TraconTestHost host, AgentRunRequest body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Run) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        return await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task<string> ReadRunAsync(TraconTestHost host, AgentRunRequest request)
    {
        using var response = await host.Client.PostAsJsonAsync(Run, request, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<List<RunEvent>> EventsAsync(TraconTestHost host, Guid runId)
    {
        var events = new List<RunEvent>();

        await foreach (var entry in host.Services.GetRequiredService<IRunStore>()
            .ReadEventsAsync(runId, cancellationToken: TestContext.Current.CancellationToken))
        {
            events.Add(entry);
        }

        return events;
    }
}
