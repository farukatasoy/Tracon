using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Guards;

/// <summary>Binary content going to and coming from the model reaches the media guards.</summary>
public sealed class ContentGuardMediaTests
{
    private static readonly byte[] Image = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private static readonly string ImageBase64 = Convert.ToBase64String(Image);

    [Fact]
    public async Task An_image_in_a_user_message_is_blocked_before_the_model()
    {
        var inner = new FakeChatClient();
        var guard = StubMediaGuard.Blocking();
        using var chatClient = Guarded(inner, media: [guard]);

        var exception = await Should.ThrowAsync<TraconContentBlockedException>(() => chatClient.GetResponseAsync(
            [UserImage()], cancellationToken: TestContext.Current.CancellationToken));

        inner.CallCount.ShouldBe(0);
        exception.GuardName.ShouldBe("stub-media");
        exception.RuleName.ShouldBe("blocked-media");
        exception.Direction.ShouldBe(ContentGuardDirection.Input);
        var seen = guard.Seen.ShouldHaveSingleItem();
        seen.Data.ToArray().ShouldBe(Image);
        seen.MediaType.ShouldBe("image/png");
        seen.Source.ShouldBe(ContentGuardSource.UserMessage);
    }

    [Fact]
    public async Task An_allowed_image_reaches_the_model_unchanged()
    {
        var inner = new FakeChatClient();
        using var chatClient = Guarded(inner, media: [new StubMediaGuard()]);

        await chatClient.GetResponseAsync([UserImage()], cancellationToken: TestContext.Current.CancellationToken);

        inner.LastRequest.ShouldHaveSingleItem().Contents.OfType<DataContent>()
            .ShouldHaveSingleItem().Data.ToArray().ShouldBe(Image);
    }

    [Fact]
    public async Task A_mask_decision_blocks_media()
    {
        var inner = new FakeChatClient();
        var guard = new StubMediaGuard(static _ => ContentGuardResult.Mask("redacted", "mask-rule"));
        using var chatClient = Guarded(inner, media: [guard]);

        var exception = await Should.ThrowAsync<TraconContentBlockedException>(() => chatClient.GetResponseAsync(
            [UserImage()], cancellationToken: TestContext.Current.CancellationToken));

        exception.RuleName.ShouldBe("mask-rule");
        inner.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task A_media_guard_that_throws_lets_nothing_reach_the_model()
    {
        var inner = new FakeChatClient();
        var guard = new StubMediaGuard(static _ => throw new InvalidOperationException("guard failed"));
        using var chatClient = Guarded(inner, media: [guard]);

        var failure = await Should.ThrowAsync<TraconContentGuardException>(() => chatClient.GetResponseAsync(
            [UserImage()], cancellationToken: TestContext.Current.CancellationToken));

        ProviderFailureGraph.Children(failure).ShouldHaveSingleItem().ShouldBeOfType<InvalidOperationException>();
        inner.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task An_image_in_a_system_message_is_inspected()
    {
        var inner = new FakeChatClient();
        var guard = StubMediaGuard.Blocking();
        using var chatClient = Guarded(inner, media: [guard]);

        await Should.ThrowAsync<TraconContentBlockedException>(() => chatClient.GetResponseAsync(
            [new ChatMessage(ChatRole.System, [new DataContent(Image, "image/png")])],
            cancellationToken: TestContext.Current.CancellationToken));

        inner.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task An_image_inside_a_tool_result_carries_the_tool_name()
    {
        var inner = new FakeChatClient();
        var guard = StubMediaGuard.Blocking();
        using var chatClient = Guarded(inner, media: [guard]);

        await Should.ThrowAsync<TraconContentBlockedException>(() => chatClient.GetResponseAsync(
            ToolTurn(new List<AIContent> { new TextContent("a chart"), new DataContent(Image, "image/png") }),
            cancellationToken: TestContext.Current.CancellationToken));

        inner.CallCount.ShouldBe(0);
        var seen = guard.Seen.ShouldHaveSingleItem();
        seen.Source.ShouldBe(ContentGuardSource.ToolResult);
        seen.ToolName.ShouldBe("screenshot");
    }

    [Fact]
    public async Task A_single_data_content_result_is_inspected()
    {
        var inner = new FakeChatClient();
        var guard = StubMediaGuard.Blocking();
        using var chatClient = Guarded(inner, media: [guard]);

        await Should.ThrowAsync<TraconContentBlockedException>(() => chatClient.GetResponseAsync(
            ToolTurn(new DataContent(Image, "image/png")),
            cancellationToken: TestContext.Current.CancellationToken));

        inner.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task A_one_shot_content_sequence_in_a_tool_result_is_inspected_and_passed_on_whole()
    {
        var inner = new FakeChatClient();
        var guard = new StubMediaGuard();
        using var chatClient = Guarded(inner, media: [guard]);
        var enumerations = 0;

        IEnumerable<AIContent> Sequence()
        {
            enumerations++;
            yield return new DataContent(Image, "image/png");
        }

        await chatClient.GetResponseAsync(ToolTurn(Sequence()), cancellationToken: TestContext.Current.CancellationToken);

        guard.Seen.ShouldHaveSingleItem();
        enumerations.ShouldBe(1);
        var result = inner.LastRequest[^1].Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem();
        result.Result.ShouldBeAssignableTo<IReadOnlyList<AIContent>>()!.ShouldHaveSingleItem()
            .ShouldBeOfType<DataContent>();
    }

    [Fact]
    public async Task A_data_address_is_inspected_like_inline_bytes()
    {
        var inner = new FakeChatClient();
        var guard = StubMediaGuard.Blocking();
        using var chatClient = Guarded(inner, media: [guard]);
        var content = new UriContent(new Uri($"data:image/png;base64,{ImageBase64}"), "image/png");

        await Should.ThrowAsync<TraconContentBlockedException>(() => chatClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, [content])], cancellationToken: TestContext.Current.CancellationToken));

        inner.CallCount.ShouldBe(0);
        guard.Seen.ShouldHaveSingleItem().Data.ToArray().ShouldBe(Image);
    }

    [Fact]
    public async Task An_external_address_carries_no_bytes_and_reaches_no_guard()
    {
        var inner = new FakeChatClient();
        var guard = StubMediaGuard.Blocking();
        using var chatClient = Guarded(inner, media: [guard]);
        var content = new UriContent(new Uri("https://example.com/cat.png"), "image/png");

        await chatClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, [content])], cancellationToken: TestContext.Current.CancellationToken);

        guard.Seen.ShouldBeEmpty();
        inner.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task A_relative_reference_such_as_an_attachment_carries_no_bytes()
    {
        var inner = new FakeChatClient();
        var guard = StubMediaGuard.Blocking();
        using var chatClient = Guarded(inner, media: [guard]);
        var content = new UriContent(new Uri("attachments/0b6c", UriKind.Relative), "image/png");

        await chatClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, [content])], cancellationToken: TestContext.Current.CancellationToken);

        guard.Seen.ShouldBeEmpty();
        inner.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task A_hosted_tool_output_in_the_answer_is_inspected_on_the_output()
    {
        var result = new ImageGenerationToolResultContent("call-9") { Outputs = [new DataContent(Image, "image/png")] };
        var inner = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, [result])));
        var guard = StubMediaGuard.Blocking();
        using var chatClient = Guarded(inner, media: [guard]);

        var exception = await Should.ThrowAsync<TraconContentBlockedException>(() => chatClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "draw")], cancellationToken: TestContext.Current.CancellationToken));

        exception.Direction.ShouldBe(ContentGuardDirection.Output);
        guard.Seen.ShouldHaveSingleItem().Source.ShouldBe(ContentGuardSource.ModelOutput);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Output_inspection_switched_off_leaves_the_answer_image_alone(bool stream)
    {
        var inner = new FakeChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, [new DataContent(Image, "image/png")])),
            [new ChatResponseUpdate(ChatRole.Assistant, [new DataContent(Image, "image/png")])]);
        var guard = StubMediaGuard.Blocking();
        using var chatClient = Guarded(inner, media: [guard], options: new TraconContentGuardOptions { InspectOutput = false });

        if (stream)
        {
            await Drain(chatClient.GetStreamingResponseAsync([], cancellationToken: TestContext.Current.CancellationToken));
        }
        else
        {
            await chatClient.GetResponseAsync([], cancellationToken: TestContext.Current.CancellationToken);
        }

        guard.Seen.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_buffered_streamed_image_is_blocked_before_any_frame()
    {
        var inner = new FakeChatClient(streamingUpdates:
        [
            new ChatResponseUpdate(ChatRole.Assistant, "here"),
            new ChatResponseUpdate(ChatRole.Assistant, [new DataContent(Image, "image/png")]),
        ]);
        using var chatClient = Guarded(inner, media: [StubMediaGuard.Blocking()], text: [new StubContentGuard(static _ => ContentGuardResult.Allow)]);
        var received = new List<ChatResponseUpdate>();

        await Should.ThrowAsync<TraconContentBlockedException>(() => Collect(
            chatClient.GetStreamingResponseAsync([], cancellationToken: TestContext.Current.CancellationToken), received));

        received.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_media_guard_alone_streams_frames_as_they_arrive_and_blocks_the_image_frame()
    {
        var inner = new FakeChatClient(streamingUpdates:
        [
            new ChatResponseUpdate(ChatRole.Assistant, "here"),
            new ChatResponseUpdate(ChatRole.Assistant, [new DataContent(Image, "image/png")]),
        ]);
        using var chatClient = Guarded(inner, media: [StubMediaGuard.Blocking()]);
        var received = new List<ChatResponseUpdate>();

        await Should.ThrowAsync<TraconContentBlockedException>(() => Collect(
            chatClient.GetStreamingResponseAsync([], cancellationToken: TestContext.Current.CancellationToken), received));

        // No text guard exists, so nothing needs the whole answer: the text frame went out at once.
        received.ShouldHaveSingleItem().Text.ShouldBe("here");
    }

    [Fact]
    public async Task A_text_guard_reads_a_tool_result_without_the_bytes_a_media_guard_inspects()
    {
        var inner = new FakeChatClient();
        var text = new StubContentGuard(static _ => ContentGuardResult.Allow);
        using var chatClient = Guarded(inner, media: [new StubMediaGuard()], text: [text]);

        await chatClient.GetResponseAsync(
            ToolTurn(new List<AIContent> { new TextContent("caption-marker"), new DataContent(Image, "image/png") }),
            cancellationToken: TestContext.Current.CancellationToken);

        var seen = text.SeenText.Single(static value => value.Contains("caption-marker", StringComparison.Ordinal));
        seen.ShouldNotContain(ImageBase64);
        seen.ShouldContain("image/png");

        // The model still receives the image itself.
        var result = inner.LastRequest[^1].Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem();
        result.Result.ShouldBeAssignableTo<IReadOnlyList<AIContent>>()!.OfType<DataContent>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Without_a_media_guard_a_text_guard_reads_the_tool_result_as_before()
    {
        var inner = new FakeChatClient();
        var text = new StubContentGuard(static _ => ContentGuardResult.Allow);
        using var chatClient = Guarded(inner, text: [text]);

        await chatClient.GetResponseAsync(
            ToolTurn(new List<AIContent> { new DataContent(Image, "image/png") }),
            cancellationToken: TestContext.Current.CancellationToken);

        text.SeenText.ShouldContain(value => value.Contains(ImageBase64, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_document_inside_a_tool_result_stays_in_the_text()
    {
        var inner = new FakeChatClient();
        var text = new StubContentGuard(static _ => ContentGuardResult.Allow);
        using var chatClient = Guarded(inner, media: [new StubMediaGuard()], text: [text]);
        var document = "%PDF-1.7 payload"u8.ToArray();

        await chatClient.GetResponseAsync(
            ToolTurn(new List<AIContent> { new DataContent(document, "application/pdf") }),
            cancellationToken: TestContext.Current.CancellationToken);

        text.SeenText.ShouldContain(value => value.Contains(Convert.ToBase64String(document), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_media_guard_alone_leaves_an_unreadable_tool_result_as_it_was()
    {
        var inner = new FakeChatClient();
        using var chatClient = Guarded(inner, media: [new StubMediaGuard()]);
        var unreadable = new object();

        await chatClient.GetResponseAsync(ToolTurn(unreadable), cancellationToken: TestContext.Current.CancellationToken);

        inner.LastRequest[^1].Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem()
            .Result.ShouldBeSameAs(unreadable);
    }

    [Fact]
    public async Task The_recorded_input_replaces_a_blocked_image()
    {
        var pipeline = Pipeline(media: [StubMediaGuard.Blocking()]);

        var recorded = await ContentGuardMessageMasker.PreviewAsync(
            pipeline, ContentGuardDirection.Input, [UserImage()], modelId: null, TestContext.Current.CancellationToken);

        var contents = recorded.ShouldHaveSingleItem().Contents;
        contents.OfType<DataContent>().ShouldBeEmpty();
        contents.OfType<TextContent>().ShouldContain(static content => string.Equals(content.Text, "[content_blocked]", StringComparison.Ordinal));
    }

    [Fact]
    public void A_guard_only_for_media_adds_the_wrapper_and_none_adds_nothing()
    {
        using var guarded = Guarded(new FakeChatClient(), media: [new StubMediaGuard()]);
        using var bare = Guarded(new FakeChatClient());

        guarded.GetService(typeof(ContentGuardingChatClient)).ShouldNotBeNull();
        bare.GetService(typeof(ContentGuardingChatClient)).ShouldBeNull();
    }

    [Fact]
    public void Registering_the_same_media_guard_twice_adds_it_once()
    {
        var services = new ServiceCollection();
        services.AddTracon().AddMediaContentGuard<NoOpMediaGuard>().AddMediaContentGuard<NoOpMediaGuard>();
        using var provider = services.BuildServiceProvider();

        provider.GetServices<IMediaContentGuard>().ShouldHaveSingleItem().ShouldBeOfType<NoOpMediaGuard>();
        provider.GetRequiredService<ContentGuardPipeline>().HasMediaGuards.ShouldBeTrue();
    }

    private static ChatMessage UserImage()
        => new(ChatRole.User, [new TextContent("look"), new DataContent(Image, "image/png")]);

    private static IEnumerable<ChatMessage> ToolTurn(object result)
        =>
        [
            new ChatMessage(ChatRole.User, "take a screenshot"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "screenshot")]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", result)]),
        ];

    private static ContentGuardPipeline Pipeline(
        IContentGuard[]? text = null,
        IMediaContentGuard[]? media = null,
        TraconContentGuardOptions? options = null)
        => new(
            text ?? [],
            new StaticOptionsMonitor<TraconContentGuardOptions>(options ?? new TraconContentGuardOptions()),
            new InMemoryAuditLog(),
            new AmbientAuditActorResolver(Options.Create(new TraconOptions())),
            FixedTenantContext.Default,
            NullLoggerFactory.Instance,
            metrics: null,
            mediaGuards: media ?? []);

    private static IChatClient Guarded(
        FakeChatClient inner,
        IContentGuard[]? text = null,
        IMediaContentGuard[]? media = null,
        TraconContentGuardOptions? options = null)
        => TestData
            .Providers(Pipeline(text, media, options), new Fakes.FakeModelProvider(inner))
            .CreateChatClient(TestData.Binding());

    private static async Task Collect(IAsyncEnumerable<ChatResponseUpdate> updates, List<ChatResponseUpdate> into)
    {
        await foreach (var update in updates)
        {
            into.Add(update);
        }
    }

    private static Task Drain(IAsyncEnumerable<ChatResponseUpdate> updates) => Collect(updates, []);

    private sealed class NoOpMediaGuard : IMediaContentGuard
    {
        public string Name => "noop";

        public ValueTask<ContentGuardResult> InspectAsync(MediaGuardContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ContentGuardResult.Allow);
    }
}
