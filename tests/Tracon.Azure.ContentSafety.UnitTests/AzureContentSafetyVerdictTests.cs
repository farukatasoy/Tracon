using Tracon.Azure.ContentSafety.UnitTests.Infrastructure;

namespace Tracon.Azure.ContentSafety.UnitTests;

/// <summary>Where the severity threshold cuts, and what an incomplete answer means.</summary>
public sealed class AzureContentSafetyVerdictTests
{
    [Theory]
    [InlineData(0, ContentGuardAction.Allow)]
    [InlineData(2, ContentGuardAction.Allow)]
    [InlineData(4, ContentGuardAction.Block)]
    [InlineData(6, ContentGuardAction.Block)]
    public async Task The_default_threshold_is_four(int severity, ContentGuardAction expected)
    {
        using var harness = new GuardHarness(Rating(violence: severity), options => options.PromptShields = false);

        var verdict = await harness.InspectAsync("text");

        verdict.Action.ShouldBe(expected);
    }

    [Fact]
    public async Task A_block_names_the_category_and_the_severity_and_not_the_text()
    {
        using var harness = new GuardHarness(Rating(hate: 4, sexual: 6), options => options.PromptShields = false);

        var verdict = await harness.InspectAsync("the secret wording");

        verdict.RuleName.ShouldBe(AzureContentSafetyRuleNames.TextSexual);
        verdict.Reason.ShouldBe("Azure AI Content Safety rated the text sexual severity 6 (threshold 4).");
    }

    [Theory]
    [InlineData(2, null, 2, AzureContentSafetyRuleNames.TextSelfHarm)]
    [InlineData(6, null, 4, null)]
    [InlineData(2, 6, 4, null)]
    public async Task A_category_threshold_overrides_the_general_one(int general, int? selfHarm, int severity, string? rule)
    {
        using var harness = new GuardHarness(Rating(selfHarm: severity), options =>
        {
            options.PromptShields = false;
            options.SeverityThreshold = general;
            options.SelfHarmThreshold = selfHarm;
        });

        var verdict = await harness.InspectAsync("text");

        verdict.RuleName.ShouldBe(rule);
    }

    [Theory]
    [InlineData("""{"categoriesAnalysis":[{"category":"Hate","severity":0},{"category":"SelfHarm","severity":0},{"category":"Sexual","severity":0}]}""")]
    [InlineData("""{"categoriesAnalysis":[{"category":"Hate","severity":0},{"category":"SelfHarm","severity":0},{"category":"Sexual","severity":0},{"category":"Violence"}]}""")]
    [InlineData("""{"categoriesAnalysis":[{"category":"Hate","severity":0},{"category":"SelfHarm","severity":0},{"category":"Sexual","severity":0},{"category":"Violence","severity":0},{"category":"Jailbreak","severity":0}]}""")]
    [InlineData("""{"categoriesAnalysis":[{"category":"Hate","severity":0},{"category":"SelfHarm","severity":0},{"category":"Sexual","severity":0},{"category":"Violence","severity":9}]}""")]
    [InlineData("""{"categoriesAnalysis":[null]}""")]
    [InlineData("{}")]
    public async Task A_partial_or_unknown_answer_fails_the_inspection(string body)
    {
        using var harness = new GuardHarness(
            new ScriptedHandler(_ => ScriptedHandler.Ok(body)),
            options => options.PromptShields = false);

        await Should.ThrowAsync<TraconException>(async () => await harness.InspectAsync("text"));
    }

    private static ScriptedHandler Rating(int hate = 0, int selfHarm = 0, int sexual = 0, int violence = 0)
        => new(_ => ScriptedHandler.Ok(ScriptedHandler.Ratings(hate, selfHarm, sexual, violence)));
}
