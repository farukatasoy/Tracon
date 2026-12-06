using System.Globalization;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.Sqlite.IntegrationTests.Infrastructure;

namespace Tracon.Sqlite.IntegrationTests;

/// <summary>
/// The SQL file store reads, measures and deletes the files of one session's directory, by tenant and
/// path and with no agent or run in scope, and a data subject erasure over SQLite takes the workspace with the
/// session.
/// </summary>
/// <remarks>
/// The store answers an erasure of a session, which runs outside any run, and a quota check that must not
/// scan the whole table. The end-to-end tests drive the real eraser over the real store: the erasure holds a
/// write transaction on the one connection SQLite lets write, so an eraser that wrote on another connection
/// would wait for the busy timeout and fail.
/// </remarks>
// MAAI001: AgentFileStore is marked "evaluation purposes only" - the same rationale as the product code.
#pragma warning disable MAAI001
public sealed class SessionWorkspaceFilesTests(SqliteFixture fixture) : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string EmptyJsonState = "'{}'";

    public void Dispose() => TraconRunContext.SetCurrent(null);

    [Fact]
    public async Task The_SQL_store_is_the_file_tree_the_eraser_looks_for()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);

        // The eraser and the quota check take the SQL answer when the store is an IAgentFileTree and walk the store
        // file by file when it is not; walking a SQL store would need an agent, and an erasure has none.
        ((AgentFileStore)context.AgentFiles).ShouldBeAssignableTo<IAgentFileTree>();
    }

    [Fact]
    public async Task The_size_of_a_directory_counts_its_files_and_their_bytes_in_UTF8_whichever_agent_wrote_them()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var tree = context.AgentFiles;
        var root = SessionWorkspacePaths.SessionRoot(Tenant, "session-1");

        await WriteAsync(context, "drafter", root + "/drafter/notes.md", "alpha");
        await WriteAsync(context, "drafter", root + "/drafter/reports/q3.md", "é€");
        await WriteAsync(context, "reviewer", root + "/reviewer/notes.md", "beta");
        await WriteAsync(context, "drafter", SessionWorkspacePaths.SessionRoot(Tenant, "session-2") + "/drafter/notes.md", "another session");

        var usage = await tree.MeasureAsync(Tenant, root, CancellationToken.None);

        usage.Files.ShouldBe(3);
        usage.Bytes.ShouldBe(5 + 5 + 4, "'é€' is 2 + 3 bytes in UTF-8");
        (await tree.MeasureAsync(Tenant, SessionWorkspacePaths.TenantRoot(Tenant), CancellationToken.None)).Files.ShouldBe(4);
    }

    [Fact]
    public async Task Text_outside_ASCII_is_counted_in_UTF8_bytes()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var root = SessionWorkspacePaths.SessionRoot(Tenant, "session-1");

        await WriteAsync(context, "drafter", root + "/drafter/tree.md", "A\u011Fa\u00E7 \U0001F642");
        await WriteAsync(context, "drafter", root + "/drafter/light.md", "\u0131\u015F\u0131k");

        // U+011F and U+00E7 take two bytes each and the emoji four (a surrogate pair): 1 + 2 + 1 + 2 + 1 + 4 = 11.
        // U+0131 and U+015F take two bytes each: 2 + 2 + 2 + 1 = 7.
        (await context.AgentFiles.MeasureAsync(Tenant, root, CancellationToken.None)).ShouldBe(new AgentFileTreeUsage(2, 11 + 7));
    }

    [Fact]
    public async Task A_file_written_again_takes_the_size_of_its_new_content_each_time()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var root = SessionWorkspacePaths.SessionRoot(Tenant, "session-1");
        var path = root + "/drafter/notes.md";

        await WriteAsync(context, "drafter", path, "a");
        (await context.AgentFiles.MeasureAsync(Tenant, root, CancellationToken.None)).Bytes.ShouldBe(1);

        await WriteAsync(context, "drafter", path, "a much longer text");
        (await context.AgentFiles.MeasureAsync(Tenant, root, CancellationToken.None)).Bytes.ShouldBe(18);

        await WriteAsync(context, "drafter", path, "ab");
        (await context.AgentFiles.MeasureAsync(Tenant, root, CancellationToken.None)).ShouldBe(new AgentFileTreeUsage(1, 2));
    }

    [Fact]
    public async Task A_file_with_no_size_is_sized_by_the_first_measure_and_a_count_leaves_it_as_it_is()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var root = SessionWorkspacePaths.SessionRoot(Tenant, "session-1");
        await WriteAsync(context, "drafter", root + "/drafter/notes.md", "A\u011Fa\u00E7");
        await context.ExecuteAsync($"UPDATE {context.TablePrefix}agent_files SET content_bytes = NULL;");

        // The preview of an erasure counts the files and must neither decrypt nor write.
        (await Eraser(context).CountAsync(Tenant, ["session-1"], CancellationToken.None)).ShouldBe(1);
        (await context.AgentFiles.CountAsync(Tenant, root, CancellationToken.None)).ShouldBe(1);
        (await UnsizedAsync(context)).ShouldBe(1, "a count writes no size");

        (await context.AgentFiles.MeasureAsync(Tenant, root, CancellationToken.None)).ShouldBe(new AgentFileTreeUsage(1, 6));
        (await UnsizedAsync(context)).ShouldBe(0, "the measure recorded the size");
    }

    [Fact]
    public async Task A_write_that_brings_the_session_exactly_to_its_limit_is_taken_and_one_byte_more_is_refused()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        // Six two-byte letters, a four-byte emoji and three ASCII letters: 6 × 2 + 4 + 3 = 19 bytes in UTF-8 (22 in UTF-16,
        // which a SQL Server store used to count).
        var options = new FixedWorkspaceOptions(new TraconWorkspaceOptions { MaxFileBytes = 1000, MaxSessionBytes = 22, MaxTenantBytes = 1_000_000, FileOverheadBytes = 0 });
        var workspace = new SessionWorkspaceFileStore(new SqlAgentFileStore(context.StoreContext, new FixedTenantContext(Tenant)), context.AgentFiles, Tenant, "drafter", options);

        using (new RunScope("drafter", Tenant, "s1"))
        {
            await workspace.WriteAsync("first.md", "\u011F\u00FC\u015F\u0131\u00F6\u00E7\U0001F642abc");
            await workspace.WriteAsync("second.md", "xyz");

            (await Should.ThrowAsync<TraconException>(async () => await workspace.WriteAsync("third.md", "q")))
                .Message.ShouldStartWith("Workspace quota reached");
            (await workspace.ReadAsync("third.md")).ShouldBeNull();
        }
    }

    [Fact]
    public async Task A_directory_with_no_files_measures_zero()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);

        (await context.AgentFiles.MeasureAsync(Tenant, "tenant-a/~workspace/nothing", CancellationToken.None)).ShouldBe(default);
    }

    [Fact]
    public async Task The_files_of_a_directory_are_read_with_their_path_below_it()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var root = SessionWorkspacePaths.SessionRoot(Tenant, "session-1");
        await WriteAsync(context, "drafter", root + "/drafter/notes.md", "alpha");
        await WriteAsync(context, "reviewer", root + "/reviewer/reports/q3.md", "beta");

        var files = await context.AgentFiles.ReadAsync(Tenant, root, CancellationToken.None);

        files.Select(static file => (file.Path, file.Content)).ShouldBe([("drafter/notes.md", "alpha"), ("reviewer/reports/q3.md", "beta")]);
    }

    [Fact]
    public async Task A_delete_takes_the_directory_and_nothing_beside_it()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var tree = context.AgentFiles;
        var root = SessionWorkspacePaths.SessionRoot(Tenant, "session-1");
        await WriteAsync(context, "drafter", root + "/drafter/notes.md", "alpha");
        await WriteAsync(context, "reviewer", root + "/reviewer/notes.md", "beta");
        await WriteAsync(context, "drafter", SessionWorkspacePaths.SessionRoot(Tenant, "session-2") + "/drafter/notes.md", "another session");
        await WriteAsync(context, "drafter", "tenant-a/drafter/memory.md", "file memory of the agent");

        (await tree.DeleteAsync(Tenant, root, CancellationToken.None)).ShouldBe(2);

        (await tree.MeasureAsync(Tenant, root, CancellationToken.None)).Files.ShouldBe(0);
        (await tree.MeasureAsync(Tenant, SessionWorkspacePaths.SessionRoot(Tenant, "session-2"), CancellationToken.None)).Files.ShouldBe(1);
        (await Read(context, "drafter", "tenant-a/drafter/memory.md")).ShouldBe("file memory of the agent");
    }

    [Fact]
    public async Task A_delete_never_reaches_another_tenant_that_has_the_same_path()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var tree = context.AgentFiles;
        var path = "shared/~workspace/key/drafter/notes.md";
        await WriteAsync(context, "drafter", path, "alpha", tenant: "tenant-a");
        await WriteAsync(context, "drafter", path, "beta", tenant: "tenant-b");

        (await tree.DeleteAsync("tenant-a", "shared/~workspace/key", CancellationToken.None)).ShouldBe(1);

        (await tree.MeasureAsync("tenant-b", "shared/~workspace/key", CancellationToken.None)).Files.ShouldBe(1);
        (await tree.CountAsync("tenant-b", "shared/~workspace/key", CancellationToken.None)).ShouldBe(1);
        (await tree.CountAsync("tenant-a", "shared/~workspace/key", CancellationToken.None)).ShouldBe(0);
    }

    [Fact]
    public async Task A_listing_and_a_read_never_reach_another_tenant_that_has_the_same_path()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var tree = context.AgentFiles;
        var path = "shared/~workspace/key/drafter/notes.md";
        await WriteAsync(context, "drafter", path, "alpha", tenant: "tenant-a");
        await WriteAsync(context, "drafter", path, "beta-beta", tenant: "tenant-b");

        var listed = await tree.ListAsync("tenant-a", "shared/~workspace/key", CancellationToken.None);
        listed.Select(static item => (item.Path, item.Bytes)).ShouldBe([("drafter/notes.md", 5L)]);
        (await tree.ReadFileAsync("tenant-a", path, CancellationToken.None)).ShouldBe("alpha");

        (await tree.ListAsync("tenant-c", "shared/~workspace/key", CancellationToken.None)).ShouldBeEmpty();
        (await tree.ReadFileAsync("tenant-c", path, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task A_character_that_LIKE_reads_as_a_wildcard_matches_only_itself()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var tree = context.AgentFiles;
        await WriteAsync(context, "drafter", "acme_1/~workspace/key/drafter/notes.md", "underscore");
        await WriteAsync(context, "drafter", "acmeX1/~workspace/key/drafter/notes.md", "other");
        await WriteAsync(context, "drafter", "100%/~workspace/key/drafter/notes.md", "percent");
        await WriteAsync(context, "drafter", "100x/~workspace/key/drafter/notes.md", "another");

        (await tree.DeleteAsync(Tenant, "acme_1/~workspace/key", CancellationToken.None)).ShouldBe(1);
        (await tree.DeleteAsync(Tenant, "100%/~workspace/key", CancellationToken.None)).ShouldBe(1);

        (await Read(context, "drafter", "acmeX1/~workspace/key/drafter/notes.md")).ShouldBe("other");
        (await Read(context, "drafter", "100x/~workspace/key/drafter/notes.md")).ShouldBe("another");
    }

    [Fact]
    public async Task A_directory_that_is_a_prefix_of_another_does_not_take_the_other()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var tree = context.AgentFiles;
        await WriteAsync(context, "drafter", "tenant-a/~workspace/abc/drafter/notes.md", "one");
        await WriteAsync(context, "drafter", "tenant-a/~workspace/abcdef/drafter/notes.md", "two");

        (await tree.DeleteAsync(Tenant, "tenant-a/~workspace/abc", CancellationToken.None)).ShouldBe(1);

        (await Read(context, "drafter", "tenant-a/~workspace/abcdef/drafter/notes.md")).ShouldBe("two");
    }

    [Fact]
    public async Task An_empty_directory_is_refused_because_it_would_match_every_file_of_the_tenant()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var tree = context.AgentFiles;
        await WriteAsync(context, "drafter", "tenant-a/drafter/memory.md", "kept");

        await Should.ThrowAsync<ArgumentException>(async () => await tree.DeleteAsync(Tenant, string.Empty, CancellationToken.None));
        await Should.ThrowAsync<ArgumentException>(async () => await tree.DeleteAsync(Tenant, "  ", CancellationToken.None));

        (await Read(context, "drafter", "tenant-a/drafter/memory.md")).ShouldBe("kept");
    }

    [Fact]
    public async Task The_size_of_a_directory_is_answered_from_the_index_alone()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);

        // The query the store runs, with its parameters bound the way it binds them.
        await using var command = context.DataSource.CreateCommand("EXPLAIN QUERY PLAN " + context.StoreContext.Sql.SelectAgentFileTreeUsage);
        DbHelpers.AddTenant(command, Tenant);
        context.StoreContext.Dialect.AddText(command, "prefix_like", "/tenant-a/~workspace/key/%");
        await using var reader = await command.ExecuteReaderAsync();
        var plan = new List<string>();

        while (await reader.ReadAsync())
        {
            plan.Add(reader.GetString(3));
        }

        // A search by index range ("path>? AND path<?") means LIKE was turned into a prefix seek; a search on the
        // tenant alone would read every file of the tenant. A covering index means the size came from the index and
        // no row of the table was read.
        string.Join("\n", plan).ShouldContain("USING COVERING INDEX " + context.TablePrefix + "agent_files_tenant_path_idx (tenant_id=? AND path>? AND path<?)");
    }

    [Fact]
    public async Task The_workspace_store_over_the_SQL_store_keeps_sessions_and_tenants_apart_and_never_shows_the_stored_path()
    {
        // The unit tests stand a double in for the SQL store. This is the combination a host runs: the SQL store answers
        // a search with the whole stored path (a leading slash, the tenant and the key of the session), and the model must
        // read names relative to the directory it asked about.
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var options = new FixedWorkspaceOptions(new TraconWorkspaceOptions { MaxFileBytes = 1000, MaxSessionBytes = 100_000, MaxTenantBytes = 1_000_000, FileOverheadBytes = 0 });
        var tenantA = new SessionWorkspaceFileStore(new SqlAgentFileStore(context.StoreContext, new FixedTenantContext("tenant-a")), context.AgentFiles, "tenant-a", "drafter", options);
        var tenantB = new SessionWorkspaceFileStore(new SqlAgentFileStore(context.StoreContext, new FixedTenantContext("tenant-b")), context.AgentFiles, "tenant-b", "drafter", options);

        using (new RunScope("drafter", "tenant-a", "s1"))
        {
            await tenantA.WriteAsync("notes.md", "alpha");
            await tenantA.WriteAsync("reports/q3.md", "alpha beta");
        }

        using (new RunScope("drafter", "tenant-a", "s2"))
        {
            (await tenantA.ListChildrenAsync(string.Empty)).ShouldBeEmpty("another session starts empty");
            (await tenantA.SearchAsync(string.Empty, "alpha", globPattern: null, recursive: true)).ShouldBeEmpty();
            (await tenantA.ReadAsync("notes.md")).ShouldBeNull();
        }

        using (new RunScope("drafter", "tenant-b", "s1"))
        {
            (await tenantB.ListChildrenAsync(string.Empty)).ShouldBeEmpty("another tenant with the same session id starts empty");
            (await tenantB.SearchAsync(string.Empty, "alpha", globPattern: null, recursive: true)).ShouldBeEmpty();
        }

        using (new RunScope("drafter", "tenant-a", "s1"))
        {
            (await tenantA.ListChildrenAsync(string.Empty)).Select(static entry => (entry.Name, entry.Type)).Order()
                .ShouldBe([("notes.md", "file"), ("reports", "directory")]);
            (await tenantA.ListChildrenAsync("reports")).Select(static entry => entry.Name).ShouldBe(["q3.md"]);

            (await tenantA.SearchAsync(string.Empty, "alpha", globPattern: null, recursive: true)).Select(static match => match.FileName).Order(StringComparer.Ordinal)
                .ShouldBe(["notes.md", "reports/q3.md"]);
            (await tenantA.SearchAsync("reports", "beta", globPattern: null, recursive: true)).Select(static match => match.FileName).ShouldBe(["q3.md"]);
            (await tenantA.ReadAsync("reports/q3.md")).ShouldBe("alpha beta");
        }

        // What the store holds: one directory per session, below the tenant, below the key.
        var stored = await context.AgentFiles.ReadAsync("tenant-a", SessionWorkspacePaths.SessionRoot("tenant-a", "s1"), CancellationToken.None);
        stored.Select(static file => file.Path).Order(StringComparer.Ordinal).ShouldBe(["drafter/notes.md", "drafter/reports/q3.md"]);
    }

    [Fact]
    public async Task A_data_subject_erasure_over_SQLite_takes_the_workspace_of_the_sessions_in_the_same_call()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        await SeedSessionAsync(context, "session-1", Tenant);
        await SeedSessionAsync(context, "session-2", Tenant);
        var root1 = SessionWorkspacePaths.SessionRoot(Tenant, "session-1");
        await WriteAsync(context, "drafter", root1 + "/drafter/notes.md", "alpha");
        await WriteAsync(context, "reviewer", root1 + "/reviewer/notes.md", "beta");
        await WriteAsync(context, "drafter", SessionWorkspacePaths.SessionRoot(Tenant, "session-2") + "/drafter/notes.md", "another session");
        var store = new SqlDataSubjectStore(context.StoreContext, contentErasers: [Eraser(context)]);
        var scope = new DataSubjectScope { SessionIds = ["session-1"], RunIds = [], ConversationIds = [] };

        var preview = await store.PreviewAsync(Tenant, scope);
        preview["session_workspace"].ShouldBe(2);

        using (var export = JsonDocument.Parse((await store.ExportAsync(Tenant, scope)).Json))
        {
            var files = export.RootElement.GetProperty("session_workspace").EnumerateArray().ToList();
            files.Select(static file => file.GetProperty("agent").GetString()).Order(StringComparer.Ordinal).ShouldBe(["drafter", "reviewer"]);
            files.ShouldAllBe(static file => file.GetProperty("sessionId").GetString() == "session-1");
        }

        (await context.AgentFiles.MeasureAsync(Tenant, root1, CancellationToken.None)).Files.ShouldBe(2, "a preview and an export delete nothing");

        var erased = await store.EraseAsync(Tenant, scope, static (_, _) => ValueTask.CompletedTask);

        erased["session_workspace"].ShouldBe(2);
        (await context.AgentFiles.MeasureAsync(Tenant, root1, CancellationToken.None)).Files.ShouldBe(0);
        (await context.AgentFiles.MeasureAsync(Tenant, SessionWorkspacePaths.SessionRoot(Tenant, "session-2"), CancellationToken.None)).Files.ShouldBe(1);
        (await SessionExistsAsync(context, "session-1", Tenant)).ShouldBeFalse();
        (await SessionExistsAsync(context, "session-2", Tenant)).ShouldBeTrue();
    }

    [Fact]
    public async Task The_sessions_retention_target_over_SQLite_takes_the_workspace_of_each_expired_session()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        await SeedSessionAsync(context, "old-session", Tenant);
        var root = SessionWorkspacePaths.SessionRoot(Tenant, "old-session");
        await WriteAsync(context, "drafter", root + "/drafter/notes.md", "alpha");
        var retention = new SqlRetentionStore(context.StoreContext, contentErasers: [Eraser(context)]);

        var deleted = await retention.DeleteBatchAsync(RetentionTargets.Sessions, tenantId: Tenant, DateTimeOffset.UtcNow.AddDays(1), batchSize: 50);

        deleted.ShouldBe(1);
        (await context.AgentFiles.MeasureAsync(Tenant, root, CancellationToken.None)).Files.ShouldBe(0);
    }

    [Fact]
    public async Task Listing_a_directory_returns_each_file_with_its_size_and_change_time()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var root = SessionWorkspacePaths.SessionRoot(Tenant, "session-1");
        await WriteAsync(context, "drafter", root + "/drafter/notes.md", "alpha");
        await WriteAsync(context, "reviewer", root + "/reviewer/reports/q3.md", "\u00E9\u20AC");
        await WriteAsync(context, "drafter", SessionWorkspacePaths.SessionRoot(Tenant, "session-2") + "/drafter/notes.md", "another session");
        await WriteAsync(context, "drafter", root + "/drafter/notes.md", "alpha", tenant: "tenant-b");

        // A fixed change time, written by hand: the store stamps the write with the clock, and the claim is that the listing
        // gives back what the row holds.
        await context.ExecuteAsync($"UPDATE {context.TablePrefix}agent_files SET updated_at = '2026-12-01T10:00:00.0000000Z' WHERE tenant_id = '{Tenant}';");

        var items = await context.AgentFiles.ListAsync(Tenant, root, CancellationToken.None);

        var expected = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        items.OrderBy(static item => item.Path, StringComparer.Ordinal).ShouldBe(
        [
            new AgentFileTreeItem("drafter/notes.md", 5, expected),
            new AgentFileTreeItem("reviewer/reports/q3.md", 2 + 3, expected),
        ]);
    }

    [Fact]
    public async Task A_listing_sizes_a_file_written_before_sizes_were_kept_and_adds_up_to_the_measure()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var root = SessionWorkspacePaths.SessionRoot(Tenant, "session-1");
        await WriteAsync(context, "drafter", root + "/drafter/notes.md", "A\u011Fa\u00E7");
        await WriteAsync(context, "drafter", root + "/drafter/other.md", "abc");
        await context.ExecuteAsync($"UPDATE {context.TablePrefix}agent_files SET content_bytes = NULL;");

        var items = await context.AgentFiles.ListAsync(Tenant, root, CancellationToken.None);

        items.Select(static item => (item.Path, item.Bytes)).OrderBy(static item => item.Path, StringComparer.Ordinal)
            .ShouldBe([("drafter/notes.md", 6L), ("drafter/other.md", 3L)]);
        (await UnsizedAsync(context)).ShouldBe(0, "the listing recorded the sizes");
        (await context.AgentFiles.MeasureAsync(Tenant, root, CancellationToken.None)).Bytes.ShouldBe(items.Sum(static item => item.Bytes));
    }

    [Fact]
    public async Task A_file_is_read_by_its_full_path_with_no_agent_in_scope()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        var path = SessionWorkspacePaths.AgentRoot(Tenant, "session-1", "drafter") + "/notes.md";
        await WriteAsync(context, "drafter", path, "alpha");
        await WriteAsync(context, "drafter", path, "another tenant", tenant: "tenant-b");

        // No run scope: the SQL store reads the agent of a run for its own reads, and this read has none.
        TraconRunContext.SetCurrent(null);

        (await context.AgentFiles.ReadFileAsync(Tenant, path, CancellationToken.None)).ShouldBe("alpha");
        (await context.AgentFiles.ReadFileAsync(Tenant, "/" + path, CancellationToken.None)).ShouldBe("alpha", "a leading slash names the same file");
        (await context.AgentFiles.ReadFileAsync("tenant-b", path, CancellationToken.None)).ShouldBe("another tenant");
        (await context.AgentFiles.ReadFileAsync("tenant-c", path, CancellationToken.None)).ShouldBeNull();
        (await context.AgentFiles.ReadFileAsync(Tenant, path + ".bak", CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task A_directory_name_with_like_wildcards_matches_only_itself()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);
        await WriteAsync(context, "drafter", "acme_1/~workspace/key/drafter/notes.md", "underscore");
        await WriteAsync(context, "drafter", "acmeX1/~workspace/key/drafter/notes.md", "other");
        await WriteAsync(context, "drafter", "100%/~workspace/key/drafter/notes.md", "percent");
        await WriteAsync(context, "drafter", "100x/~workspace/key/drafter/notes.md", "another");
        await WriteAsync(context, "drafter", "[a]/~workspace/key/drafter/notes.md", "bracket");
        await WriteAsync(context, "drafter", "a/~workspace/key/drafter/notes.md", "no bracket");

        (await context.AgentFiles.ListAsync(Tenant, "acme_1/~workspace/key", CancellationToken.None)).ShouldHaveSingleItem().Bytes.ShouldBe(10);
        (await context.AgentFiles.ListAsync(Tenant, "100%/~workspace/key", CancellationToken.None)).ShouldHaveSingleItem().Bytes.ShouldBe(7);
        (await context.AgentFiles.ListAsync(Tenant, "[a]/~workspace/key", CancellationToken.None)).ShouldHaveSingleItem().Bytes.ShouldBe(7);
    }

    private static async Task<long> UnsizedAsync(SqliteTestContext context)
        => await context.ScalarAsync<long>($"SELECT CAST(COUNT(*) AS bigint) FROM {context.TablePrefix}agent_files WHERE content_bytes IS NULL;");

    private static SessionWorkspaceEraser Eraser(SqliteTestContext context)
    {
        var services = new ServiceCollection();
        services.AddSingleton<AgentFileStore>(context.AgentFiles);

        return new SessionWorkspaceEraser(services.BuildServiceProvider());
    }

    /// <summary>Writes through the store the way a run does: inside the scope of a run of <paramref name="agent"/>.</summary>
    private static async Task WriteAsync(SqliteTestContext context, string agent, string path, string content, string tenant = Tenant)
    {
        using var scope = new RunScope(agent);
        var store = new SqlAgentFileStore(context.StoreContext, new FixedTenantContext(tenant));

        await store.WriteAsync(path, content);
    }

    private static async Task<string?> Read(SqliteTestContext context, string agent, string path, string tenant = Tenant)
    {
        using var scope = new RunScope(agent);

        return await new SqlAgentFileStore(context.StoreContext, new FixedTenantContext(tenant)).ReadAsync(path);
    }

    private static async Task SeedSessionAsync(SqliteTestContext context, string id, string tenantId)
    {
        var old = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

        await context.ExecuteAsync($"""
            INSERT INTO {context.TablePrefix}sessions (id, tenant_id, agent_name, state, state_schema_version, created_at, updated_at)
            VALUES ('{id}', '{tenantId}', 'support', {EmptyJsonState}, 1, '{old}', '{old}');
            """);
    }

    private static async Task<bool> SessionExistsAsync(SqliteTestContext context, string id, string tenantId)
        => await context.ScalarAsync<long>($"SELECT COUNT(*) FROM {context.TablePrefix}sessions WHERE id = '{id}' AND tenant_id = '{tenantId}';") > 0;

    /// <summary>Sets the scope of a run of one agent, as the run does, and clears it.</summary>
    private sealed class RunScope : IDisposable
    {
        public RunScope(string agent, string? tenant = null, string? session = null)
            => TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = agent, TenantId = tenant, SessionId = session });

        public void Dispose() => TraconRunContext.SetCurrent(null);
    }

    private sealed class FixedWorkspaceOptions(TraconWorkspaceOptions value) : Microsoft.Extensions.Options.IOptionsMonitor<TraconWorkspaceOptions>
    {
        public TraconWorkspaceOptions CurrentValue => value;

        public TraconWorkspaceOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<TraconWorkspaceOptions, string?> listener) => null;
    }
}
#pragma warning restore MAAI001
