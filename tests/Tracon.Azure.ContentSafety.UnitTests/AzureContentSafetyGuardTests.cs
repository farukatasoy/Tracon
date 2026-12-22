using Tracon.Azure.ContentSafety.UnitTests.Infrastructure;

namespace Tracon.Azure.ContentSafety.UnitTests;

/// <summary>What the text guard sends, what it caches and how it treats failure and cancellation.</summary>
public sealed class AzureContentSafetyGuardTests
{
    [Theory]
    [InlineData(ContentGuardSource.UserMessage, ContentGuardDirection.Input, "userPrompt")]
    [InlineData(ContentGuardSource.Unknown, ContentGuardDirection.Input, "userPrompt")]
    [InlineData(ContentGuardSource.ToolResult, ContentGuardDirection.Input, "documents")]
    [InlineData(ContentGuardSource.Document, ContentGuardDirection.Input, "documents")]
    [InlineData(ContentGuardSource.SkillResource, ContentGuardDirection.Input, "documents")]
    [InlineData(ContentGuardSource.ModelOutput, ContentGuardDirection.Input, "documents")]
    [InlineData(ContentGuardSource.ModelOutput, ContentGuardDirection.Output, null)]
    public async Task Prompt_shields_reads_what_an_attacker_can_write(
        ContentGuardSource source, ContentGuardDirection direction, string? field)
    {
        var handler = ScriptedHandler.Clean();
        using var harness = new GuardHarness(handler);

        await harness.InspectAsync("payload", source, direction);

        handler.Requests.Count(static request => request.Is("text:analyze")).ShouldBe(1);
        var shield = handler.Requests.Where(static request => request.Is("text:shieldPrompt")).ToList();

        if (field is null)
        {
            shield.ShouldBeEmpty();
        }
        else
        {
            // Both fields are sent; the one that carries the text says how Prompt Shields reads it.
            var body = shield.ShouldHaveSingleItem().Json;
            var userPrompt = body.GetProperty("userPrompt").GetString();
            var documents = body.GetProperty("documents").EnumerateArray().Select(static d => d.GetString()).ToList();

            if (string.Equals(field, "userPrompt", StringComparison.Ordinal))
            {
                userPrompt.ShouldBe("payload");
                documents.ShouldBeEmpty();
            }
            else
            {
                userPrompt.ShouldBeEmpty();
                documents.ShouldBe(["payload"]);
            }
        }
    }

    [Theory]
    [InlineData(ContentGuardSource.UserMessage, AzureContentSafetyRuleNames.UserPromptAttack)]
    [InlineData(ContentGuardSource.ToolResult, AzureContentSafetyRuleNames.DocumentAttack)]
    public async Task A_detected_attack_blocks(ContentGuardSource source, string rule)
    {
        using var harness = new GuardHarness(new ScriptedHandler(static request => ScriptedHandler.Ok(
            request.Is("text:shieldPrompt")
                ? """{"userPromptAnalysis":{"attackDetected":true},"documentsAnalysis":[{"attackDetected":true}]}"""
                : ScriptedHandler.Ratings())));

        var verdict = await harness.InspectAsync("payload", source);

        verdict.Action.ShouldBe(ContentGuardAction.Block);
        verdict.RuleName.ShouldBe(rule);
    }

    [Fact]
    public async Task A_block_wins_over_a_failure_of_the_other_check()
    {
        using var harness = new GuardHarness(
            new ScriptedHandler(static request => request.Is("text:shieldPrompt")
                ? ScriptedHandler.Ok("""{"userPromptAnalysis":{"attackDetected":true}}""")
                : ScriptedHandler.Answer(System.Net.HttpStatusCode.Forbidden)),
            options => options.MaxRetries = 0);

        var verdict = await harness.InspectAsync("payload");

        verdict.RuleName.ShouldBe(AzureContentSafetyRuleNames.UserPromptAttack);
    }

    [Fact]
    public async Task A_failure_with_no_block_fails_the_inspection()
    {
        using var harness = new GuardHarness(
            new ScriptedHandler(static request => request.Is("text:shieldPrompt")
                ? ScriptedHandler.Ok("""{"userPromptAnalysis":{"attackDetected":false}}""")
                : ScriptedHandler.Answer(System.Net.HttpStatusCode.Forbidden)),
            options => options.MaxRetries = 0);

        await Should.ThrowAsync<TraconException>(async () => await harness.InspectAsync("payload"));
    }

    [Fact]
    public async Task An_allowed_text_is_not_sent_again_and_a_blocked_one_is()
    {
        var handler = new ScriptedHandler(static request => ScriptedHandler.Ok(
            request.Body.Contains("bad", StringComparison.Ordinal)
                ? """{"userPromptAnalysis":{"attackDetected":true},"categoriesAnalysis":[{"category":"Hate","severity":0},{"category":"SelfHarm","severity":0},{"category":"Sexual","severity":0},{"category":"Violence","severity":0}]}"""
                : ScriptedHandler.CleanBody(request.Operation)));
        using var harness = new GuardHarness(handler);

        await harness.InspectAsync("fine");
        await harness.InspectAsync("fine");
        handler.Requests.Count.ShouldBe(2);

        await harness.InspectAsync("bad");
        await harness.InspectAsync("bad");

        // The moderation allowed "bad" and is cached; Prompt Shields blocked it and is asked again.
        handler.Requests.Count.ShouldBe(5);
    }

    [Fact]
    public async Task A_cancellation_is_not_a_block_and_is_not_cached()
    {
        using var cancel = new CancellationTokenSource();
        var cancelled = false;
        var handler = new ScriptedHandler(async (request, token) =>
        {
            if (!cancelled)
            {
                cancelled = true;
                await cancel.CancelAsync();
                token.ThrowIfCancellationRequested();
            }

            return ScriptedHandler.Ok(ScriptedHandler.CleanBody(request.Operation));
        });
        using var harness = new GuardHarness(handler);

        await Should.ThrowAsync<OperationCanceledException>(
            async () => await harness.InspectAsync("payload", cancellationToken: cancel.Token));

        var before = handler.Requests.Count;
        (await harness.InspectAsync("payload")).ShouldBeSameAs(ContentGuardResult.Allow);

        // Both checks are asked again: nothing of the cancelled inspection was remembered.
        handler.Requests.Count.ShouldBe(before + 2);
    }

    [Fact]
    public async Task A_long_text_is_inspected_segment_by_segment_and_one_bad_segment_blocks()
    {
        var handler = new ScriptedHandler(static request => ScriptedHandler.Ok(
            request.Is("text:analyze") && request.Body.Contains("needle", StringComparison.Ordinal)
                ? ScriptedHandler.Ratings(violence: 6)
                : ScriptedHandler.CleanBody(request.Operation)));
        using var harness = new GuardHarness(handler);
        var text = new string('a', 25_000) + " needle";

        var verdict = await harness.InspectAsync(text);

        verdict.RuleName.ShouldBe(AzureContentSafetyRuleNames.TextViolence);
        handler.Requests.Count(static request => request.Is("text:analyze")).ShouldBe(3);
        handler.Requests.ShouldAllBe(static request => request.Body.Length < 10_200);
    }

    [Fact]
    public async Task A_text_past_the_segment_cap_is_blocked_without_a_request()
    {
        var handler = ScriptedHandler.Clean();
        using var harness = new GuardHarness(handler, options => options.MaxSegmentsPerText = 2);

        var verdict = await harness.InspectAsync(new string('a', 19_600));

        verdict.RuleName.ShouldBe(AzureContentSafetyRuleNames.TextTooLarge);
        handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task With_both_text_checks_off_nothing_is_sent()
    {
        var handler = ScriptedHandler.Clean();
        using var harness = new GuardHarness(handler, options =>
        {
            options.PromptShields = false;
            options.TextModeration = false;
        });

        (await harness.InspectAsync("payload")).Action.ShouldBe(ContentGuardAction.Allow);
        handler.Requests.ShouldBeEmpty();
    }
}
