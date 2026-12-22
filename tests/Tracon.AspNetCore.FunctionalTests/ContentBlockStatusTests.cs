using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A content guard's block is Tracon's own refusal of the caller's request: every surface that answers a run says so
/// with <c>content_blocked</c>, and none reports it as an upstream failure.
/// </summary>
public sealed class ContentBlockStatusTests
{
    private const string AgentName = "guarded-agent";
    private const string ModelName = "guarded-1";
    private const string ProviderName = "guarded-model";

    private const string Forbidden = "forbidden-words";

    [Theory]
    [InlineData("/tracon/v1/chat/completions")]
    [InlineData("/tracon/v1/responses")]
    public async Task A_block_answers_422_content_blocked(string path)
    {
        var guard = new SwitchableGuard { Blocking = true };
        await using var host = await StartAsync(guard);

        using var response = await host.Client.PostAsJsonAsync(
            new Uri(path, UriKind.Relative), Body(path, stream: false), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var error = (await TraconTestHost.ReadJsonAsync(response)).GetProperty("error");
        error.GetProperty("type").GetString().ShouldBe(TraconErrorTypes.ContentBlocked);
        error.GetProperty("message").GetString()!.ShouldContain("blocked", Case.Sensitive);
    }

    [Theory]
    [InlineData("/tracon/v1/chat/completions")]
    [InlineData("/tracon/v1/responses")]
    public async Task A_block_in_a_stream_says_content_blocked(string path)
    {
        var guard = new SwitchableGuard { Blocking = true };
        await using var host = await StartAsync(guard);

        using var response = await host.Client.PostAsJsonAsync(
            new Uri(path, UriKind.Relative), Body(path, stream: true), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.ShouldContain(TraconErrorTypes.ContentBlocked, Case.Sensitive);
        body.ShouldNotContain(TraconErrorTypes.UpstreamError, Case.Sensitive);
    }

    [Fact]
    public async Task A_replay_the_guard_blocks_answers_422_content_blocked()
    {
        var guard = new SwitchableGuard();
        await using var host = await StartAsync(guard);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/agents/{AgentName}/run")
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = Forbidden }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var run = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var runId = (await TraconTestHost.ReadJsonAsync(run)).GetProperty("runId").GetGuid();

        guard.Blocking = true;
        using var replay = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/runs/{runId}/replay", UriKind.Relative),
            // A code-defined agent replays only with its live tools; this one has none.
            new { toolMode = "LiveTools" },
            TestContext.Current.CancellationToken);

        replay.StatusCode.ShouldBe(
            HttpStatusCode.UnprocessableEntity, await replay.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var problem = await TraconTestHost.ReadJsonAsync(replay);
        problem.GetProperty("errorType").GetString().ShouldBe(TraconErrorTypes.ContentBlocked);
    }

    private static object Body(string path, bool stream)
        => path.EndsWith("responses", StringComparison.Ordinal)
            ? new { model = AgentName, input = Forbidden, stream }
            : new { model = AgentName, messages = new[] { new { role = "user", content = Forbidden } }, stream };

    private static Task<TraconTestHost> StartAsync(SwitchableGuard guard)
        => TraconTestHost.StartAsync(builder => builder
            .AddModelProvider(new FakeModelProvider(ProviderName).ForModel(ModelName, static script => script.EchoesUserMessage()))
            .AddAgent(new AgentDefinition
            {
                Name = AgentName,
                Instructions = "Help.",
                Model = new ModelBinding { Provider = ProviderName, Model = ModelName },
                Origin = AgentDefinitionOrigin.Code,
            })
            .AddContentGuard(guard));

    private sealed class SwitchableGuard : IContentGuard
    {
        public bool Blocking { get; set; }

        public string Name => "switchable";

        public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Blocking && context.Text.Contains(Forbidden, StringComparison.Ordinal)
                ? ContentGuardResult.Block("forbidden", "Test rule matched.")
                : ContentGuardResult.Allow);
    }
}
