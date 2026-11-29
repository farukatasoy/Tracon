using System.Text.Json;

namespace Tracon.Workflows.UnitTests;

/// <summary>
/// The payload of a waiting workflow run's closing event names every request it waits on, by id and port, and nothing a
/// request asks; a run whose requests could not be read writes none rather than failing.
/// </summary>
public sealed class WorkflowAwaitingPayloadTests
{
    [Fact]
    public void Every_request_the_run_waits_on_is_named_by_its_id_and_port_and_its_prompt_is_not()
    {
        var payload = WorkflowRunner.AwaitingPayload(
        [
            (Request("req-1", "approve-port", "Approve the secret plan?"), 3L),
            (Request("req-2", "note-port", "Write the private note."), 5L),
        ]);

        using var document = JsonDocument.Parse(payload.ShouldNotBeNull());
        var items = document.RootElement.EnumerateArray().ToList();

        items.Count.ShouldBe(2);
        items[0].GetProperty("requestId").GetString().ShouldBe("req-1");
        items[0].GetProperty("portId").GetString().ShouldBe("approve-port");
        items[1].GetProperty("requestId").GetString().ShouldBe("req-2");
        items[1].GetProperty("portId").GetString().ShouldBe("note-port");
        items.ShouldAllBe(static item => item.EnumerateObject().Count() == 2);
        payload.ShouldNotContain("secret", Case.Insensitive);
        payload.ShouldNotContain("private", Case.Insensitive);
    }

    [Fact]
    public void A_run_whose_requests_could_not_be_read_writes_no_payload()
        => WorkflowRunner.AwaitingPayload([]).ShouldBeNull();

    private static WorkflowPendingRequest Request(string requestId, string portId, string prompt) => new()
    {
        RunId = Guid.NewGuid(),
        RequestId = requestId,
        PortId = portId,
        Prompt = prompt,
        Form = WorkflowRequestForm.Text,
        RequestedAt = DateTimeOffset.UtcNow,
    };
}
