using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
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
        safety.Requests.ShouldContain(static request => string.Equals(request.Operation, "text:shieldPrompt", StringComparison.Ordinal)
            && request.Body.StartsWith("""{"documents":[""", StringComparison.Ordinal)
            && request.Body.Contains("mail body", StringComparison.Ordinal));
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
        await using var host = await StartAsync(safety, model, static options =>
        {
            // One try, so no test waits for a backoff; a hanging service meets the request timeout.
            options.MaxRetries = 0;
            options.RequestTimeout = TimeSpan.FromMilliseconds(500);
        });

        var body = await ReadRunAsync(host, new AgentRunRequest { Message = "hello" });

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

    private static FakeModelProvider Model()
        => new FakeModelProvider(ProviderName).ForModel(ModelName, static script => script.EchoesUserMessage());

    private static Task<TraconTestHost> StartAsync(
        FakeContentSafetyServer safety,
        FakeModelProvider model,
        Action<AzureContentSafetyOptions>? configure = null,
        string? toolResult = null)
        => TraconTestHost.StartAsync(builder =>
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
        });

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
