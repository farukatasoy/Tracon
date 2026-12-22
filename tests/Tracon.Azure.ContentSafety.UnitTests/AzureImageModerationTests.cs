using Tracon.Azure.ContentSafety.UnitTests.Infrastructure;

namespace Tracon.Azure.ContentSafety.UnitTests;

/// <summary>Which content the image guard sends, and what it blocks without an answer.</summary>
public sealed class AzureImageModerationTests
{
    [Fact]
    public async Task A_rated_image_at_the_threshold_is_blocked_by_category()
    {
        using var harness = new GuardHarness(new ScriptedHandler(static _ => ScriptedHandler.Ok(ScriptedHandler.Ratings(sexual: 4))));

        var verdict = await harness.InspectImageAsync(GuardHarness.Png());

        verdict.RuleName.ShouldBe(AzureContentSafetyRuleNames.ImageSexual);
        verdict.Reason.ShouldBe("Azure AI Content Safety rated the image sexual severity 4 (threshold 4).");
    }

    [Theory]
    [InlineData("image/png", "89504E470D0A1A0A")]
    [InlineData("image/jpeg", "FFD8FFE000104A46")]
    [InlineData("image/gif", "4749463839610100")]
    [InlineData("IMAGE/BMP", "424D3A0000000000")]
    [InlineData("image/tiff", "49492A0008000000")]
    [InlineData("image/tiff", "4D4D002A00000008")]
    [InlineData("image/webp", "524946462400000057454250")]
    public async Task Every_format_the_service_reads_is_sent(string mediaType, string hex)
    {
        var handler = ScriptedHandler.Clean();
        using var harness = new GuardHarness(handler);

        (await harness.InspectImageAsync(Convert.FromHexString(hex), mediaType)).Action.ShouldBe(ContentGuardAction.Allow);

        handler.Requests.ShouldHaveSingleItem().Operation.ShouldBe("image:analyze");
    }

    [Theory]
    [InlineData("image/svg+xml", "3C737667203E")]
    [InlineData("image/heic", "000000186674797068656963")]
    [InlineData("image/png", "")]
    [InlineData("image/webp", "524946462400000041564920")]
    public async Task An_image_the_service_cannot_read_is_blocked_without_a_request(string mediaType, string hex)
    {
        var handler = ScriptedHandler.Clean();
        using var harness = new GuardHarness(handler);

        var verdict = await harness.InspectImageAsync(Convert.FromHexString(hex), mediaType);

        verdict.RuleName.ShouldBe(AzureContentSafetyRuleNames.ImageNotInspectable);
        handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_image_over_four_megabytes_is_blocked_without_a_request()
    {
        var handler = ScriptedHandler.Clean();
        using var harness = new GuardHarness(handler);

        var verdict = await harness.InspectImageAsync(GuardHarness.Png((4 * 1024 * 1024) + 1));

        verdict.RuleName.ShouldBe(AzureContentSafetyRuleNames.ImageNotInspectable);
        handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_image_the_service_refuses_is_blocked()
    {
        using var harness = new GuardHarness(
            new ScriptedHandler(static _ => ScriptedHandler.Answer(System.Net.HttpStatusCode.BadRequest)));

        var verdict = await harness.InspectImageAsync(GuardHarness.Png());

        verdict.RuleName.ShouldBe(AzureContentSafetyRuleNames.ImageNotInspectable);
        verdict.Reason.ShouldBe("Azure AI Content Safety refused the image (HTTP 400).");
    }

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("audio/wav")]
    [InlineData("text/plain")]
    public async Task Content_that_is_not_an_image_is_not_this_guards_job(string mediaType)
    {
        var handler = ScriptedHandler.Clean();
        using var harness = new GuardHarness(handler);

        (await harness.InspectImageAsync(new byte[] { 1, 2, 3 }, mediaType)).Action.ShouldBe(ContentGuardAction.Allow);
        handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task With_image_moderation_off_nothing_is_sent()
    {
        var handler = ScriptedHandler.Clean();
        using var harness = new GuardHarness(handler, options => options.ImageModeration = false);

        (await harness.InspectImageAsync(GuardHarness.Png())).Action.ShouldBe(ContentGuardAction.Allow);
        handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_allowed_image_is_sent_once_per_tenant()
    {
        var handler = ScriptedHandler.Clean();
        using var harness = new GuardHarness(handler);

        await harness.InspectImageAsync(GuardHarness.Png());
        await harness.InspectImageAsync(GuardHarness.Png());
        await harness.InspectImageAsync(GuardHarness.Png(), tenant: "globex");

        handler.Requests.Count.ShouldBe(2);
    }
}
