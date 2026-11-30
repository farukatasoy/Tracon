using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Tracon.Testing.UnitTests;

/// <summary>
/// <see cref="TraconTestHost.StopAsync"/> stops the host as a deployment does, so a test reads the record a stopped worker
/// leaves: a queued workflow run that the stop cut off closes <c>Canceled</c> with the error type <c>interrupted</c>.
/// </summary>
/// <remarks>
/// That record is the one a run event sink tells a stopped host from a cancel by. Only the worker's own stop produces it:
/// a handler called directly with a job context the test built has none of the worker's stop signals.
/// </remarks>
public sealed class TraconTestHostStopTests
{
    private const string Workflow = "held-flow";
    private const string Node = "hold";

    [Fact]
    public async Task A_queued_workflow_run_the_stop_cuts_off_is_recorded_as_interrupted_and_stays_readable()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var host = await TraconTestHost.StartAsync(options => options.ConfigureTracon = tracon =>
        {
            tracon.UseWorkflows();
            tracon.AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>(
                Node,
                _ => async (messages, _, cancellationToken) =>
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // delay: simulated

                    return messages;
                });
        });

        try
        {
            using (var saved = await host.Client.PutAsJsonAsync(
                       $"/tracon/api/workflows/{Workflow}",
                       new
                       {
                           kind = "Sequential",
                           nodes = new[] { new { name = Node, kind = "Function" } },
                       }))
            {
                saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/workflows/{Workflow}/run")
            {
                Content = JsonContent.Create(new { message = "episode 7" }),
            };
            request.Headers.Add("Prefer", "respond-async");

            using var accepted = await host.Client.SendAsync(request);
            accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync());

            using var body = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
            var runId = body.RootElement.GetProperty("runId").GetGuid();

            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await host.StopAsync();

            var run = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull();

            run.Status.ShouldBe(RunStatus.Canceled);
            run.Error.ShouldNotBeNull().Type.ShouldBe(TraconErrorTypes.Interrupted);
            run.CancelRequestedAt.ShouldBeNull("nobody asked for a cancel: the host stopped");
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_client_no_longer_reaches_the_endpoints_once_the_host_has_stopped()
    {
        var host = await TraconTestHost.StartAsync();

        try
        {
            using (var before = await host.Client.GetAsync("/tracon/api/agents"))
            {
                before.StatusCode.ShouldBe(HttpStatusCode.OK);
            }

            await host.StopAsync();

            await Should.ThrowAsync<Exception>(async () =>
            {
                using var after = await host.Client.GetAsync("/tracon/api/agents");
            });
        }
        finally
        {
            await host.DisposeAsync();
        }
    }
}
