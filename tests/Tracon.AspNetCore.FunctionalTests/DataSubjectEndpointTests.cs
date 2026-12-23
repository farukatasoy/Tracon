using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>Tests for the data subject export/erasure endpoints.</summary>
public sealed class DataSubjectEndpointTests
{
    private static readonly Uri ExportUri = new("/tracon/api/data-subjects/subject-1/export", UriKind.Relative);
    private static readonly Uri EraseUri = new("/tracon/api/data-subjects/subject-1", UriKind.Relative);

    [Fact]
    public async Task Export_returns_409_when_no_resolver_is_registered()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.GetAsync(ExportUri);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Erase_returns_409_when_no_resolver_is_registered()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.DeleteAsync(EraseUri);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_server_that_stores_nothing_refuses_the_export_and_the_erasure()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureServices: static services => services.AddSingleton<IDataSubjectResolver>(new EmptyDataSubjectResolver()));

        foreach (var (method, uri) in new[]
                 {
                     (HttpMethod.Get, ExportUri),
                     (HttpMethod.Delete, EraseUri),
                     (HttpMethod.Delete, new Uri("/tracon/api/data-subjects/subject-1?dryRun=false", UriKind.Relative)),
                 })
        {
            using var request = new HttpRequestMessage(method, uri);
            using var response = await host.Client.SendAsync(request);

            response.StatusCode.ShouldBe(HttpStatusCode.Conflict, $"{method} {uri}");
            (await TraconTestHost.ReadJsonAsync(response)).GetProperty("title").GetString().ShouldBe("No data subject storage");
        }
    }

    [Fact]
    public async Task Unknown_subjectId_resolves_to_an_empty_scope_and_erases_nothing()
    {
        // A resolver that has never heard of this subject returns an EMPTY
        // scope (not null, not an error) — the endpoint must still respond
        // 200 with an empty/zeroed result, not throw or leak another subject's rows.
        var store = new RecordingDataSubjectStore();

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services =>
            {
                services.AddSingleton<IDataSubjectResolver>(new EmptyDataSubjectResolver());
                services.AddSingleton<IDataSubjectStore>(store);
            });

        using var response = await host.Client.DeleteAsync(
            new Uri("/tracon/api/data-subjects/unknown-subject?dryRun=false", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var body = await TraconTestHost.ReadJsonAsync(response);
        body.GetProperty("rowsByTarget").EnumerateObject().ShouldBeEmpty();
    }

    [Fact]
    public async Task Erase_without_dryRun_previews_and_deletes_nothing()
    {
        var store = new RecordingDataSubjectStore();

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => RegisterFakes(services, store));

        using var response = await host.Client.DeleteAsync(EraseUri);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        store.PreviewCalls.ShouldBe(1);
        store.EraseCalls.ShouldBe(0);

        var body = await TraconTestHost.ReadJsonAsync(response);
        body.GetProperty("dryRun").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task The_answer_and_the_audit_entry_carry_a_count_of_zero_when_every_conversation_was_looked_up()
    {
        // The count is required in the answer: a missing value would read as 0 ("everything was looked up") and be wrong.
        var store = new RecordingDataSubjectStore();

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => RegisterFakes(services, store));

        using var preview = await host.Client.DeleteAsync(EraseUri);
        using var erase = await host.Client.DeleteAsync(
            new Uri("/tracon/api/data-subjects/subject-1?dryRun=false", UriKind.Relative));

        (await TraconTestHost.ReadJsonAsync(preview)).GetProperty("unresolvedConversations").GetInt32().ShouldBe(0);
        (await TraconTestHost.ReadJsonAsync(erase)).GetProperty("unresolvedConversations").GetInt32().ShouldBe(0);

        using var audit = await host.Client.GetAsync(
            new Uri("/tracon/api/audit?entity=data-subject:subject-1", UriKind.Relative));
        var entry = (await TraconTestHost.ReadJsonAsync(audit)).EnumerateArray().ShouldHaveSingleItem();

        entry.GetProperty("after").GetString().ShouldBe(
            """{"subjectId":"subject-1","rowsByTarget":{},"unresolvedConversations":0}""");
    }

    [Fact]
    public async Task The_export_writes_the_unresolved_header_even_when_the_subject_has_no_session()
    {
        var store = new RecordingDataSubjectStore();

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services =>
            {
                services.AddSingleton<IDataSubjectResolver>(new EmptyDataSubjectResolver());
                services.AddSingleton<IDataSubjectStore>(store);
            });

        using var response = await host.Client.GetAsync(ExportUri);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.GetValues("X-Tracon-Unresolved-Conversations").ShouldBe(["0"]);
        (await response.Content.ReadAsStringAsync()).ShouldBe("{}", "the document is the store's, untouched");
    }

    [Fact]
    public async Task Erase_with_dryRun_false_actually_erases()
    {
        var store = new RecordingDataSubjectStore();

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => RegisterFakes(services, store));

        using var response = await host.Client.DeleteAsync(
            new Uri("/tracon/api/data-subjects/subject-1?dryRun=false", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        store.PreviewCalls.ShouldBe(0);
        store.EraseCalls.ShouldBe(1);

        var body = await TraconTestHost.ReadJsonAsync(response);
        body.GetProperty("dryRun").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Erase_with_dryRun_false_completes_on_sqlite_and_writes_the_audit_entry()
    {
        // On SQLite the audit write reached the erasure's single write lock
        // from a second connection, so the request did not return within 200 seconds.
        using var database = new TempSqliteDatabase("data-subject-erase");

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .UseSqlite(options => options.ConnectionString = database.ConnectionString),
            configureServices: static services =>
                services.AddSingleton<IDataSubjectResolver>(new FixedDataSubjectResolver()));
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        bound.CancelAfter(TimeSpan.FromSeconds(25)); // cancel: bound

        using var response = await host.Client.DeleteAsync(
            new Uri("/tracon/api/data-subjects/subject-1?dryRun=false", UriKind.Relative),
            bound.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(bound.Token));
        var audit = await host.Services.GetRequiredService<IAuditLog>()
            .QueryAsync(new AuditQuery { TenantId = "default" }, bound.Token);
        audit.ShouldContain(entry => entry.Action == "data_subject.erase");
    }

    // A run of the subject that is still running writes its session and its
    // checkpoints back after the erasure commits. The erasure is refused while one
    // runs, the preview names them, and 'force=true' erases anyway: a row a crashed
    // process left 'Running' must not lock a subject's erasure forever.

    [Theory]
    [InlineData(RunStatus.Running)]
    [InlineData(RunStatus.Queued)]
    public async Task Erase_is_refused_with_409_while_a_run_of_the_subject_is_in_progress(RunStatus status)
    {
        var store = new RecordingDataSubjectStore();

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => RegisterFakes(services, store));

        var runId = await SeedRunAsync(host, status);

        using var response = await host.Client.DeleteAsync(
            new Uri("/tracon/api/data-subjects/subject-1?dryRun=false", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).ShouldContain(runId.ToString());
        store.EraseCalls.ShouldBe(0);
    }

    [Fact]
    public async Task The_preview_names_the_runs_in_progress()
    {
        var store = new RecordingDataSubjectStore();

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => RegisterFakes(services, store));

        var runId = await SeedRunAsync(host, RunStatus.Running);

        using var response = await host.Client.DeleteAsync(EraseUri);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await TraconTestHost.ReadJsonAsync(response)).GetProperty("activeRunIds").EnumerateArray()
            .ShouldHaveSingleItem().GetGuid().ShouldBe(runId);
    }

    [Fact]
    public async Task Force_erases_even_while_a_run_of_the_subject_is_in_progress()
    {
        var store = new RecordingDataSubjectStore();

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => RegisterFakes(services, store));

        await SeedRunAsync(host, RunStatus.Running);

        using var response = await host.Client.DeleteAsync(
            new Uri("/tracon/api/data-subjects/subject-1?dryRun=false&force=true", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        store.EraseCalls.ShouldBe(1);
    }

    [Fact]
    public async Task A_finished_run_of_the_subject_does_not_block_the_erasure()
    {
        var store = new RecordingDataSubjectStore();

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => RegisterFakes(services, store));

        await SeedRunAsync(host, RunStatus.Completed);

        using var response = await host.Client.DeleteAsync(
            new Uri("/tracon/api/data-subjects/subject-1?dryRun=false", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        store.EraseCalls.ShouldBe(1);
    }

    /// <summary>
    /// A resolver that names only a workflow run of the subject still reaches what the run's agent steps kept under its
    /// session: the run is the anchor of the session's copies, and erasing the run's rows without them would leave copies
    /// nothing can find any more.
    /// </summary>
    [Fact]
    public async Task A_named_workflow_run_takes_its_sessions_copies_with_it()
    {
        var resolver = new WorkflowRunResolver();
        using var database = new TempSqliteDatabase("data-subject-workflow");
        await using var host = await TraconTestHost.StartAsync(
            builder => builder.UseSqlite(database.ConnectionString),
            configureServices: services => services.AddSingleton<IDataSubjectResolver>(resolver));
        var tenant = host.Services.GetRequiredService<ITenantContext>().TenantId;

        resolver.RunId = await WorkflowSessionSeed.RunAsync(host, "wf-subject", userId: "subject-1");
        await WorkflowSessionSeed.RunAsync(host, "wf-other", userId: "subject-2");
        await WriteFileAsync(host, tenant, "wf-subject");
        await WriteFileAsync(host, tenant, "wf-other");

        using (var preview = await host.Client.DeleteAsync(EraseUri))
        {
            preview.StatusCode.ShouldBe(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
            (await TraconTestHost.ReadJsonAsync(preview)).GetProperty("rowsByTarget").GetProperty("session_workspace").GetInt32()
                .ShouldBe(1);
        }

        using (var erased = await host.Client.DeleteAsync(new Uri("/tracon/api/data-subjects/subject-1?dryRun=false", UriKind.Relative)))
        {
            erased.StatusCode.ShouldBe(HttpStatusCode.OK, await erased.Content.ReadAsStringAsync());
        }

        (await ReadFileAsync(host, tenant, "wf-subject")).ShouldBeNull();
        (await ReadFileAsync(host, tenant, "wf-other")).ShouldNotBeNull("a workflow session the resolver did not name keeps its files");
    }

#pragma warning disable MAAI001 // AgentFileStore is marked "evaluation purposes only".
    private static async Task WriteFileAsync(TraconTestHost host, string tenant, string session)
    {
        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = "drafter" });

        try
        {
            await host.Services.GetRequiredService<Microsoft.Agents.AI.AgentFileStore>()
                .WriteAsync(SessionWorkspacePaths.AgentRoot(tenant, session, "drafter") + "/notes.md", "kept");
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }
    }

    private static async Task<string?> ReadFileAsync(TraconTestHost host, string tenant, string session)
        => await AgentFileTreeResolver.Resolve(host.Services.GetRequiredService<Microsoft.Agents.AI.AgentFileStore>())
            .ReadFileAsync(tenant, SessionWorkspacePaths.AgentRoot(tenant, session, "drafter") + "/notes.md", CancellationToken.None);
#pragma warning restore MAAI001

    /// <summary>A run in the session the fixed resolver names.</summary>
    private static async Task<Guid> SeedRunAsync(TraconTestHost host, RunStatus status)
    {
        var runId = TraconId.NewId();

        await host.Services.GetRequiredService<IRunStore>().StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "support",
            Status = status,
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = host.Services.GetRequiredService<ITenantContext>().TenantId,
            SessionId = "s1",
        });

        return runId;
    }

    [Fact]
    public async Task Erase_writes_an_audit_entry_carrying_the_subject_id()
    {
        var store = new RecordingDataSubjectStore();

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => RegisterFakes(services, store));

        using var erase = await host.Client.DeleteAsync(
            new Uri("/tracon/api/data-subjects/subject-1?dryRun=false", UriKind.Relative));
        erase.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var audit = await host.Client.GetAsync(
            new Uri("/tracon/api/audit?entity=data-subject:subject-1", UriKind.Relative));
        var entries = await TraconTestHost.ReadJsonAsync(audit);

        entries.GetArrayLength().ShouldBe(1);
        entries[0].GetProperty("action").GetString().ShouldBe("data_subject.erase");
    }

    [Fact]
    public async Task Erase_fails_loudly_when_the_audit_write_fails()
    {
        // The store's beforeCommitAsync callback (which writes the audit
        // entry) is invoked from INSIDE EraseAsync; when IAuditLog itself is
        // unreachable, the erasure must not silently succeed. The in-process
        // test host has no exception-handler middleware, so the unhandled
        // exception surfaces by propagating out of SendAsync rather than as a
        // 500 response — the same way it would surface to a caller of
        // IDataSubjectStore.EraseAsync directly.
        var store = new RecordingDataSubjectStore();

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services =>
            {
                RegisterFakes(services, store);
                services.AddSingleton<IAuditLog>(new ThrowingAuditLog());
            });

        // The refusal is the shared fail-closed policy's, so it names the refused
        // operation and keeps the store's own failure as the inner exception. Before
        // this one site leaked the store's raw exception instead — the five
        // other fail-closed operations already wrapped it.
        var refusal = await Should.ThrowAsync<TraconException>(async () =>
            await host.Client.DeleteAsync(
                new Uri("/tracon/api/data-subjects/subject-1?dryRun=false", UriKind.Relative)));

        refusal.Message.ShouldBe(
            "The erasure of data subject 'subject-1' was not applied because it could not "
            + "be written to the audit trail.");
        refusal.InnerException.ShouldBeOfType<InvalidOperationException>();

        // The callback ran from inside EraseAsync, so the deletes were rolled back
        // rather than committed: the refusal reached the store, not just the caller.
        store.EraseCalls.ShouldBe(1);
        store.CommittedCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Missing_scope_gets_403()
    {
        await using var host = await TraconTestHost.StartAsync();

        var created = await ApiKeyEndpointTests.CreateKeyAsync(host, "reader", "AgentsRead");

        using var request = new HttpRequestMessage(HttpMethod.Delete, EraseUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.PlaintextKey);

        using var response = await host.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    private static void RegisterFakes(IServiceCollection services, RecordingDataSubjectStore store)
    {
        services.AddSingleton<IDataSubjectResolver>(new FixedDataSubjectResolver());
        services.AddSingleton<IDataSubjectStore>(store);
    }

    private sealed class FixedDataSubjectResolver : IDataSubjectResolver
    {
        public ValueTask<DataSubjectScope> ResolveAsync(
            string subjectId,
            string tenantId,
            CancellationToken cancellationToken = default)
            => new(new DataSubjectScope { SessionIds = ["s1"], RunIds = [], ConversationIds = [] });
    }

    /// <summary>Names one workflow run of the subject and no session.</summary>
    private sealed class WorkflowRunResolver : IDataSubjectResolver
    {
        public Guid RunId { get; set; }

        public ValueTask<DataSubjectScope> ResolveAsync(
            string subjectId,
            string tenantId,
            CancellationToken cancellationToken = default)
            => new(new DataSubjectScope { SessionIds = [], RunIds = [RunId], ConversationIds = [] });
    }

    private sealed class EmptyDataSubjectResolver : IDataSubjectResolver
    {
        public ValueTask<DataSubjectScope> ResolveAsync(
            string subjectId,
            string tenantId,
            CancellationToken cancellationToken = default)
            => new(new DataSubjectScope { SessionIds = [], RunIds = [], ConversationIds = [] });
    }

    private sealed class RecordingDataSubjectStore : IDataSubjectStore
    {
        private static readonly IReadOnlyDictionary<string, int> Empty =
            new Dictionary<string, int>(StringComparer.Ordinal);

        public int PreviewCalls { get; private set; }

        public int EraseCalls { get; private set; }

        public ValueTask<IReadOnlyDictionary<string, int>> PreviewAsync(
            string tenantId,
            DataSubjectScope scope,
            CancellationToken cancellationToken = default)
        {
            PreviewCalls++;

            return new ValueTask<IReadOnlyDictionary<string, int>>(Empty);
        }

        public ValueTask<DataSubjectExport> ExportAsync(
            string tenantId,
            DataSubjectScope scope,
            CancellationToken cancellationToken = default)
            => new(new DataSubjectExport { Json = "{}" });

        /// <summary>The number of erasures that got past beforeCommitAsync to their commit.</summary>
        public int CommittedCalls { get; private set; }

        public async ValueTask<IReadOnlyDictionary<string, int>> EraseAsync(
            string tenantId,
            DataSubjectScope scope,
            Func<IReadOnlyDictionary<string, int>, CancellationToken, ValueTask> beforeCommitAsync,
            CancellationToken cancellationToken = default)
        {
            EraseCalls++;

            // Stands in for the real store's transaction: a throwing callback rolls
            // the deletes back, so nothing past this line runs.
            await beforeCommitAsync(Empty, cancellationToken).ConfigureAwait(false);

            CommittedCalls++;

            return Empty;
        }
    }

    private sealed class ThrowingAuditLog : IAuditLog
    {
        public ValueTask WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("audit store is unreachable");

        public ValueTask<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => new(Array.Empty<AuditEntry>());

        public ValueTask<AuditChainVerification> VerifyChainAsync(AuditChainQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("not exercised by this test");
    }
}
