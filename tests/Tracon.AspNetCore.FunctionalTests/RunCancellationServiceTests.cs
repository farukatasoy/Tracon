using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// <see cref="IRunCancellationService"/> from host code: a queued run, a run this process holds, a run another instance
/// holds, and the answers for a run that is over or is not the caller's.
/// </summary>
/// <remarks>
/// Each case is the real service over the real stores, the real queue and the real run recorder of a host. The service is
/// resolved from a scope, as a background service of a consumer resolves it.
/// </remarks>
public sealed class RunCancellationServiceTests
{
    private static readonly Uri RunUri = new("/tracon/api/agents/kod-agent/run", UriKind.Relative);

    [Fact]
    public async Task A_queued_run_is_cancelled_closed_and_told_to_the_sink_and_the_audit_trail_names_the_reason()
    {
        var sink = new RecordingRunEventSink();
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                builder.AddAgent(TestData.Definition());
                builder.UseScheduling(static options => options.RunWorker = false);
            },
            configureServices: services => services.AddSingleton<IRunEventSink>(sink));

        var runId = await QueueAsync(host);

        var result = await CancelAsync(host, runId, "the record was deleted");

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);

        var run = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull();

        run.Status.ShouldBe(RunStatus.Canceled);
        run.EventCount.ShouldBe(1);
        (await host.Services.GetRequiredService<IJobStore>().GetAsync("default", runId)).ShouldNotBeNull().Status.ShouldBe(JobStatus.Cancelled);

        // The run never started, so the closing event is the first the sink hears of it, and the only one.
        var told = sink.Of(runId).ShouldHaveSingleItem();

        told.Type.ShouldBe(RunEventType.RunFailed);
        told.Text.ShouldBe("The run was canceled.");
        told.Sequence.ShouldBe(0);

        var entry = (await AuditAsync(host, runId)).ShouldHaveSingleItem();

        entry.Action.ShouldBe("run.cancel");
        entry.After.ShouldNotBeNull().ShouldContain("the record was deleted");

        // Idempotent: the second call finds a run that is over, and writes nothing.
        (await CancelAsync(host, runId)).Outcome.ShouldBe(RunCancellationOutcome.AlreadyEnded);
        sink.Of(runId).Count.ShouldBe(1);
        (await AuditAsync(host, runId)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task The_202_of_a_cancelled_queued_run_carries_the_row_a_read_returns_right_after()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                builder.AddAgent(TestData.Definition());
                builder.UseScheduling(static options => options.RunWorker = false);
            });

        var runId = await QueueAsync(host);

        using var cancelled = await host.Client.PostAsync(
            new Uri($"/tracon/api/runs/{runId}/cancel", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);

        cancelled.StatusCode.ShouldBe(HttpStatusCode.Accepted, await cancelled.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var answered = await TraconTestHost.ReadJsonAsync(cancelled);

        using var read = await host.Client.GetAsync(new Uri($"/tracon/api/runs/{runId}", UriKind.Relative), TestContext.Current.CancellationToken);
        var stored = await TraconTestHost.ReadJsonAsync(read);
        var storedRun = stored.TryGetProperty("run", out var nested) ? nested : stored;

        answered.GetProperty("status").GetString().ShouldBe("Canceled");
        answered.GetProperty("eventCount").GetInt32().ShouldBe(storedRun.GetProperty("eventCount").GetInt32(), "the close adds its event to the count");
        answered.GetProperty("eventCount").GetInt32().ShouldBe(1);
        answered.GetProperty("completedAt").GetDateTimeOffset().ShouldBe(storedRun.GetProperty("completedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task A_caller_that_goes_away_after_the_run_is_closed_does_not_leave_the_audit_entry_unwritten()
    {
        using var caller = new CancellationTokenSource();
        var armed = false;

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.AddAgent(TestData.Definition());
                builder.UseScheduling(static options => options.RunWorker = false);
                builder.Services.RunBefore<IAuditLog>(
                    nameof(IAuditLog.WriteAsync),
                    () =>
                    {
                        if (armed)
                        {
                            // The run is closed by now: the caller's token goes at the instant the entry is about to be written.
                            caller.Cancel();
                        }

                        return Task.CompletedTask;
                    },
                    times: int.MaxValue);
            });

        var runId = await QueueAsync(host);

        armed = true;

        await using var scope = host.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IRunCancellationService>().CancelAsync(runId, "the user went away", caller.Token);

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        caller.IsCancellationRequested.ShouldBeTrue("the hook ran before the audit entry was written");
        (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);
        (await AuditAsync(host, runId)).ShouldHaveSingleItem().After.ShouldNotBeNull().ShouldContain("the user went away");
    }

    [Fact]
    public async Task A_run_this_process_holds_is_requested_and_its_own_recorder_closes_it_once()
    {
        var sink = new RecordingRunEventSink();
        var hanging = new HangingModelProvider("hanging", respectsCancellation: true);
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .AddModelProvider(hanging)
                .AddAgent(TestData.Definition() with { Model = new ModelBinding { Provider = hanging.Name, Model = "hanging-1" } })
                .UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(100)),
            configureServices: services => services.AddSingleton<IRunEventSink>(sink));

        var runId = await QueueAsync(host);

        await hanging.Started.WaitAsync(TimeSpan.FromSeconds(30));

        var result = await CancelAsync(host, runId);

        result.Outcome.ShouldBe(RunCancellationOutcome.Requested);

        await host.WaitForRunStatusAsync(runId, nameof(RunStatus.Canceled));

        // The recorder that ran the run closed it, and the service did not write a second end beside it.
        sink.ClosingOf(runId).ShouldHaveSingleItem();
        (await host.Services.GetRequiredService<IRunStore>().ReadEventsAsync(runId, 0).ToListAsync())
            .Count(static runEvent => runEvent.Type is RunEventType.RunFailed or RunEventType.RunCompleted)
            .ShouldBe(1);
    }

    [Fact]
    public async Task A_running_row_that_nothing_here_holds_is_not_reachable_until_reconciliation_can_read_the_request()
    {
        await using var offHost = await TraconTestHost.StartAsync();
        var offRun = await SeedRunningAsync(offHost);

        (await CancelAsync(offHost, offRun)).Outcome.ShouldBe(RunCancellationOutcome.NotReachable);
        (await offHost.Services.GetRequiredService<IRunStore>().GetRunAsync(offRun)).ShouldNotBeNull().CancelRequestedAt.ShouldBeNull();
        (await AuditAsync(offHost, offRun)).ShouldBeEmpty();

        await using var onHost = await TraconTestHost.StartAsync(
            configureServices: static services => services.Configure<RunReconciliationOptions>(static options => options.Enabled = true));
        var onRun = await SeedRunningAsync(onHost);

        var result = await CancelAsync(onHost, onRun);

        result.Outcome.ShouldBe(RunCancellationOutcome.Requested);
        result.Run.ShouldNotBeNull().CancelRequestedAt.ShouldNotBeNull();
        (await onHost.Services.GetRequiredService<IRunStore>().GetRunAsync(onRun)).ShouldNotBeNull().CancelRequestedAt.ShouldNotBeNull();
        (await AuditAsync(onHost, onRun)).ShouldHaveSingleItem().Action.ShouldBe("run.cancel");
    }

    [Fact]
    public async Task A_run_that_is_over_is_already_ended_and_nothing_is_written()
    {
        var sink = new RecordingRunEventSink();
        await using var host = await TraconTestHost.StartAsync(configureServices: services => services.AddSingleton<IRunEventSink>(sink));
        var runId = await SeedRunningAsync(host);

        await host.Services.GetRequiredService<IRunStore>().CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            TenantId = "default",
        });

        var result = await CancelAsync(host, runId);

        result.Outcome.ShouldBe(RunCancellationOutcome.AlreadyEnded);
        result.Run.ShouldNotBeNull().Status.ShouldBe(RunStatus.Completed);
        sink.Of(runId).ShouldBeEmpty();
        (await AuditAsync(host, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_run_that_does_not_exist_or_belongs_to_another_tenant_is_not_found_alike()
    {
        await using var host = await TraconTestHost.StartAsync(
            static builder => builder.UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
            }));

        var runId = TraconId.NewId();

        await host.Services.GetRequiredService<IRunStore>().StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "test-agent",
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = "tenant-a",
        });

        using (AmbientTenantScope.Begin("tenant-b"))
        {
            var foreign = await CancelAsync(host, runId);
            var missing = await CancelAsync(host, TraconId.NewId());

            foreign.Outcome.ShouldBe(RunCancellationOutcome.NotFound);
            foreign.Run.ShouldBeNull();
            missing.Outcome.ShouldBe(RunCancellationOutcome.NotFound);
            missing.Run.ShouldBeNull();
        }

        // The run of the other tenant was not touched.
        using (AmbientTenantScope.Begin("tenant-a"))
        {
            (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Running);
        }
    }

    [Fact]
    public async Task An_empty_identifier_and_a_reason_over_the_limit_are_refused_before_anything_is_read()
    {
        await using var host = await TraconTestHost.StartAsync();

        await Should.ThrowAsync<ArgumentException>(() => CancelAsync(host, Guid.Empty));
        await Should.ThrowAsync<ArgumentException>(() => CancelAsync(host, TraconId.NewId(), new string('x', 257)));

        // 256 characters are the longest reason; a run that is not there answers as one that is not found.
        (await CancelAsync(host, TraconId.NewId(), new string('x', 256))).Outcome.ShouldBe(RunCancellationOutcome.NotFound);
    }

    internal static async Task<RunCancellationResult> CancelAsync(TraconTestHost host, Guid runId, string? reason = null)
    {
        await using var scope = host.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<IRunCancellationService>().CancelAsync(runId, reason);
    }

    internal static async Task<IReadOnlyList<AuditEntry>> AuditAsync(TraconTestHost host, Guid runId)
        => await host.Services.GetRequiredService<IAuditLog>().QueryAsync(new AuditQuery { Entity = $"run:{runId}" });

    private static async Task<Guid> QueueAsync(TraconTestHost host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, RunUri) { Content = JsonContent.Create(new AgentRunRequest { Message = "hello" }) };
        request.Headers.Add("Prefer", "respond-async");

        using var accepted = await host.Client.SendAsync(request);

        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        return (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
    }

    private static async Task<Guid> SeedRunningAsync(TraconTestHost host)
    {
        var runId = TraconId.NewId();

        await host.Services.GetRequiredService<IRunStore>().StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "test-agent",
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = "default",
        });

        return runId;
    }
}
