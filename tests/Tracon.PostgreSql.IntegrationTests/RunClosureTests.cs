using Microsoft.Extensions.Logging.Abstractions;
using Tracon.PostgreSql.IntegrationTests.Infrastructure;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>
/// A run closed from outside its runner on PostgreSQL: the closing event is stored once under the number the database holds,
/// and the sinks are handed that very event.
/// </summary>
/// <remarks>
/// The in-memory cases prove the closer's rules; these two prove what only the database can: that the number it reads is the
/// one its own statement used, for a row the closer closes and for an orphan the database closes by itself.
/// </remarks>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class RunClosureTests(PostgresSchemaFixture schema) : IClassFixture<PostgresSchemaFixture>
{
    private const string Tenant = "tenant-a";

    [Fact]
    public async Task A_queued_row_closed_from_outside_is_told_to_the_sink_with_the_event_the_database_holds()
    {
        await schema.ResetAsync();

        var runs = schema.Context.Runs;
        var sink = new CapturingSink();
        var closure = NewClosure(runs, sink);
        var runId = TraconId.NewId();

        await runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = "agent", Status = RunStatus.Queued, StartedAt = DateTimeOffset.UtcNow, TenantId = Tenant });

        await closure.CloseAsync(
            new RunClosureRequest { RunId = runId, TenantId = Tenant, Status = RunStatus.Canceled },
            CancellationToken.None);

        var run = (await runs.GetRunAsync(runId)).ShouldNotBeNull();
        var stored = await runs.ReadEventsAsync(runId, 0).ToListAsync();

        run.Status.ShouldBe(RunStatus.Canceled);
        run.EventCount.ShouldBe(1);

        var closing = stored.ShouldHaveSingleItem();

        closing.Type.ShouldBe(RunEventType.RunFailed);
        closing.Sequence.ShouldBe(0);
        sink.Events.ShouldHaveSingleItem().Sequence.ShouldBe(closing.Sequence);
    }

    [Fact]
    public async Task An_orphan_the_database_closed_is_announced_with_the_sequence_of_the_event_the_database_wrote()
    {
        await schema.ResetAsync();

        var runs = schema.Context.Runs;
        var sink = new CapturingSink();
        var closure = NewClosure(runs, sink);
        var runId = TraconId.NewId();
        var startedAt = DateTimeOffset.UtcNow.AddHours(-1);

        await runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = "agent", StartedAt = startedAt, TenantId = Tenant });
        await runs.AppendEventAsync(new RunEvent { RunId = runId, Sequence = 0, Type = RunEventType.RunStarted, Timestamp = startedAt, TenantId = Tenant });
        await runs.AppendEventAsync(new RunEvent { RunId = runId, Sequence = 1, Type = RunEventType.MessageCompleted, Timestamp = startedAt, TenantId = Tenant });

        // The process that ran it is gone: no heartbeat, and it started long ago.
        await schema.Context.ExecuteAsync(
            $"UPDATE {schema.Context.SchemaName}.runs SET heartbeat_at = NULL, started_at = now() - interval '1 hour' WHERE id = '{runId}';");

        var claimed = (await runs.ClaimOrphanedRunsAsync(TimeSpan.FromMinutes(5), max: 10)).ShouldHaveSingleItem();

        claimed.Id.ShouldBe(runId);

        await closure.AnnounceClosedAsync(claimed, CancellationToken.None);

        var stored = await runs.ReadEventsAsync(runId, 0).ToListAsync();

        stored.Select(static runEvent => runEvent.Type).ShouldBe([RunEventType.RunStarted, RunEventType.MessageCompleted, RunEventType.RunFailed]);

        var told = sink.Events.ShouldHaveSingleItem();

        told.Type.ShouldBe(RunEventType.RunFailed);
        told.Sequence.ShouldBe(stored[^1].Sequence);
        told.Text.ShouldBe(stored[^1].Text);
        told.TenantId.ShouldBe(Tenant);
    }

    private static RunClosure NewClosure(IRunStore runs, IRunEventSink sink)
        => new(runs, [sink], new TraconRunRecordingOptions(), TimeProvider.System, NullLogger.Instance, metrics: null);

    private sealed class CapturingSink : IRunEventSink
    {
        private readonly List<RunEvent> _events = [];

        public IReadOnlyList<RunEvent> Events
        {
            get
            {
                lock (_events)
                {
                    return [.. _events];
                }
            }
        }

        public ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
        {
            lock (_events)
            {
                _events.Add(runEvent);
            }

            return ValueTask.CompletedTask;
        }
    }
}
