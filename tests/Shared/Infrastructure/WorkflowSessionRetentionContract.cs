using System.Globalization;
using System.Text.Json;

namespace Tracon.Tests.Common;

/// <summary>
/// The <c>workflow_session_content</c> retention target, written once for every SQL provider: it erases what a workflow's agent
/// steps kept under the workflow's session once every root workflow run of the session ended before the cutoff, marks the runs,
/// and deletes no row.
/// </summary>
/// <remarks>
/// <para>
/// The eraser is a recording fake: what is under test is WHICH sessions of WHICH tenant the store hands it, and what the mark
/// does after it. The real erasers have their own tests.
/// </para>
/// <para>
/// The race scenario writes a run from inside the eraser, through the same database. On SQLite that write would wait for
/// itself if the store held a write lock while the erasers ran.
/// </para>
/// </remarks>
public abstract class WorkflowSessionRetentionContract
{
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";

    private static readonly DateTimeOffset Past = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cutoff = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Opens the store context of one migrated, empty schema.</summary>
    /// <returns>The context.</returns>
    internal abstract ValueTask<SqlStoreContext> OpenAsync();

    /// <summary>An expired workflow session loses its copies; its runs stay, marked.</summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task Expired_workflow_session_loses_its_copies_and_its_runs_stay()
    {
        var rig = await OpenRigAsync();
        await rig.SeedRunAsync(TenantA, "wf-1", RunStatus.Completed);
        await rig.SeedRunAsync(TenantA, "wf-1", RunStatus.Failed);

        (await rig.Retention.CountOlderThanAsync(Target, tenantId: null, Cutoff)).ShouldBe(1);
        (await rig.Retention.DeleteBatchAsync(Target, tenantId: null, Cutoff, batchSize: 10)).ShouldBe(1);

        rig.Eraser.Erased.ShouldBe([(TenantA, "wf-1")]);
        (await rig.RunCountAsync("wf-1")).ShouldBe(2, "the runs are the run history; the target deletes no row");
        (await rig.MarkedCountAsync("wf-1")).ShouldBe(2);
    }

    /// <summary>The executor asks for batches until one is empty: a marked session is not found again.</summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task A_second_round_finds_nothing()
    {
        var rig = await OpenRigAsync();
        await rig.SeedRunAsync(TenantA, "wf-1", RunStatus.Completed);

        (await rig.Retention.DeleteBatchAsync(Target, tenantId: null, Cutoff, batchSize: 10)).ShouldBe(1);

        (await rig.Retention.CountOlderThanAsync(Target, tenantId: null, Cutoff)).ShouldBe(0);
        (await rig.Retention.DeleteBatchAsync(Target, tenantId: null, Cutoff, batchSize: 10)).ShouldBe(0);
        rig.Eraser.Erased.Count.ShouldBe(1);
    }

    /// <summary>A session one of whose runs ended after the cutoff is not due, and none of its runs is marked.</summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task A_run_that_ended_after_the_cutoff_is_not_marked()
    {
        var rig = await OpenRigAsync();
        await rig.SeedRunAsync(TenantA, "wf-1", RunStatus.Completed);
        await rig.SeedRunAsync(TenantA, "wf-1", RunStatus.Completed, completedAt: Cutoff.AddDays(1));

        (await rig.Retention.CountOlderThanAsync(Target, tenantId: null, Cutoff)).ShouldBe(0);
        (await rig.Retention.DeleteBatchAsync(Target, tenantId: null, Cutoff, batchSize: 10)).ShouldBe(0);

        rig.Eraser.Erased.ShouldBeEmpty();
        (await rig.MarkedCountAsync("wf-1")).ShouldBe(0);
    }

    /// <summary>
    /// A run that starts while the copies are erased is not marked; when it ends, the session is due again and what that run
    /// kept goes too.
    /// </summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task A_new_run_makes_the_session_eligible_again()
    {
        var rig = await OpenRigAsync();
        await rig.SeedRunAsync(TenantA, "wf-1", RunStatus.Completed);
        Guid? started = null;
        rig.Eraser.OnEraseAsync = async (tenant, sessions) =>
            started ??= await rig.SeedRunAsync(tenant, sessions[0], RunStatus.Running);

        (await rig.Retention.DeleteBatchAsync(Target, tenantId: null, Cutoff, batchSize: 10)).ShouldBe(1);

        started.ShouldNotBeNull();
        (await rig.MarkedCountAsync("wf-1")).ShouldBe(1, "the run that started during the erase is checked again and not marked");
        (await rig.Retention.CountOlderThanAsync(Target, tenantId: null, Cutoff)).ShouldBe(0, "a run still going holds the session");

        await rig.CompleteAsync(TenantA, started.Value, RunStatus.Completed, Past.AddDays(2));

        (await rig.Retention.CountOlderThanAsync(Target, tenantId: null, Cutoff)).ShouldBe(1);
        (await rig.Retention.DeleteBatchAsync(Target, tenantId: null, Cutoff, batchSize: 10)).ShouldBe(1);
        rig.Eraser.Erased.ShouldBe([(TenantA, "wf-1"), (TenantA, "wf-1")]);
        (await rig.MarkedCountAsync("wf-1")).ShouldBe(2);
    }

    /// <summary>A failing eraser leaves the runs unmarked, so the next round finds the session again.</summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task A_failing_eraser_leaves_no_mark()
    {
        var rig = await OpenRigAsync();
        await rig.SeedRunAsync(TenantA, "wf-1", RunStatus.Completed);
        rig.Eraser.FailWith = new InvalidOperationException("The vector store is down.");

        await Should.ThrowAsync<InvalidOperationException>(
            async () => await rig.Retention.DeleteBatchAsync(Target, tenantId: null, Cutoff, batchSize: 10));

        (await rig.MarkedCountAsync("wf-1")).ShouldBe(0);

        rig.Eraser.FailWith = null;

        (await rig.Retention.DeleteBatchAsync(Target, tenantId: null, Cutoff, batchSize: 10)).ShouldBe(1);
        (await rig.MarkedCountAsync("wf-1")).ShouldBe(1);
    }

    /// <summary>An id a session record carries belongs to the sessions target, whatever workflow runs carry it too.</summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task A_session_with_a_record_is_left_to_the_sessions_target()
    {
        var rig = await OpenRigAsync();
        await rig.SeedRunAsync(TenantA, "shared", RunStatus.Completed);
        await rig.SeedSessionRecordAsync(TenantA, "shared");

        (await rig.Retention.CountOlderThanAsync(Target, tenantId: null, Cutoff)).ShouldBe(0);
        (await rig.Retention.DeleteBatchAsync(Target, tenantId: null, Cutoff, batchSize: 10)).ShouldBe(0);
        rig.Eraser.Erased.ShouldBeEmpty();
    }

    /// <summary>The same session id in two tenants is two sessions, and a run for one tenant leaves the other alone.</summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task A_run_for_one_tenant_never_touches_another_tenant_with_the_same_id()
    {
        var rig = await OpenRigAsync();
        await rig.SeedRunAsync(TenantA, "wf-1", RunStatus.Completed);
        await rig.SeedRunAsync(TenantB, "wf-1", RunStatus.Completed);

        (await rig.Retention.DeleteBatchAsync(Target, TenantA, Cutoff, batchSize: 10)).ShouldBe(1);

        rig.Eraser.Erased.ShouldBe([(TenantA, "wf-1")]);
        (await rig.MarkedCountAsync("wf-1", TenantB)).ShouldBe(0);

        // Every tenant: each tenant's sessions are erased under that tenant.
        (await rig.Retention.DeleteBatchAsync(Target, tenantId: null, Cutoff, batchSize: 10)).ShouldBe(1);
        rig.Eraser.Erased.ShouldBe([(TenantA, "wf-1"), (TenantB, "wf-1")]);
    }

    /// <summary>
    /// A run still going holds its session. 🚨 A run waiting for input has a completion time, so the target reads the status.
    /// </summary>
    /// <param name="status">The status of the run still going.</param>
    /// <returns>A task that completes when the checks are done.</returns>
    [Theory]
    [InlineData(RunStatus.AwaitingInput)]
    [InlineData(RunStatus.Running)]
    public async Task A_run_still_going_holds_its_session(RunStatus status)
    {
        var rig = await OpenRigAsync();
        await rig.SeedRunAsync(TenantA, "wf-1", RunStatus.Completed);
        await rig.SeedRunAsync(TenantA, "wf-1", status);

        (await rig.Retention.CountOlderThanAsync(Target, tenantId: null, Cutoff)).ShouldBe(0);
        (await rig.Retention.DeleteBatchAsync(Target, tenantId: null, Cutoff, batchSize: 10)).ShouldBe(0);
        rig.Eraser.Erased.ShouldBeEmpty();
    }

    /// <summary>The target deletes no row, so it has nothing to archive and no row count to limit.</summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task The_target_refuses_archive_and_a_row_limit()
    {
        var rig = await OpenRigAsync();
        await rig.SeedRunAsync(TenantA, "wf-1", RunStatus.Completed);

        await Should.ThrowAsync<NotSupportedException>(async () => await rig.Retention.ArchiveBatchAsync(
            Target, tenantId: null, Cutoff, batchSize: 10, static (_, _) => ValueTask.CompletedTask));
        await Should.ThrowAsync<NotSupportedException>(
            async () => await rig.Retention.FindRowLimitCutoffAsync(Target, tenantId: null, maxRows: 1));

        rig.Eraser.Erased.ShouldBeEmpty();
        (await rig.MarkedCountAsync("wf-1")).ShouldBe(0);
    }

    private static string Target => RetentionTargets.WorkflowSessionContent;

    private async Task<Rig> OpenRigAsync() => new(await OpenAsync());

    private sealed class Rig
    {
        private readonly SqlStoreContext _context;
        private readonly SwitchableTenantContext _tenants = new();

        public Rig(SqlStoreContext context)
        {
            _context = context;
            Runs = new SqlRunStore(context, _tenants);
            Sessions = new SqlSessionStore(context, _tenants);
            Eraser = new RecordingEraser();
            Retention = new SqlRetentionStore(context, contentErasers: [Eraser]);
        }

        public SqlRunStore Runs { get; }

        public SqlSessionStore Sessions { get; }

        public RecordingEraser Eraser { get; }

        public SqlRetentionStore Retention { get; }

        public async Task<Guid> SeedRunAsync(string tenant, string session, RunStatus status, DateTimeOffset? completedAt = null)
        {
            var runId = Guid.NewGuid();
            var live = status is RunStatus.Running or RunStatus.Queued or RunStatus.AwaitingApproval;
            _tenants.TenantId = tenant;

            await Runs.StartRunAsync(new RunStartInfo
            {
                RunId = runId,
                AgentName = "seeded-flow",
                Kind = RunKind.Workflow,
                WorkflowName = "seeded-flow",
                StartedAt = Past,
                Status = live ? status : RunStatus.Running,
                TenantId = tenant,
                SessionId = session,
            });

            if (!live)
            {
                await CompleteAsync(tenant, runId, status, completedAt ?? Past.AddSeconds(1));
            }

            return runId;
        }

        public async Task CompleteAsync(string tenant, Guid runId, RunStatus status, DateTimeOffset completedAt)
        {
            _tenants.TenantId = tenant;

            (await Runs.CompleteRunAsync(new RunCompletion { RunId = runId, Status = status, CompletedAt = completedAt }))
                .ShouldBeTrue();
        }

        public async Task SeedSessionRecordAsync(string tenant, string session)
        {
            _tenants.TenantId = tenant;

            await Sessions.SaveAsync(new SessionRecord
            {
                Id = session,
                AgentName = "support",
                State = JsonDocument.Parse("{}").RootElement.Clone(),
                CreatedAt = Past,
                UpdatedAt = Past,
                TenantId = tenant,
            });
        }

        public Task<long> RunCountAsync(string session, string tenant = TenantA)
            => ScalarAsync($"SELECT COUNT(*) FROM {_context.Dialect.QualifyTable("runs")} WHERE session_id = '{session}' AND tenant_id = '{tenant}'");

        public Task<long> MarkedCountAsync(string session, string tenant = TenantA)
            => ScalarAsync(
                $"SELECT COUNT(*) FROM {_context.Dialect.QualifyTable("runs")} " +
                $"WHERE session_id = '{session}' AND tenant_id = '{tenant}' AND content_erased_at IS NOT NULL");

        private async Task<long> ScalarAsync(string sql)
            => await _context.ExecuteStatementAsync(
                sql,
                static _ => { },
                static async (command, token) => Convert.ToInt64(await DbHelpers.ExecuteScalarAsync(command, token), CultureInfo.InvariantCulture),
                TestContext.Current.CancellationToken);
    }

    /// <summary>The tenant the rig writes as; set before each write, as a request would.</summary>
    private sealed class SwitchableTenantContext : ITenantContext
    {
        public string TenantId { get; set; } = TenantA;
    }

    /// <summary>An eraser that records what it was asked to erase and fails on demand.</summary>
    private sealed class RecordingEraser : ISubjectContentEraser
    {
        private readonly Lock _gate = new();
        private readonly List<(string Tenant, string Session)> _erased = [];

        public Exception? FailWith { get; set; }

        public Func<string, IReadOnlyList<string>, Task>? OnEraseAsync { get; set; }

        public List<(string Tenant, string Session)> Erased
        {
            get
            {
                lock (_gate)
                {
                    return [.. _erased];
                }
            }
        }

        public string Target => "recorded_copy";

        public ValueTask<int> CountAsync(string tenantId, IReadOnlyList<string> sessionIds, CancellationToken cancellationToken)
            => ValueTask.FromResult(0);

        public async ValueTask<int> EraseAsync(string tenantId, IReadOnlyList<string> sessionIds, CancellationToken cancellationToken)
        {
            if (FailWith is { } failure)
            {
                throw failure;
            }

            lock (_gate)
            {
                _erased.AddRange(sessionIds.Select(session => (tenantId, session)));
            }

            if (OnEraseAsync is { } onErase)
            {
                await onErase(tenantId, sessionIds);
            }

            return sessionIds.Count;
        }

        public ValueTask WriteExportAsync(
            string tenantId, IReadOnlyList<string> sessionIds, Utf8JsonWriter writer, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }
}
