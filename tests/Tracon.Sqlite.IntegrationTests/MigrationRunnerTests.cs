using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Sqlite.IntegrationTests.Infrastructure;

namespace Tracon.Sqlite.IntegrationTests;

/// <summary>Behavior of the migration runner on SQLite.</summary>
public sealed class MigrationRunnerTests(SqliteFixture fixture)
{
    /// <summary>Number of embedded migrations.</summary>
    private static int EmbeddedMigrationCount { get; } = typeof(MigrationRunner).Assembly
        .GetManifestResourceNames()
        .Count(static name =>
            name.StartsWith("Tracon.Sqlite.Migrations.", StringComparison.Ordinal)
            && name.EndsWith(".sql", StringComparison.Ordinal));

    [Fact]
    public async Task Tables_are_created_on_the_first_run()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture, applyMigrations: false);

        var applied = await context.Migrations.ApplyAsync();

        applied.ShouldBe(EmbeddedMigrationCount);

        var tableCount = await context.ScalarAsync<long>($"""
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'table' AND name LIKE '{context.TablePrefix}%' ESCAPE '\';
            """);

        // 0001_initial establishes the PostgreSQL 0001-0013 accumulation: 35
        // tables + migration ledger = 36. 0002_retention adds 2 more tables
        // Retention_policies, retention_runs. The count must be
        // the SAME across the other providers; all three carry the same data
        // model. The count is DELIBERATELY hard-coded: this test breaks when
        // a new table is added, and whoever added it notices the table.
        // The `voice_sessions` table: 38 -> 39.
        // The `run_scores` table: 39 -> 40.
        // The `singleton_leases` table: 40 -> 41.
        // The `idempotency_keys` table: 41 -> 42.
        // The `run_inputs` table: 42 -> 43.
        // The `api_keys` table: 43 -> 44.
        // The `pending_approvals` table: 44 -> 45.
        // `tenant_provider_bindings` and `tenant_egress_policies`: 45 -> 47.
        // The `inbound_triggers` table: 47 -> 48.
        // The `run_non_token_usage` table: 48 -> 49.
        // The `workflow_definition_versions` table: 49 -> 50.
        // The `workflow_responses` table: 50 -> 51.
        // The `workflow_requests` table: 51 -> 52.
        // The `agent_definition_version_counters` table: 52 -> 53.
        // The `tenant_tool_policies` table: 53 -> 54.
        // The `rate_limit_counters` table: 54 -> 55.
        // The `run_injections` table: 55 -> 56.
        // The `provider_files` table: 56 -> 57.
        tableCount.ShouldBe(57);
    }

    [Fact]
    public async Task Second_run_applies_nothing()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture, applyMigrations: false);

        (await context.Migrations.ApplyAsync()).ShouldBe(EmbeddedMigrationCount);
        (await context.Migrations.ApplyAsync()).ShouldBe(0);
        (await context.Migrations.ApplyAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Applied_migrations_are_recorded_in_the_ledger()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);

        var recorded = await context.ScalarAsync<long>(
            $"SELECT COUNT(*) FROM {context.TablePrefix}__migrations;");

        recorded.ShouldBe(EmbeddedMigrationCount);

        var checksum = await context.ScalarAsync<string>(
            $"SELECT checksum FROM {context.TablePrefix}__migrations WHERE id = 1;");

        checksum.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_modified_migration_throws()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);

        // Corrupting the checksum in the ledger produces the same result as
        // modifying the file.
        await context.ExecuteAsync(
            $"UPDATE {context.TablePrefix}__migrations SET checksum = 'CORRUPTED' WHERE id = 1;");

        var exception = await Should.ThrowAsync<TraconException>(
            async () => await context.Migrations.ApplyAsync());

        exception.Message.ShouldContain("has changed");
    }

    /// <summary>
    /// Five concurrent runners pass through the sidecar file lock one at a
    /// time, and the migrations are applied exactly once in total. Five
    /// contexts that share the same database file (fixture) but use separate
    /// table prefixes race for the same lock file.
    /// </summary>
    [Fact]
    public async Task Five_concurrent_runs_apply_migrations_exactly_once()
    {
        var tablePrefix = SqliteTestContext.NewTablePrefix();
        var contexts = new List<SqliteTestContext>();

        try
        {
            for (var index = 0; index < 5; index++)
            {
                contexts.Add(SqliteTestContext.Create(fixture, tablePrefix));
            }

            var results = await Task.WhenAll(contexts.Select(static async context =>
                await context.Migrations.ApplyAsync().AsTask()));

            // Exactly one runner applies them; the others wait for the lock
            // and find the ledger already full.
            results.Count(count => count == EmbeddedMigrationCount).ShouldBe(1);
            results.Sum().ShouldBe(EmbeddedMigrationCount);
        }
        finally
        {
            foreach (var context in contexts)
            {
                await context.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// The migration lock file is scoped to the table prefix. While
    /// the lock for prefix A is held, the lock for prefix B must be
    /// acquirable IMMEDIATELY; with a single shared lock file, B would wait
    /// for A to release.
    /// </summary>
    [Fact]
    public async Task Migration_locks_for_different_prefixes_do_not_block_each_other()
    {
        var prefixA = SqliteTestContext.NewTablePrefix();
        var dialectA = new SqliteDialect(prefixA);
        var dialectB = new SqliteDialect(SqliteTestContext.NewTablePrefix());

        // Both prefixes in ONE file: the claim is about two installations that
        // share a database, so the lock files must sit beside the same file.
        var sharedFile = fixture.ConnectionStringFor(prefixA);

        await using var connectionA = new SqliteConnection(sharedFile);
        await connectionA.OpenAsync();
        await dialectA.AcquireMigrationLockAsync(connectionA, 30, CancellationToken.None);

        try
        {
            await using var connectionB = new SqliteConnection(sharedFile);
            await connectionB.OpenAsync();

            // A lock shared across schemas would keep B waiting until A's release
            // in the finally block below, so B's own lock wait is set far past the
            // test's bound. The bound was five seconds, a claim about
            // the machine - under a full run a healthy acquire could miss it.
            var acquireB = dialectB.AcquireMigrationLockAsync(connectionB, 300, CancellationToken.None).AsTask();

            await acquireB.WaitAsync(WaitUntil.DefaultTimeout);

            await dialectB.ReleaseMigrationLockAsync(connectionB, 30, CancellationToken.None);
        }
        finally
        {
            await dialectA.ReleaseMigrationLockAsync(connectionA, 30, CancellationToken.None);
        }
    }

    /// <summary>
    /// The wait for the migration lock is a span of time: it is measured on the monotonic clock, so a wall clock that steps
    /// while another process applies a long migration neither ends the wait early (a step forward) nor stretches it (a step
    /// back).
    /// </summary>
    /// <param name="wallStepSeconds">How far the wall clock steps once the waiter is polling.</param>
    [Theory]
    [InlineData(3600)]
    [InlineData(-3600)]
    public async Task The_migration_lock_wait_is_measured_on_the_monotonic_clock(int wallStepSeconds)
    {
        var clock = new ManualClock();
        var prefix = SqliteTestContext.NewTablePrefix();
        var holder = new SqliteDialect(prefix);
        var waiter = new SqliteDialect(prefix, clock);
        var file = fixture.ConnectionStringFor(prefix);

        await using var holderConnection = new SqliteConnection(file);
        await holderConnection.OpenAsync(TestContext.Current.CancellationToken);
        await holder.AcquireMigrationLockAsync(holderConnection, 30, CancellationToken.None);

        try
        {
            await using var waiterConnection = new SqliteConnection(file);
            await waiterConnection.OpenAsync(TestContext.Current.CancellationToken);

            var acquire = waiter.AcquireMigrationLockAsync(waiterConnection, 30, CancellationToken.None).AsTask();

            await WaitUntil.TrueAsync(() => clock.Pending.Count > 0, "the waiter to be sleeping between two polls");

            clock.StepWallClock(TimeSpan.FromSeconds(wallStepSeconds));

            // Twenty-nine seconds of the monotonic clock, one poll at a time: the waiter is still waiting for a lock whose
            // bound is thirty, whatever the wall clock reads.
            for (var second = 0; second < 29; second++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                await WaitUntil.TrueAsync(() => clock.Pending.Count > 0 || acquire.IsCompleted, "the waiter to poll again");
            }

            acquire.IsCompleted.ShouldBeFalse("twenty-nine of the thirty seconds have passed on the monotonic clock");

            clock.Advance(TimeSpan.FromSeconds(2));

            await Should.ThrowAsync<TraconException>(async () => await acquire.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken));
        }
        finally
        {
            await holder.ReleaseMigrationLockAsync(holderConnection, 30, CancellationToken.None);
        }
    }

    /// <summary>
    /// SQLite index names are database-wide, so every index name in the
    /// migrations carries the table prefix. Two prefixes in ONE file must each
    /// get the full index set; an unprefixed name would turn the second
    /// prefix's <c>CREATE INDEX IF NOT EXISTS</c> into a silent no-op.
    /// </summary>
    /// <remarks>
    /// Since then every test prefix has its own file, so this layout no
    /// longer happens by accident across test classes; it is built here on
    /// purpose.
    /// </remarks>
    [Fact]
    public async Task Two_prefixes_in_one_file_each_get_the_full_index_set()
    {
        var prefixA = SqliteTestContext.NewTablePrefix();
        var prefixB = SqliteTestContext.NewTablePrefix();
        await using var sharedFile = new SqliteDataSource(fixture.ConnectionStringFor(prefixA));

        foreach (var prefix in new[] { prefixA, prefixB })
        {
            var runner = new MigrationRunner(
                new SqlStoreContext
                {
                    DataSource = sharedFile,
                    Dialect = new SqliteDialect(prefix),
                    CommandTimeoutSeconds = 30,
                    ProviderName = "SQLite",
                },
                NullLogger<MigrationRunner>.Instance);

            (await runner.ApplyAsync(TestContext.Current.CancellationToken)).ShouldBe(EmbeddedMigrationCount);
        }

        var indexes = new List<(string Table, string Name)>();

        await using (var command = sharedFile.CreateCommand(
            "SELECT tbl_name, name FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_autoindex%';"))
        await using (var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                indexes.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        var onA = indexes.Where(index => index.Table.StartsWith(prefixA, StringComparison.Ordinal)).ToList();
        var onB = indexes.Where(index => index.Table.StartsWith(prefixB, StringComparison.Ordinal)).ToList();

        onA.ShouldNotBeEmpty();
        onB.Count.ShouldBe(onA.Count, "the second prefix lost indexes to a name the first prefix already took");
        onA.ShouldAllBe(index => index.Name.StartsWith(prefixA, StringComparison.Ordinal));
        onB.ShouldAllBe(index => index.Name.StartsWith(prefixB, StringComparison.Ordinal));
    }

    [Fact]
    public void An_invalid_table_prefix_is_rejected()
    {
        // Uppercase letters, quotes, and dots are rejected: the prefix is
        // embedded directly into SQL text, and the injection surface is
        // closed here (the SQLite counterpart of the PostgreSQL schema-name check).
        foreach (var invalid in new[] { "Agent", "agent-prism", "agent.prism", "agent prism", "dbo';--" })
        {
            Should.Throw<TraconException>(() => new SqliteDialect(invalid));
        }
    }

    [Fact]
    public async Task A_custom_table_prefix_is_used()
    {
        var tablePrefix = SqliteTestContext.NewTablePrefix();

        await using var context = SqliteTestContext.Create(fixture, tablePrefix);
        await context.Migrations.ApplyAsync();

        var exists = await context.ScalarAsync<long>(
            $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{tablePrefix}tenants';");

        exists.ShouldBe(1);
    }

    /// <summary>
    /// Guards the index a score summary time-range query needs: without it,
    /// that query is a sequential scan of the whole table.
    /// </summary>
    [Fact]
    public async Task Score_summary_created_at_index_is_created()
    {
        var tablePrefix = SqliteTestContext.NewTablePrefix();

        await using var context = SqliteTestContext.Create(fixture, tablePrefix);
        await context.Migrations.ApplyAsync();

        var exists = await context.ScalarAsync<long>(
            $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = '{tablePrefix}run_scores_created_at_idx';");

        exists.ShouldBe(1);
    }

    [Fact]
    public void Migration_runner_reads_from_the_correct_assembly()
    {
        // The migration resource prefix is provider-specific; applying
        // PostgreSQL/SQL Server files to SQLite would silently build the
        // wrong schema.
        var dialect = new SqliteDialect("tracon_");

        dialect.MigrationResourcePrefix.ShouldBe("Tracon.Sqlite.Migrations.");
        MigrationDescriptor
            .Discover(dialect.GetType().Assembly, dialect.MigrationResourcePrefix)
            .Count.ShouldBe(EmbeddedMigrationCount);
    }

    /// <summary>
    /// A database that already applied the core set under the shape that
    /// existed before sets were named (id-only ledger primary key, no
    /// <c>set_name</c> column — simulated here with raw DDL) upgrades safely.
    /// </summary>
    /// <remarks>
    /// SQLite cannot alter a primary key in place; <c>SqliteDialect</c>
    /// overrides <see cref="SqlDialect.UpgradeMigrationsTableAsync"/> to
    /// rebuild the table (the same technique as 0006_sessions_tenant_key.sql) — this test proves the rebuild preserves the pre-existing rows.
    /// </remarks>
    [Fact]
    public async Task Pre_phase_67_ledger_shape_upgrades_without_data_loss()
    {
        var tablePrefix = SqliteTestContext.NewTablePrefix();
        await using var context = SqliteTestContext.Create(fixture, tablePrefix);

        var realCoreMigrations = MigrationDescriptor
            .Discover(typeof(MigrationRunner).Assembly, "Tracon.Sqlite.Migrations.");

        await context.ExecuteAsync($"""
            CREATE TABLE {tablePrefix}__migrations (
                id         INTEGER NOT NULL PRIMARY KEY,
                name       TEXT    NOT NULL,
                checksum   TEXT    NOT NULL,
                applied_at TEXT    NOT NULL
            );
            """);

        foreach (var migration in realCoreMigrations)
        {
            await context.ExecuteAsync(context.StoreContext.Sql.ApplySchema(migration.Sql));
            await context.ExecuteAsync(
                $"INSERT INTO {tablePrefix}__migrations (id, name, checksum, applied_at) " +
                $"VALUES ({migration.Id}, '{migration.Name}', '{migration.Checksum}', '2026-01-01T00:00:00.0000000Z');");
        }

        // Nothing left to apply; only the shape upgrade (rebuild) runs.
        (await context.Migrations.ApplyAsync()).ShouldBe(0);

        var coreRowCount = await context.ScalarAsync<long>(
            $"SELECT COUNT(*) FROM {tablePrefix}__migrations WHERE set_name = 'core';");

        coreRowCount.ShouldBe(realCoreMigrations.Count);
    }

    /// <summary>
    /// 🚨 The migration runner's bootstrap statements — the schema, the ledger,
    /// the ledger upgrade and the ledger read — ran OUTSIDE the transient-conflict
    /// retry that <c>ApplyOneAsync</c> already had. Measured on 2026-08-21: a
    /// batch run killed <c>SqlServerRunScoreStoreContractTests</c> whole (15 cases,
    /// 0 ms each) because <c>SqlDialect.UpgradeMigrationsTableAsync</c> was picked
    /// as a deadlock victim and the raw <c>SqlException</c> escaped
    /// <c>SqlServerSchemaFixture.InitializeAsync</c>.
    /// </summary>
    /// <remarks>
    /// The lock is scoped to the SCHEMA, so two schemas bootstrapping at
    /// the same time meet on catalog objects shared by the whole database. All
    /// four statements are idempotent — <c>IF NOT EXISTS</c>-guarded DDL and one
    /// SELECT — so retrying is as safe here as it is for a migration.
    /// </remarks>
    /// <param name="target">A fragment of the bootstrap statement to fail.</param>
    [Theory]
    [InlineData("SELECT 1;")]
    [InlineData("__migrations (")]
    [InlineData("pragma_table_info")]
    [InlineData("SELECT set_name, id, name, checksum")]
    public async Task Bootstrap_statement_is_retried_after_a_transient_conflict(string target)
    {
        var prefix = SqliteTestContext.NewTablePrefix();

        await using var owner = SqliteTestContext.Create(fixture, prefix);
        await using var faults = NewFaultDataSource(prefix, target, failures: 3);

        var applied = await NewRunner(faults, prefix).ApplyAsync(TestContext.Current.CancellationToken);

        applied.ShouldBe(EmbeddedMigrationCount);
        faults.ConsumedFailures.ShouldBe(3);
    }

    /// <summary>
    /// The retry is BOUNDED and its last attempt still produces a readable error.
    /// Before the fix the caller got a bare provider exception with no hint about
    /// which step failed.
    /// </summary>
    [Fact]
    public async Task Bootstrap_conflict_that_never_clears_is_reported_readably()
    {
        var prefix = SqliteTestContext.NewTablePrefix();

        await using var owner = SqliteTestContext.Create(fixture, prefix);
        await using var faults = NewFaultDataSource(prefix, "__migrations (", failures: 1000);

        var runner = NewRunner(faults, prefix);

        var exception = await Should.ThrowAsync<TraconException>(
            async () => await runner.ApplyAsync(TestContext.Current.CancellationToken));

        // Eight attempts in total: seven are retried, the eighth is reported.
        faults.ConsumedFailures.ShouldBe(8);
        exception.Message.ShouldContain("migration ledger");
        exception.Message.ShouldContain("database is locked");
        exception.InnerException.ShouldBeOfType<SqliteException>();
    }

    /// <summary>
    /// A migration that rewrites a large table takes minutes, and a log that says nothing for that long looks like a hang.
    /// An upgrade announces each pending migration before it runs and says how long it took after.
    /// </summary>
    [Fact]
    public async Task An_upgrade_announces_and_times_every_pending_migration()
    {
        const int AlreadyApplied = 3;

        var prefix = SqliteTestContext.NewTablePrefix();
        await using var context = SqliteTestContext.Create(fixture, prefix);
        await ApplyThroughAsync(context, prefix, AlreadyApplied);

        var logger = new ListLogger();
        var pending = EmbeddedMigrationCount - AlreadyApplied;

        (await NewRunner(context, logger).ApplyAsync(TestContext.Current.CancellationToken)).ShouldBe(pending);

        // Each migration is announced, then reported with its time, before the next one starts.
        var lines = logger.Messages.ToList();

        lines.Count.ShouldBe((2 * pending) + 1);

        for (var index = 0; index < pending; index++)
        {
            var id = AlreadyApplied + index + 1;

            lines[2 * index].ShouldStartWith($"Applying migration {id} ");
            lines[(2 * index) + 1].ShouldStartWith($"Applied migration {id} ");
            lines[(2 * index) + 1].ShouldMatch(@" in \d+ ms\.$");
        }

        lines[^1].ShouldStartWith($"Tracon applied {pending} migration(s).");
    }

    /// <summary>
    /// A new database applies every migration there is. Two lines for each of them bury the one summary line a first start has
    /// always had, so a new database logs the summary and nothing per migration.
    /// </summary>
    [Fact]
    public async Task A_new_database_logs_only_the_summary()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture, applyMigrations: false);

        var logger = new ListLogger();

        (await NewRunner(context, logger).ApplyAsync(TestContext.Current.CancellationToken)).ShouldBe(EmbeddedMigrationCount);

        logger.Messages.ShouldHaveSingleItem().ShouldStartWith($"Tracon applied {EmbeddedMigrationCount} migration(s).");
    }

    /// <summary>
    /// The line before a migration is the one that names it when it never comes back: a migration that fails has a start line
    /// and no end line, and the error is the one it has always been.
    /// </summary>
    [Fact]
    public async Task A_migration_that_fails_has_a_start_line_and_no_end_line()
    {
        const int AlreadyApplied = 3;

        var prefix = SqliteTestContext.NewTablePrefix();
        await using var owner = SqliteTestContext.Create(fixture, prefix);
        await ApplyThroughAsync(owner, prefix, AlreadyApplied);

        // A text only a migration's own batch carries (the ledger insert that ends it); the fault never clears.
        await using var faults = NewFaultDataSource(prefix, $"INSERT INTO {prefix}__migrations (set_name", failures: 1000);
        var logger = new ListLogger();
        var runner = new MigrationRunner(
            new SqlStoreContext
            {
                DataSource = faults,
                Dialect = new SqliteDialect(prefix),
                CommandTimeoutSeconds = 30,
                ProviderName = "SQLite",
            },
            logger);

        var exception = await Should.ThrowAsync<TraconException>(
            async () => await runner.ApplyAsync(TestContext.Current.CancellationToken));

        exception.Message.ShouldContain("could not be applied");

        var lines = logger.Messages.ToList();

        lines.ShouldHaveSingleItem().ShouldStartWith($"Applying migration {AlreadyApplied + 1} ");
    }

    private static async Task ApplyThroughAsync(SqliteTestContext context, string prefix, int lastId)
    {
        var migrations = MigrationDescriptor
            .Discover(typeof(MigrationRunner).Assembly, "Tracon.Sqlite.Migrations.")
            .Where(migration => migration.Id <= lastId)
            .OrderBy(migration => migration.Id)
            .ToArray();

        migrations.Length.ShouldBe(lastId, "the pre-upgrade migration set has to exist");

        await context.ExecuteAsync(context.StoreContext.Sql.CreateMigrationsTable);

        foreach (var migration in migrations)
        {
            await context.ExecuteAsync(context.StoreContext.Sql.ApplySchema(migration.Sql));
            await context.ExecuteAsync(
                $"INSERT INTO {prefix}__migrations (set_name, id, name, checksum, applied_at) " +
                $"VALUES ('core', {migration.Id}, '{migration.Name}', '{migration.Checksum}', '2026-01-01T00:00:00.0000000Z');");
        }
    }

    private static MigrationRunner NewRunner(SqliteTestContext context, ILogger<MigrationRunner> logger)
        => new(context.StoreContext, logger);

    /// <summary>Keeps the formatted text of every information message.</summary>
    private sealed class ListLogger : ILogger<MigrationRunner>
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages => _messages;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);

            if (logLevel == LogLevel.Information)
            {
                _messages.Add(formatter(state, exception));
            }
        }
    }

    private TransientFaultDataSource NewFaultDataSource(string tablePrefix, string target, int failures)
        => new(
            new SqliteDataSource(fixture.ConnectionStringFor(tablePrefix)),
            sql => sql.Contains(target, StringComparison.Ordinal),
            failures);

    private static MigrationRunner NewRunner(TransientFaultDataSource dataSource, string tablePrefix)
        => new(
            new SqlStoreContext
            {
                DataSource = dataSource,
                Dialect = new SqliteDialect(tablePrefix),
                CommandTimeoutSeconds = 30,
                ProviderName = "SQLite",
            },
            NullLogger<MigrationRunner>.Instance);

    /// <summary>
    /// A database populated BEFORE upgrades without losing a row: the
    /// judge rows keep their judge name, the human rows fall back to
    /// <c>overall</c>, and the widened <c>value</c> column stops rounding.
    /// </summary>
    /// <remarks>
    /// SQLite cannot alter a column in place, so 0035 adds <c>value_real</c>,
    /// copies, drops <c>value</c> and renames. This test is the only place that
    /// proves the copy carries the data across.
    /// </remarks>
    [Fact]
    public async Task Populated_pre_152_run_scores_upgrade_without_data_loss()
    {
        var prefix = SqliteTestContext.NewTablePrefix();
        await using var context = SqliteTestContext.Create(fixture, prefix);

        var migrations = MigrationDescriptor
            .Discover(typeof(MigrationRunner).Assembly, "Tracon.Sqlite.Migrations.");

        // 🚨 Found BY NAME, not as migrations[^1]: a later change that adds a
        // migration would otherwise turn this test red for an unrelated reason.
        var upgrade = migrations.Single(candidate =>
            string.Equals(candidate.Name, "0035_run_score_name_and_shape", StringComparison.Ordinal));

        await context.ExecuteAsync(context.StoreContext.Sql.CreateMigrationsTable);

        foreach (var migration in migrations.Where(candidate => candidate.Id < upgrade.Id))
        {
            await context.ExecuteAsync(context.StoreContext.Sql.ApplySchema(migration.Sql));
            await context.ExecuteAsync(
                $"INSERT INTO {prefix}__migrations (set_name, id, name, checksum, applied_at) " +
                $"VALUES ('core', {migration.Id}, '{migration.Name}', '{migration.Checksum}', '2026-01-01T00:00:00.0000000Z');");
        }

        // 🚨 uuids are stored UPPERCASE in this dialect.
        var runId = TraconId.NewId().ToString("D").ToUpperInvariant();
        var humanId = TraconId.NewId().ToString("D").ToUpperInvariant();
        var judgeId = TraconId.NewId().ToString("D").ToUpperInvariant();

        await context.ExecuteAsync($"""
            INSERT INTO {prefix}run_scores
                (id, tenant_id, run_id, message_id, kind, value, comment, source, author, created_at)
            VALUES
                ('{humanId}', 'test', '{runId}', NULL, 1, 1, 'good', 'human', 'alice', '2026-01-01T00:00:00.0000000Z'),
                ('{judgeId}', 'test', '{runId}', NULL, 3, 70, 'ok', 'judge:quality', 'judge:quality', '2026-01-01T00:00:00.0000000Z');
            """);

        // Not hard-coded to 1: ApplyAsync() applies every pending migration,
        // not just `upgrade`, and a later change can add one that also lands
        // after it (154 added an index migration right after this one).
        var pendingFromUpgrade = migrations.Count(candidate => candidate.Id >= upgrade.Id);
        (await context.Migrations.ApplyAsync()).ShouldBe(pendingFromUpgrade);

        var rows = await context.ScalarAsync<long>($"SELECT COUNT(*) FROM {prefix}run_scores;");
        rows.ShouldBe(2);

        var humanName = await context.ScalarAsync<string>(
            $"SELECT name FROM {prefix}run_scores WHERE author = 'alice';");
        humanName.ShouldBe("overall");

        var judgeName = await context.ScalarAsync<string>(
            $"SELECT name FROM {prefix}run_scores WHERE author = 'judge:quality';");
        judgeName.ShouldBe("quality");

        // The widened column now accepts a decimal the old integer column
        // would have rounded away.
        await context.ExecuteAsync(
            $"UPDATE {prefix}run_scores SET value = 0.87 WHERE author = 'judge:quality';");

        (await context.ScalarAsync<double>(
            $"SELECT value FROM {prefix}run_scores WHERE author = 'judge:quality';")).ShouldBe(0.87);

        // The old uniqueness index is gone: the same author can now hold two names.
        await context.ExecuteAsync($"""
            INSERT INTO {prefix}run_scores
                (id, tenant_id, run_id, message_id, kind, value, comment, source, author, created_at, name, text_value)
            VALUES
                ('{TraconId.NewId().ToString("D").ToUpperInvariant()}', 'test', '{runId}', NULL, 1, 0, NULL, 'human', 'alice', '2026-01-01T00:00:00.0000000Z', 'accuracy', NULL);
            """);

        (await context.ScalarAsync<long>(
            $"SELECT COUNT(*) FROM {prefix}run_scores WHERE author = 'alice';")).ShouldBe(2);
    }

    [Fact]
    public void Migration_runner_cannot_be_constructed_with_an_invalid_prefix()
    {
        var exception = Should.Throw<TraconException>(() =>
            new MigrationRunner(
                new SqlStoreContext
                {
                    DataSource = new SqliteDataSource(fixture.ConnectionStringFor(SqliteTestContext.NewTablePrefix())),
                    Dialect = new SqliteDialect("PUBLIC"),
                    CommandTimeoutSeconds = 30,
                    ProviderName = "SQLite",
                },
                NullLogger<MigrationRunner>.Instance));

        exception.Message.ShouldContain("schema name");
    }
}
