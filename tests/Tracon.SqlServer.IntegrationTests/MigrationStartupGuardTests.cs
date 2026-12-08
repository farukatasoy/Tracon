using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tracon.SqlServer.IntegrationTests.Infrastructure;

namespace Tracon.SqlServer.IntegrationTests;

/// <summary>
/// A host that applies no migration itself (<c>AutoApplyMigrations = false</c>) still refuses a database that holds a tenant
/// identifier outside the tenant alphabet, before the gate that holds back the background services opens.
/// </summary>
/// <remarks>
/// <para>
/// Runs against a real SQL Server database because the behavior crosses the host, the container and the store: the guard reads
/// the catalog and the rows of the database the host is configured for, on the collation that makes a full-width letter equal to
/// its ASCII letter. A deployment that applies the schema in its own step is the one the production guide recommends, and
/// before this check it never ran the guard at all.
/// </para>
/// <para>
/// A database that is slow to answer still does not hold the host back: the check shares the bound of the ledger read, and when
/// it cannot finish the host starts with a warning that says the tenant identifiers were not verified. The bound is driven by
/// the host's <see cref="TimeProvider"/>, so the case that reaches it moves a manual clock instead of waiting.
/// </para>
/// </remarks>
public sealed class MigrationStartupGuardTests(SqlServerFixture fixture)
{
    // The first letter is U+FF41, the full-width "a".
    private const string LookAlike = "ａcme";

    private const string NotAppliedFragment = "Tracon migrations are not applied automatically";

    /// <summary>The bound start waits for the ledger and the guard; the host service owns the value.</summary>
    private static readonly TimeSpan VerificationTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_look_alike_tenant_row_stops_the_host_and_the_gate_stays_closed()
    {
        await using var context = await SqlServerTestContext.CreateAsync(fixture);
        await SeedLookAlikeAsync(context);
        using var logs = new ListLoggerProvider();
        await using var provider = Build(context, logs);

        var failure = await Should.ThrowAsync<TraconException>(async () => await StartAsync(provider, TestContext.Current.CancellationToken));

        failure.Message.ShouldContain("tenant_egress_policies");
        failure.Message.ShouldContain("canonical");
        provider.GetRequiredService<SchemaReadyGate>().IsReady.ShouldBeFalse("no background service may query a database the guard refused");
    }

    [Fact]
    public async Task A_clean_current_schema_starts_without_a_warning()
    {
        await using var context = await SqlServerTestContext.CreateAsync(fixture);
        using var logs = new ListLoggerProvider();
        await using var provider = Build(context, logs);

        await StartAsync(provider, TestContext.Current.CancellationToken);

        logs.Entries.Where(static entry => entry.Level >= LogLevel.Warning).Select(static entry => entry.Message).ShouldBeEmpty();
        provider.GetRequiredService<SchemaReadyGate>().IsReady.ShouldBeTrue();
    }

    [Fact]
    public async Task A_database_without_the_schema_starts_with_the_pending_warning_only()
    {
        // The guard's catalog query finds no table that carries tenant_id: nothing to check, and nothing to warn about.
        await using var context = await SqlServerTestContext.CreateAsync(fixture, applyMigrations: false);
        using var logs = new ListLoggerProvider();
        await using var provider = Build(context, logs);

        await StartAsync(provider, TestContext.Current.CancellationToken);

        var warning = logs.Entries.Single(static entry => entry.Level == LogLevel.Warning);

        warning.Message.ShouldContain(NotAppliedFragment);
        warning.Message.ShouldContain("pending");
        provider.GetRequiredService<SchemaReadyGate>().IsReady.ShouldBeTrue();
    }

    [Fact]
    public async Task A_guard_that_cannot_finish_within_the_bound_is_warned_about_and_the_host_starts()
    {
        await using var context = await SqlServerTestContext.CreateAsync(fixture);
        var clock = new ManualClock();
        using var logs = new ListLoggerProvider();
        await using var provider = Build(context, logs, clock);
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var blocker = await HoldTenantTableAsync(context, cancellationToken);
        var start = StartAsync(provider, cancellationToken);

        await WaitUntilBlockedByAsync(context.DataSource, blocker.Session, cancellationToken);

        clock.Pending.ShouldContain(VerificationTimeout, "the guard runs under the bound of the ledger read");
        clock.Advance(VerificationTimeout);

        await start;

        var warning = logs.Entries.Single(static entry => entry.Level == LogLevel.Warning);

        warning.Message.ShouldContain(NotAppliedFragment);
        warning.Message.ShouldContain("tenant identifiers");
        warning.Message.ShouldContain("not verified");
        provider.GetRequiredService<SchemaReadyGate>().IsReady.ShouldBeTrue("a slow database does not hold the host back");
    }

    [Fact]
    public async Task A_host_stopped_while_the_guard_runs_ends_the_start_as_cancelled_and_not_with_a_warning()
    {
        await using var context = await SqlServerTestContext.CreateAsync(fixture);
        using var logs = new ListLoggerProvider();
        await using var provider = Build(context, logs, new ManualClock());
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        await using var blocker = await HoldTenantTableAsync(context, TestContext.Current.CancellationToken);
        var start = StartAsync(provider, stopping.Token);

        await WaitUntilBlockedByAsync(context.DataSource, blocker.Session, TestContext.Current.CancellationToken);
        await stopping.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(async () => await start);

        logs.Entries.Where(static entry => entry.Level >= LogLevel.Warning).ShouldBeEmpty();
        provider.GetRequiredService<SchemaReadyGate>().IsReady.ShouldBeFalse();
    }

    [Fact]
    public async Task A_database_error_the_guard_meets_on_every_start_stops_the_host_as_a_migration_would()
    {
        // A table of the schema whose tenant_id is a number: the guard's probe cannot apply a collation to it (Msg 447). The
        // error repeats on every start, so it is not "could not run": the host stops, as the check before a migration does.
        await using var context = await SqlServerTestContext.CreateAsync(fixture);
        await context.ExecuteAsync($"CREATE TABLE [{context.SchemaName}].consumer_numbers (tenant_id int NOT NULL);");
        using var logs = new ListLoggerProvider();
        await using var provider = Build(context, logs);

        var failure = await Should.ThrowAsync<TraconException>(async () => await StartAsync(provider, TestContext.Current.CancellationToken));

        failure.Message.ShouldContain("tenant_id case guard could not run");
        logs.Entries.Where(static entry => entry.Level >= LogLevel.Warning).ShouldBeEmpty("a lasting error is not downgraded to a warning");
        provider.GetRequiredService<SchemaReadyGate>().IsReady.ShouldBeFalse();
    }

    [Fact]
    public async Task A_guard_that_cannot_reach_the_database_is_warned_about_and_the_host_starts()
    {
        // The ledger read reaches the database; the guard's own connection does not. That failure says nothing about the
        // rows, so the host starts with a warning.
        await using var context = await SqlServerTestContext.CreateAsync(fixture);
        await using var dataSource = new OnlyFirstOpenSucceeds(context.DataSource);
        using var logs = new ListLoggerProvider();
        await using var provider = Build(context, logs, dataSource: dataSource);

        await StartAsync(provider, TestContext.Current.CancellationToken);

        dataSource.Opens.ShouldBe(2, "the ledger read and the guard each opened a connection");
        var warning = logs.Entries.Single(static entry => entry.Level == LogLevel.Warning);

        warning.Message.ShouldContain("tenant identifiers");
        warning.Message.ShouldContain("not verified");
        provider.GetRequiredService<SchemaReadyGate>().IsReady.ShouldBeTrue();
    }

    private static async Task SeedLookAlikeAsync(SqlServerTestContext context)
        => await context.ExecuteAsync($"""
            INSERT INTO [{context.SchemaName}].tenant_egress_policies (tenant_id, allowed_providers, updated_at)
            VALUES (N'{LookAlike}', N'["openai"]', SYSDATETIMEOFFSET());
            """);

    private static ServiceProvider Build(
        SqlServerTestContext context,
        ListLoggerProvider logs,
        TimeProvider? clock = null,
        DbDataSource? dataSource = null)
    {
        var services = new ServiceCollection();

        if (clock is not null)
        {
            services.AddSingleton(clock);
        }

        services.AddLogging();
        services.AddSingleton<ILoggerProvider>(logs);
        services.AddTracon().UseSqlServer(options =>
        {
            if (dataSource is null)
            {
                options.ConnectionString = context.Options.ConnectionString;
            }
            else
            {
                options.DataSource = dataSource;
            }

            options.SchemaName = context.SchemaName;
            options.AutoApplyMigrations = false;
        });

        return services.BuildServiceProvider();
    }

    private static Task StartAsync(ServiceProvider provider, CancellationToken cancellationToken)
        => provider.GetServices<IHostedService>().OfType<MigrationHostedService>().Single().StartAsync(cancellationToken);

    /// <summary>Holds an exclusive lock on a table that carries <c>tenant_id</c>, so the guard's probe waits on it.</summary>
    private static async Task<TableBlocker> HoldTenantTableAsync(SqlServerTestContext context, CancellationToken cancellationToken)
    {
        var connection = await context.DataSource.OpenConnectionAsync(cancellationToken);
        var session = Convert.ToInt32(await ScalarAsync(connection, null, "SELECT @@SPID;", cancellationToken), CultureInfo.InvariantCulture);
        var transaction = await connection.BeginTransactionAsync(cancellationToken);

        _ = await ScalarAsync(
            connection,
            transaction,
            $"SELECT COUNT(*) FROM [{context.SchemaName}].tenant_egress_policies WITH (TABLOCKX, HOLDLOCK);",
            cancellationToken);

        return new TableBlocker(connection, transaction, session);
    }

    private static async Task WaitUntilBlockedByAsync(DbDataSource dataSource, int blockerSession, CancellationToken cancellationToken)
    {
        await using var probe = await dataSource.OpenConnectionAsync(cancellationToken);

        await WaitUntil.TrueAsync(
            async () => Convert.ToInt32(
                await ScalarAsync(
                    probe,
                    null,
                    $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = {blockerSession};",
                    cancellationToken),
                CultureInfo.InvariantCulture) > 0,
            "the guard's probe to wait on the held table",
            cancellationToken: cancellationToken);
    }

    private static async Task<object?> ScalarAsync(DbConnection connection, DbTransaction? transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;

        return await command.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary>The connection and the open transaction that hold a table; disposing rolls the transaction back.</summary>
    private sealed class TableBlocker(DbConnection connection, DbTransaction transaction, int session) : IAsyncDisposable
    {
        public int Session { get; } = session;

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    /// <summary>A data source whose first connection opens and every later one fails as an unreachable server would.</summary>
    private sealed class OnlyFirstOpenSucceeds(DbDataSource inner) : DbDataSource
    {
        private int _opens;

        public int Opens => Volatile.Read(ref _opens);

        public override string ConnectionString => inner.ConnectionString;

        protected override DbConnection CreateDbConnection() => inner.CreateConnection();

        protected override async ValueTask<DbConnection> OpenDbConnectionAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _opens) > 1)
            {
                throw new UnreachableServerException();
            }

            return await inner.OpenConnectionAsync(cancellationToken);
        }
    }

    private sealed class UnreachableServerException() : DbException("The server was not found or was not accessible.");

    /// <summary>Collects the log entries of the container that holds it.</summary>
    private sealed class ListLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public IReadOnlyList<(LogLevel Level, string Message)> Entries => [.. _entries];

        public ILogger CreateLogger(string categoryName) => new ListLogger(_entries);

        public void Dispose()
        {
            // Nothing to release.
        }

        private sealed class ListLogger(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
                => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
                => entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
