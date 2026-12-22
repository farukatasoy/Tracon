using System.Text.Json;

namespace Tracon.Core.UnitTests.Recording;

/// <summary>
/// The <c>tracon.tool.progress</c> event: a server's numbers and message, written so that a reader can trust the
/// shape and the size.
/// </summary>
public sealed class ToolProgressEventPayloadTests
{
    [Fact]
    public void A_report_names_the_call_and_holds_the_numbers_and_the_message()
    {
        var draft = ToolProgressEventPayload.Describe("srv_tool", "call-1", 3, 10, "indexing");

        draft.Type.ShouldBe(RunEventType.Custom);
        draft.CustomType.ShouldBe(RunEventCustomTypes.ToolProgress);
        draft.ToolName.ShouldBe("srv_tool");
        draft.ToolCallId.ShouldBe("call-1");
        draft.Text.ShouldBe("progress: 3/10");

        using var payload = JsonDocument.Parse(draft.Payload!);
        payload.RootElement.EnumerateObject().Select(static p => p.Name).ShouldBe(["type", "progress", "total", "message"]);
        payload.RootElement.GetProperty("type").GetString().ShouldBe("tool_progress");
        payload.RootElement.GetProperty("progress").GetDouble().ShouldBe(3);
        payload.RootElement.GetProperty("total").GetDouble().ShouldBe(10);
        payload.RootElement.GetProperty("message").GetString().ShouldBe("indexing");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0f)]
    [InlineData(-5f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void A_total_that_means_nothing_is_left_out(float? total)
    {
        var draft = ToolProgressEventPayload.Describe("srv_tool", null, 0.5f, total, message: null);

        draft.Text.ShouldBe("progress: 0.5");

        using var payload = JsonDocument.Parse(draft.Payload!);
        payload.RootElement.EnumerateObject().Select(static p => p.Name).ShouldBe(["type", "progress"]);
    }

    [Theory]
    [InlineData(0f, true)]
    [InlineData(1e30f, true)]
    [InlineData(-1f, false)]
    [InlineData(float.NaN, false)]
    [InlineData(float.PositiveInfinity, false)]
    [InlineData(float.NegativeInfinity, false)]
    public void Only_a_finite_progress_of_zero_or_more_is_reported(float progress, bool reportable)
        => ToolProgressEventPayload.IsReportable(progress).ShouldBe(reportable);

    [Fact]
    public void A_huge_message_is_cut_at_2048_characters()
    {
        var draft = ToolProgressEventPayload.Describe("srv_tool", null, 1, null, new string('m', 1024 * 1024));

        using var payload = JsonDocument.Parse(draft.Payload!);
        var message = payload.RootElement.GetProperty("message").GetString()!;
        message.Length.ShouldBeLessThan(2100);
        message.ShouldStartWith(new string('m', 2048));
        message.Length.ShouldBeGreaterThan(2048, "it ends with the truncation mark");
    }

    [Fact]
    public void A_message_is_cut_further_so_the_payload_stays_whole_json_within_the_writers_limit()
    {
        // Every character of this text is six in escaped JSON, so a fixed cap in characters would not fit.
        var draft = ToolProgressEventPayload.Describe("srv_tool", null, 1, 2, new string('é', 4000), maxPayloadLength: 500);

        draft.Payload!.Length.ShouldBeLessThanOrEqualTo(500);

        using var payload = JsonDocument.Parse(draft.Payload);
        payload.RootElement.GetProperty("progress").GetDouble().ShouldBe(1);
        payload.RootElement.GetProperty("total").GetDouble().ShouldBe(2);
    }

    [Fact]
    public void A_lone_surrogate_in_the_message_becomes_a_replacement_character()
    {
        var draft = ToolProgressEventPayload.Describe("srv_tool", null, 1, null, "a\ud83d");

        using var payload = JsonDocument.Parse(draft.Payload!);
        payload.RootElement.GetProperty("message").GetString().ShouldBe("a�");
    }
}
