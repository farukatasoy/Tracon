using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A workflow registered in code with a port name longer than every store holds: the host starts, and the first run fails
/// when its graph is built, before it publishes a request or writes an inbox row.
/// </summary>
/// <remarks>
/// The graph is built on every run, not when the workflow is registered, so the check cannot stop the host; what it must do
/// is fail the run early and by name, on every store. This goes through the real container and the run endpoint, the way a
/// consumer's workflow does.
/// </remarks>
public sealed class WorkflowPortNameLimitHttpTests
{
    private const string Flow = "long-port-flow";

    private static readonly string LongPort = "p" + new string('n', ExternalKeyWidth.MaxLength);

    [Fact]
    public async Task The_host_starts_and_the_first_run_fails_by_name_before_any_request_or_inbox_row()
    {
        await using var host = await TraconTestHost.StartAsync(static builder =>
        {
            builder.UseWorkflows();
            builder.AddWorkflow(Flow, static _ => Build(LongPort));
        });

        using var started = await host.Client.PostAsJsonAsync($"/tracon/api/workflows/{Flow}/run", new WorkflowRunHttpRequest { Message = "go" });

        started.StatusCode.ShouldBe(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());

        var frames = await SseReader.ReadAllAsync(await started.Content.ReadAsStreamAsync());
        var runId = WorkflowResponseHarness.RunIdOf(frames);
        var run = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull();

        run.Status.ShouldBe(RunStatus.Failed);

        var message = run.Error.ShouldNotBeNull().Message;

        message.ShouldContain($"Workflow '{Flow}'", Case.Sensitive);
        message.ShouldContain(LongPort, Case.Sensitive);
        message.ShouldContain(ExternalKeyWidth.MaxLength.ToString(CultureInfo.InvariantCulture), Case.Sensitive);

        var events = new List<RunEvent>();

        await foreach (var runEvent in host.Services.GetRequiredService<IRunStore>().ReadEventsAsync(runId, 0))
        {
            events.Add(runEvent);
        }

        events.ShouldNotContain(static runEvent => runEvent.Type == RunEventType.WorkflowRequest);
        (await host.Services.GetRequiredService<IWorkflowRequestStore>().ListByRunAsync(runId)).ShouldBeEmpty();
        (await host.Services.GetRequiredService<IWorkflowRequestStore>()
            .ListAsync(new WorkflowRequestQuery { State = WorkflowRequestState.All })).ShouldBeEmpty();
    }

    private static Workflow Build(string portId)
    {
        var port = RequestPort.Create<string, bool>(portId).BindAsExecutor(allowWrappedRequests: false);
        var start = ExecutorBindingExtensions.BindAsExecutor<List<ChatMessage>, string>(static _ => "Approve?", id: "start");
        var end = ExecutorBindingExtensions.BindAsExecutor<bool, string>(static approved => approved ? "approved" : "rejected", id: "end");

        return new WorkflowBuilder(start)
            .AddEdge(start, port)
            .AddEdge(port, end)
            .WithOutputFrom(end)
            .Build();
    }
}
