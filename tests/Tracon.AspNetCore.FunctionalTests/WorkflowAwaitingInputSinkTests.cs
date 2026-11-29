using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowResponseHarness;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A host that answers a workflow request from its <see cref="IRunEventSink"/> the moment it hears
/// <see cref="RunEventType.RunAwaitingInput"/>: the run is waiting in the store, its request is pending and has its inbox
/// row, and the answer is queued.
/// </summary>
/// <remarks>
/// Before, the sink heard the event before the row said <see cref="RunStatus.AwaitingInput"/> and before the inbox rows were
/// written: the pending list was empty and the answer was refused as "the run is not waiting".
/// </remarks>
public sealed class WorkflowAwaitingInputSinkTests
{
    [Fact]
    public async Task A_sink_that_answers_the_request_it_is_told_about_finds_the_run_waiting_and_queues_the_answer()
    {
        var sink = new AnsweringSink();
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(configureServices: services => services.AddSingleton<IRunEventSink>(sp => sink.Attach(sp)));

        var (runId, requestId) = await RunToAwaitAsync(host, BranchFlow);

        var heard = sink.Heard.ShouldHaveSingleItem();

        heard.RunId.ShouldBe(runId);
        heard.Failure.ShouldBeNull();
        heard.Status.ShouldBe(RunStatus.AwaitingInput);
        heard.Pending.ShouldBe([requestId]);
        heard.InboxRows.ShouldBe(1, "the inbox row is written before the sinks hear the end");

        // The payload names the request and its port, and nothing the request asks.
        using (var payload = JsonDocument.Parse(heard.Payload.ShouldNotBeNull()))
        {
            var item = payload.RootElement.EnumerateArray().ShouldHaveSingleItem();

            item.GetProperty("requestId").GetString().ShouldBe(requestId);
            item.GetProperty("portId").GetString().ShouldBe(Port);
            item.EnumerateObject().Select(static property => property.Name).ShouldBe(["requestId", "portId"], ignoreOrder: true);
        }

        heard.Payload.ShouldNotContain("the draft", Case.Insensitive, "the prompt never goes into the closing event");

        var answered = heard.Answer.ShouldNotBeNull();

        (await WaitForStatusAsync(host, answered.RunId, RunStatus.Completed)).SessionId.ShouldNotBeNull();
        (await RunAsync(host, runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.AwaitingInput, "an answer is a new run");

        // The stored closing event and the one the stream returned carry the same payload.
        var stored = (await host.Services.GetRequiredService<IRunStore>().ReadEventsAsync(runId).ToListAsync())
            .Last(static runEvent => runEvent.Type == RunEventType.RunAwaitingInput);

        stored.Payload.ShouldBe(heard.Payload);
    }

    [Fact]
    public async Task A_sink_that_reads_the_waiting_run_under_another_tenant_finds_nothing()
    {
        var sink = new AnsweringSink { ReadAsTenant = "tenant-b", Answer = false };
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(
            tenancy: true,
            configureServices: services => services.AddSingleton<IRunEventSink>(sp => sink.Attach(sp)));

        var (runId, _) = await RunToAwaitAsync(host, BranchFlow, tenant: "tenant-a");

        var heard = sink.Heard.ShouldHaveSingleItem();

        heard.RunId.ShouldBe(runId);
        heard.Failure.ShouldBeOfType<TraconException>("a run of another tenant is not found");
        heard.InboxRows.ShouldBe(0);
    }

    /// <summary>What the sink found when it heard a run's <see cref="RunEventType.RunAwaitingInput"/>.</summary>
    private sealed record Heard(
        Guid RunId,
        string? Payload,
        RunStatus? Status,
        IReadOnlyList<string> Pending,
        int InboxRows,
        WorkflowQueuedRun? Answer,
        Exception? Failure);

    /// <summary>Lists the pending requests of a run that waits and queues an answer to the first, inline in the sink.</summary>
    private sealed class AnsweringSink : IRunEventSink
    {
        private readonly List<Heard> _heard = [];
        private IServiceProvider? _services;

        public string? ReadAsTenant { get; init; }

        public bool Answer { get; init; } = true;

        public IReadOnlyList<Heard> Heard
        {
            get
            {
                lock (_heard)
                {
                    return [.. _heard];
                }
            }
        }

        public AnsweringSink Attach(IServiceProvider services)
        {
            _services = services;

            return this;
        }

        public async ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
        {
            if (runEvent.Type != RunEventType.RunAwaitingInput)
            {
                return;
            }

            await using var scope = _services!.CreateAsyncScope();
            using var tenant = AmbientTenantScope.Begin(ReadAsTenant ?? runEvent.TenantId ?? "default");

            RunStatus? status = null;
            IReadOnlyList<string> pending = [];
            var inboxRows = 0;
            WorkflowQueuedRun? answer = null;
            Exception? failure = null;

            try
            {
                status = (await scope.ServiceProvider.GetRequiredService<IRunStore>().GetRunAsync(runEvent.RunId, CancellationToken.None))?.Status;
                inboxRows = (await scope.ServiceProvider.GetRequiredService<IWorkflowRequestStore>().ListByRunAsync(runEvent.RunId, CancellationToken.None)).Count;

                var requests = await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().ListPendingRequestsAsync(runEvent.RunId, CancellationToken.None);

                pending = [.. requests.Select(static request => request.RequestId)];

                if (Answer && pending.Count > 0)
                {
                    answer = await scope.ServiceProvider.GetRequiredService<IWorkflowRunQueue>().EnqueueRespondAsync(
                        new WorkflowEnqueueRespondRequest { RunId = runEvent.RunId, RequestId = pending[0], Approved = true },
                        CancellationToken.None);
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            lock (_heard)
            {
                _heard.Add(new Heard(runEvent.RunId, runEvent.Payload, status, pending, inboxRows, answer, failure));
            }
        }
    }
}
