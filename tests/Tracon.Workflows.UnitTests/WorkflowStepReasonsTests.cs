using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace Tracon.Workflows.UnitTests;

/// <summary>Which finish reason of a streamed step counts, and what the notice of an incomplete one says.</summary>
public sealed class WorkflowStepReasonsTests
{
    [Fact]
    public void The_last_reason_a_step_reports_is_the_one_that_counts()
    {
        var reasons = new WorkflowStepReasons();

        reasons.Observe(Update("first", ChatFinishReason.Length));
        reasons.Observe(Update("first", ChatFinishReason.Stop));
        reasons.Observe(Update("second", ChatFinishReason.ToolCalls));
        reasons.Observe(Update("second", ChatFinishReason.Length));

        var notice = reasons.TakeNotices().ShouldHaveSingleItem();

        notice.ToolName.ShouldBe("second");
        Reason(notice).ShouldBe("output_limit");
    }

    [Fact]
    public void Each_cut_step_is_reported_once_and_then_forgotten()
    {
        var reasons = new WorkflowStepReasons();

        reasons.Observe(Update("first", ChatFinishReason.ContentFilter));
        reasons.Observe(Update("second", TraconFinishReasons.ContextWindowExceeded));
        reasons.Observe(Update("third", null));

        var notices = reasons.TakeNotices();

        notices.Select(static notice => (notice.ToolName, Reason(notice)))
            .ShouldBe([("first", "content_filter"), ("second", "context_window")], ignoreOrder: true);
        reasons.TakeNotices().ShouldBeEmpty();
    }

    [Fact]
    public void A_step_that_fails_after_it_reported_its_reason_has_no_notice()
    {
        var reasons = new WorkflowStepReasons();

        reasons.Observe(Update("failing", ChatFinishReason.Length));
        reasons.Observe(Update("sibling", ChatFinishReason.Length));
        reasons.Observe(new ExecutorFailedEvent("failing", new InvalidOperationException("cut JSON")));

        reasons.TakeNotices().ShouldHaveSingleItem().ToolName.ShouldBe("sibling");
    }

    [Fact]
    public void An_update_that_names_no_executor_is_not_a_step()
    {
        var reasons = new WorkflowStepReasons();

        reasons.Observe(Update(string.Empty, ChatFinishReason.Length));
        reasons.Observe(new WorkflowStartedEvent(message: null));

        reasons.TakeNotices().ShouldBeEmpty();
    }

    [Fact]
    public void The_notice_of_a_step_that_asked_for_the_whole_answer_reads_the_same()
    {
        var mapped = WorkflowEventMapper.Map(new WorkflowStepIncompleteEvent("writer", ChatFinishReason.Length));

        mapped.IsKnown.ShouldBeTrue();

        var draft = mapped.Draft.ShouldNotBeNull();

        draft.Type.ShouldBe(RunEventType.Custom);
        draft.CustomType.ShouldBe(RunEventCustomTypes.WorkflowStepIncomplete);
        draft.ToolName.ShouldBe("writer");

        using var payload = JsonDocument.Parse(draft.Payload.ShouldNotBeNull());

        payload.RootElement.GetProperty("executorId").GetString().ShouldBe("writer");
        payload.RootElement.EnumerateObject().Select(static property => property.Name).ShouldBe(["executorId", "reason"]);
    }

    private static AgentResponseUpdateEvent Update(string executorId, ChatFinishReason? reason)
        => new(executorId, new AgentResponseUpdate(ChatRole.Assistant, "text") { FinishReason = reason });

    private static string Reason(RunEventDraft notice)
    {
        using var payload = JsonDocument.Parse(notice.Payload!);

        return payload.RootElement.GetProperty("reason").GetString()!;
    }
}
