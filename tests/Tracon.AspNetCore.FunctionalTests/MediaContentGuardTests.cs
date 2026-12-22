using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A consumer's media guard in a real host: images arrive as attachments, as data addresses and from tools, and a
/// blocked one never reaches the model or the recorded input.
/// </summary>
public sealed class MediaContentGuardTests
{
    private const string AgentName = "media-agent";
    private const string ModelName = "media-1";
    private const string ProviderName = "media-model";

    private static readonly Uri Run = new($"/tracon/api/agents/{AgentName}/run", UriKind.Relative);

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_blocked_image_on_chat_completions_never_reaches_the_model(bool stream)
    {
        var model = Model();
        await using var host = await StartAsync(model, new BlockingImageGuard());

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/v1/chat/completions", UriKind.Relative),
            new
            {
                model = AgentName,
                stream,
                messages = new[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "image_url", image_url = new { url = $"data:image/png;base64,{Convert.ToBase64String(Png)}" } },
                        },
                    },
                },
            },
            TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.ShouldContain("Content was blocked by the", Case.Sensitive);
        body.ShouldContain("no-images", Case.Sensitive);
        model.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_media_guard_that_throws_lets_nothing_through()
    {
        var model = Model();
        await using var host = await StartAsync(model, new FailingImageGuard());

        using var response = await host.Client.PostAsJsonAsync(
            Run,
            new AgentRunRequest { Message = "look", AttachmentIds = [await UploadAsync(host)] },
            TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.ShouldContain("event: error");
        model.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_image_a_tool_returns_is_blocked_before_the_second_model_call()
    {
        var guard = new BlockingImageGuard();
        var model = new FakeModelProvider(ProviderName).ForModel(
            ModelName, static script => script.CallsTool("screenshot").EchoesUserMessage());
        await using var host = await StartAsync(model, guard, toolNames: ["screenshot"]);

        using var response = await host.Client.PostAsJsonAsync(
            Run, new AgentRunRequest { Message = "take a screenshot" }, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.ShouldContain("content_blocked", Case.Sensitive);
        model.Requests.ShouldHaveSingleItem();
        guard.Seen.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            static context => context.Source.ShouldBe(ContentGuardSource.ToolResult),
            static context => context.ToolName.ShouldBe("screenshot"),
            static context => context.RunId.ShouldNotBeNull());
    }

    [Fact]
    public async Task The_recorded_input_of_a_blocked_inline_image_carries_no_bytes()
    {
        var model = Model();
        await using var host = await StartAsync(model, new BlockingImageGuard());
        var agent = (await host.Services.GetRequiredService<IAgentCatalog>()
            .ResolveAsync(AgentName, cancellationToken: TestContext.Current.CancellationToken)).ShouldNotBeNull();

        await Should.ThrowAsync<TraconContentBlockedException>(() => agent.RunAsync(
            [new ChatMessage(ChatRole.User, [new TextContent("look"), new DataContent(Png, "image/png")])],
            cancellationToken: TestContext.Current.CancellationToken));

        model.Requests.ShouldBeEmpty();
        var tenant = host.Services.GetRequiredService<ITenantContext>().TenantId;
        var run = (await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { AgentName = AgentName }, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
        var input = (await host.Services.GetRequiredService<IRunInputStore>()
            .GetAsync(tenant, run.Id, TestContext.Current.CancellationToken)).ShouldNotBeNull();

        var contents = input.Messages.SelectMany(static message => message.Contents).ToList();
        contents.OfType<DataContent>().ShouldBeEmpty();
        contents.OfType<TextContent>().ShouldContain(static content => string.Equals(content.Text, "[content_blocked]", StringComparison.Ordinal));
    }

    private static FakeModelProvider Model()
        => new FakeModelProvider(ProviderName).ForModel(ModelName, static script => script.EchoesUserMessage());

    private static Task<TraconTestHost> StartAsync(
        FakeModelProvider model,
        IMediaContentGuard guard,
        IReadOnlyList<string>? toolNames = null)
        => TraconTestHost.StartAsync(
            builder => builder.AddModelProvider(model)
                .AddTool(
                    (Func<DataContent>)(() => new DataContent(Png, "image/png")),
                    name: "screenshot",
                    description: "Takes a screenshot.")
                .AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Help.",
                    Model = new ModelBinding { Provider = ProviderName, Model = ModelName },
                    ToolNames = toolNames ?? [],
                    Origin = AgentDefinitionOrigin.Code,
                }),
            configureServices: services => services.AddSingleton(guard));

    private static async Task<Guid> UploadAsync(TraconTestHost host)
    {
        using var upload = new MultipartFormDataContent { { new ByteArrayContent(Png), "file", "x.png" } };
        using var uploaded = await host.Client.PostAsync(
            new Uri("/tracon/api/attachments", UriKind.Relative), upload, TestContext.Current.CancellationToken);

        return (await TraconTestHost.ReadJsonAsync(uploaded)).GetProperty("id").GetGuid();
    }

    private sealed class BlockingImageGuard : IMediaContentGuard
    {
        public List<MediaGuardContext> Seen { get; } = [];

        public string Name => "no-images";

        public ValueTask<ContentGuardResult> InspectAsync(MediaGuardContext context, CancellationToken cancellationToken = default)
        {
            Seen.Add(context);

            return ValueTask.FromResult(string.Equals(context.MediaType, "image/png", StringComparison.Ordinal)
                ? ContentGuardResult.Block("no-images", "Images are not accepted here.")
                : ContentGuardResult.Allow);
        }
    }

    private sealed class FailingImageGuard : IMediaContentGuard
    {
        public string Name => "broken";

        public ValueTask<ContentGuardResult> InspectAsync(MediaGuardContext context, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("the guard is broken");
    }
}
