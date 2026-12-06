using System.Text.Json;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// The user a scheduled job runs as is written into its payload by Tracon, over any user the payload names; a payload that
/// names one is what the endpoints refuse.
/// </summary>
/// <remarks>
/// A schedule's payload is typed by an administrator. A <c>userId</c> in it let one person spend under another's name. The
/// boundary cases (save, trigger, cron firing) run through the real host in <c>ScheduleAttributionTests</c>.
/// </remarks>
public sealed class ScheduleAttributionStampTests
{
    [Fact]
    public void The_stamp_replaces_the_user_an_envelope_names_and_keeps_its_items_and_labels()
    {
        var stamped = JobPayload.Stamp(
            JobHandlerKeys.Workflow,
            Json("""{"items":["one",{"message":"two"}],"userId":"bob","labels":{"team":"payments"}}"""),
            "ada");

        var content = JobPayload.Read(JobHandlerKeys.Workflow, stamped);

        content.Problem.ShouldBeNull();
        content.Items.ShouldBe(["one", """{"message":"two"}"""]);
        content.UserId.ShouldBe("ada");
        content.Labels.ShouldNotBeNull()["team"].ShouldBe("payments");
    }

    [Fact]
    public void A_stamp_with_no_user_removes_the_user_an_old_payload_names()
    {
        var stamped = JobPayload.Stamp(JobHandlerKeys.AgentBatch, Json("""{"items":["one"],"userId":"bob"}"""), userId: null);

        var content = JobPayload.Read(JobHandlerKeys.AgentBatch, stamped);

        content.UserId.ShouldBeNull();
        content.Items.ShouldBe(["one"]);
    }

    [Fact]
    public void A_plain_item_list_becomes_an_envelope_with_the_user()
    {
        var stamped = JobPayload.Stamp(JobHandlerKeys.AgentBatch, Json("""["one",{"message":"two"}]"""), "ada");

        var content = JobPayload.Read(JobHandlerKeys.AgentBatch, stamped);

        content.Items.ShouldBe(["one", """{"message":"two"}"""]);
        content.UserId.ShouldBe("ada");
    }

    [Theory]
    [InlineData("""["one"]""")]
    [InlineData("""{"message":"hello"}""")]
    public void A_payload_that_names_no_user_is_left_as_written_when_there_is_no_user(string payload)
        => JobPayload.Stamp(JobHandlerKeys.AgentBatch, Json(payload), userId: null).GetRawText().ShouldBe(Json(payload).GetRawText());

    [Fact]
    public void Another_handler_keys_payload_is_its_handlers_own_text()
    {
        var payload = Json("""{"items":["one"],"userId":"bob"}""");

        JobPayload.Stamp("contoso.report", payload, "ada").GetRawText().ShouldBe(payload.GetRawText());
        JobPayload.DeclaresUser("contoso.report", payload).ShouldBeFalse();
    }

    [Theory]
    [InlineData(JobHandlerKeys.Workflow, """{"items":["one"],"userId":"bob"}""", true)]
    [InlineData(JobHandlerKeys.AgentBatch, """{"userId":"bob"}""", true)]
    [InlineData(JobHandlerKeys.AgentBatch, """{"items":["one"],"userId":null}""", false)]
    [InlineData(JobHandlerKeys.AgentBatch, """{"items":["one"],"labels":{"team":"payments"}}""", false)]
    [InlineData(JobHandlerKeys.AgentBatch, """{"message":"hi","userId":"bob"}""", false)]
    [InlineData(JobHandlerKeys.AgentBatch, """["one"]""", false)]
    [InlineData(JobHandlerKeys.Eval, """{"suiteName":"nightly","userId":"bob"}""", true)]
    [InlineData(JobHandlerKeys.Eval, """{"suiteName":"nightly","labels":{"team":"payments"}}""", false)]
    public void A_payload_declares_a_user_only_where_its_handler_reads_one(string handlerKey, string payload, bool declares)
        => JobPayload.DeclaresUser(handlerKey, Json(payload)).ShouldBe(declares);

    [Fact]
    public void An_eval_payload_carries_its_attribution_to_the_handler()
    {
        var written = (new EvalJobPayload("nightly", null, null, null)
        {
            UserId = "ada",
            Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" },
        }).Write();

        var read = EvalJobPayload.TryRead(written).ShouldNotBeNull();

        read.UserId.ShouldBe("ada");
        read.Labels.ShouldNotBeNull()["team"].ShouldBe("payments");
    }

    /// <summary>
    /// A stored payload can come from an older build or straight from a store. A part that breaks a limit is dropped, so
    /// the handler opens its scope with no user instead of failing the job on every attempt.
    /// </summary>
    [Theory]
    [InlineData("""{"suiteName":"nightly","userId":42}""")]
    [InlineData("""{"suiteName":"nightly","userId":"   "}""")]
    [InlineData("""{"suiteName":"nightly","labels":["team"]}""")]
    [InlineData("""{"suiteName":"nightly","labels":{"team":1}}""")]
    public void An_eval_payload_whose_attribution_is_malformed_reads_with_none(string payload)
    {
        var read = EvalJobPayload.TryRead(Json(payload)).ShouldNotBeNull();

        read.UserId.ShouldBeNull();
        read.Labels.ShouldBeNull();
        read.SuiteName.ShouldBe("nightly");

        using var scope = AmbientRunAttributionScope.Begin(read.UserId, read.Labels);
    }

    [Fact]
    public void An_eval_payload_whose_user_breaks_the_limit_reads_with_no_user()
    {
        var payload = Json($$"""{"suiteName":"nightly","userId":"{{new string('u', RunLabels.MaxUserIdLength + 1)}}"}""");

        EvalJobPayload.TryRead(payload).ShouldNotBeNull().UserId.ShouldBeNull();
        EvalJobPayload.LabelsProblem(Json("""{"suiteName":"nightly","labels":{"team":1}}""")).ShouldNotBeNull();
        EvalJobPayload.LabelsProblem(Json("""{"suiteName":"nightly","labels":{"team":"payments"}}""")).ShouldBeNull();
    }

    [Theory]
    [InlineData(JobHandlerKeys.WorkflowRun, JobHandlerKeys.Workflow)]
    [InlineData(JobHandlerKeys.AgentRun, JobHandlerKeys.AgentBatch)]
    [InlineData(JobHandlerKeys.ApprovalResume, "continues one run")]
    [InlineData(JobHandlerKeys.RunContinuation, "continues one run")]
    public void The_keys_that_carry_one_run_are_never_schedulable(string handlerKey, string guidance)
    {
        NeverSchedulableHandlerKeys.Contains(handlerKey).ShouldBeTrue();
        NeverSchedulableHandlerKeys.Refusal(handlerKey).ShouldContain(guidance);
    }

    [Theory]
    [InlineData(JobHandlerKeys.Eval)]
    [InlineData(JobHandlerKeys.AgentBatch)]
    [InlineData(JobHandlerKeys.Workflow)]
    [InlineData(null)]
    public void Every_other_key_may_be_scheduled(string? handlerKey)
        => NeverSchedulableHandlerKeys.Contains(handlerKey).ShouldBeFalse();

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();
}
