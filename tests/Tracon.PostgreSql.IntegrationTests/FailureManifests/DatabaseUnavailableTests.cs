using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Tracon.PostgreSql.IntegrationTests.Infrastructure;
using Tracon.Testing.Contracts.Storage;

namespace Tracon.PostgreSql.IntegrationTests.FailureManifests;

/// <summary>
/// Failure manifest: <strong>the database is unreachable</strong>.
/// </summary>
/// <remarks>
/// <para>
/// The written expectation, which the tests below verify rather than define:
/// </para>
/// <list type="bullet">
///   <item>
///     <description>
///       <strong>Reading</strong> fails loudly. A store call raises the
///       provider's own exception; it never degrades into an empty list or a
///       <see langword="null"/> record, because an empty answer is
///       indistinguishable from "this tenant has no data" and would be read as
///       a successful query.
///     </description>
///   </item>
///   <item>
///     <description>
///       <strong>Run recording</strong> fails quietly. Recording is
///       observability, and observability must not break functionality: the
///       writer disables itself for that run, logs, and the run keeps going.
///       This is the one place where swallowing is the correct behaviour.
///     </description>
///   </item>
///   <item>
///     <description>
///       <strong>The queue</strong> stalls without dying. A worker process
///       whose database disappears stays up, keeps ticking, and resumes when
///       the database returns; a failed tick must not take the process with
///       it. The job row survives and nothing is reported as finished - the
///       outage costs the attempt that was in flight, the same way a crash
///       does, not the job.
///     </description>
///   </item>
/// </list>
/// <para>
/// 🚨 This class runs its own PostgreSQL container instead of the shared
/// assembly fixture, and stops it on purpose. Stopping the shared one would
/// fail every other class in the assembly for a reason that has nothing to do
/// with them.
/// </para>
/// <para>
/// The container keeps the durability of a production server. The image
/// builder turns <c>fsync</c>, <c>full_page_writes</c> and
/// <c>synchronous_commit</c> off for every other container of the run; this
/// one turns them back on, because the scenarios stop and start the server and
/// read what was committed before the stop. <see cref="InitializeAsync"/> checks
/// the three settings before a scenario runs.
/// </para>
/// </remarks>
[Collection(TwoProcessFailureProof.Name)]
public sealed class DatabaseUnavailableTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("pgvector/pgvector:pg18")
        .WithDatabase("tracon_outage")
        .WithCommand("-c", "fsync=on", "-c", "full_page_writes=on", "-c", "synchronous_commit=on")
        .WithCleanUp(true)
        .Build();

    private string _logDirectory = null!;

    private string LogPath => Path.Combine(_logDirectory, "executions.log");

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        _logDirectory = Directory.CreateTempSubdirectory("tracon-outage-").FullName;

        await _container.StartAsync();

        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE EXTENSION IF NOT EXISTS vector;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = "SELECT string_agg(name, ', ' ORDER BY name) FROM pg_settings"
            + " WHERE name IN ('fsync', 'full_page_writes', 'synchronous_commit') AND setting <> 'on';";

        if (await command.ExecuteScalarAsync() is string off)
        {
            throw new InvalidOperationException($"The outage container runs with {off} off; the scenarios need a durable server.");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _container.DisposeAsync();

        try
        {
            Directory.Delete(_logDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The temp directory is reclaimed by the operating system anyway.
        }
    }

    [Fact]
    public async Task A_read_fails_loudly_instead_of_returning_an_empty_result()
    {
        var schemaName = PostgresTestContext.NewSchemaName();
        await using var context = await MigratedAsync(schemaName);

        var job = await context.Jobs.EnqueueAsync(TestData.Job(), ["only-item"]);

        // Proof that the query works while the database is up - otherwise an
        // "it threw" assertion below would prove nothing about the outage.
        (await context.Jobs.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        await _container.StopAsync();

        await Should.ThrowAsync<Exception>(async () => await context.Jobs.GetAsync(job.TenantId, job.Id));
        await Should.ThrowAsync<Exception>(async () => await context.Runs.QueryRunsAsync(new RunQuery()));
    }

    [Fact]
    public async Task Run_recording_disables_itself_instead_of_failing_the_run()
    {
        var schemaName = PostgresTestContext.NewSchemaName();
        await using var context = await MigratedAsync(schemaName);

        await _container.StopAsync();

        var runId = Guid.NewGuid();
        // An explicit tenant, so the tag assertion below proves the counter carries
        // the RUN's own tenant rather than the ambient one.
        var run = TestData.Run(runId) with { TenantId = "tenant-outage" };

        using var probe = new MetricProbe();

        var writer = new RunEventWriter(
            context.Runs,
            new TraconRunRecordingOptions(),
            NullLogger.Instance,
            runId,
            probe.Metrics);

        // No throw: the run would continue past this point in production.
        await writer.StartAsync(run, "the user's question");
        var appended = await writer.AppendAsync(new RunEventDraft(RunEventType.MessageDelta) { Text = "delta" });
        await writer.CompleteAsync(RunStatus.Completed);

        // The event is still PRODUCED for the client; only persistence stopped.
        appended.ShouldNotBeNull();
        writer.IsDisabled.ShouldBeTrue("the writer must record that it gave up, not pretend it wrote.");

        // 🚨 The half that makes the loss visible. Without it this test proves the
        // run survived and nothing else: a silently dropped run record would pass
        // every assertion above. Three writes were ATTEMPTED (start, event, close)
        // and exactly ONE measurement is expected — the writer disables itself after
        // the first failure, so the counter reports runs that lost their record
        // rather than exceptions the writer saw.
        var failures = probe.TagsFor(TraconDiagnostics.RunRecordingFailureCounterName);

        failures.Count.ShouldBe(
            1,
            "an outage costs a run its record once; counting each swallowed exception " +
            "would scale the alarm with the run's length instead of its loss.");

        failures[0][TraconDiagnostics.Tags.RecordingStage].ShouldBe("start");
        failures[0][TraconDiagnostics.Tags.TenantId].ShouldBe(run.TenantId);
    }

    [Fact]
    public async Task A_worker_process_survives_the_outage_and_the_job_is_not_lost()
    {
        var schemaName = PostgresTestContext.NewSchemaName();
        await using var context = await MigratedAsync(schemaName);

        var job = await context.Jobs.EnqueueAsync(
            TestData.Job() with { HandlerKey = WorkerHarnessContract.HandlerKey },
            ["only-item"]);

        await using var worker = await WorkerProcessHost.StartAsync(new WorkerProcessOptions
        {
            Name = "worker-outage",
            ConnectionString = _container.GetConnectionString(),
            SchemaName = schemaName,
            ExecutionLogPath = LogPath,
            LeaseDuration = TimeSpan.FromSeconds(30),
            PollInterval = TimeSpan.FromMilliseconds(250),
            WorkDuration = TimeSpan.FromMinutes(5),
        });

        var failedTicksBefore = FailedTicks(worker.Output);

        await _container.StopAsync();

        // Several poll intervals with no database at all. Every tick fails.
        // A fixed three seconds stood here, and a stalled worker
        // could spend them without a single tick - the claim below would then
        // pass untested. The worker logs every failed tick; three of them
        // after the stop are the several intervals the claim is about.
        await WaitUntil.TrueAsync(
            () => worker.HasExited || FailedTicks(worker.Output) >= failedTicksBefore + 3,
            "three queue ticks to fail against the stopped database");

        worker.HasExited.ShouldBeFalse(
            $"a failed queue tick must not take the process down.{Environment.NewLine}{worker.Output}");

        await StartOnAPortThatReachesTheDatabaseAsync();

        // 🚨 The claim is deliberately narrow. The worker very likely leased the
        // job in the 250 ms before the database went away, so asserting
        // "still Pending" would be asserting a race. What IS true, and what an
        // operator needs, is that the row survived and nothing was reported as
        // finished: the outage cost the in-flight attempt, not the job.
        await using var recovered = PostgresTestContext.Create(_container.GetConnectionString(), schemaName);
        var afterOutage = await WaitForAsync(recovered, job, TimeSpan.FromSeconds(30));

        afterOutage.ShouldNotBeNull();
        afterOutage.Status.ShouldNotBe(JobStatus.Completed);
        afterOutage.Status.ShouldNotBe(JobStatus.Failed);
        afterOutage.DoneItems.ShouldBe(0);
        afterOutage.FailedItems.ShouldBe(0);
    }

    private async Task<PostgresTestContext> MigratedAsync(string schemaName)
    {
        var context = PostgresTestContext.Create(_container.GetConnectionString(), schemaName);

        try
        {
            await context.Migrations.ApplyAsync();

            return context;
        }
        catch
        {
            await context.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Starts the stopped container again, on a published port that reaches PostgreSQL.
    /// </summary>
    /// <remarks>
    /// Docker gives a restarted container a NEW host port, and it picks the port without knowing what listens on the
    /// loopback address of this machine. When a local process already holds that port there, a connection to it
    /// reaches that process and not the database: a local web server answered the PostgreSQL handshake with the first
    /// byte of an HTTP reply for the whole wait, and the test failed with nothing wrong in the worker. A port that
    /// answers in another protocol never becomes the database, so the container draws another one.
    /// </remarks>
    private async Task StartOnAPortThatReachesTheDatabaseAsync()
    {
        const int Draws = 4;

        for (var draw = 1; ; draw++)
        {
            await _container.StartAsync();

            if (!await AnotherProcessAnswersAsync(_container.GetConnectionString()))
            {
                return;
            }

            if (draw == Draws)
            {
                throw new InvalidOperationException(
                    $"Docker published the database on a port another local process answers, {Draws} times in a row.");
            }

            await _container.StopAsync();
        }
    }

    private static async Task<bool> AnotherProcessAnswersAsync(string connectionString)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();

            return false;
        }
        catch (NpgsqlException exception) when (exception.Message.Contains("unknown response", StringComparison.Ordinal))
        {
            // The peer spoke, and not PostgreSQL: the handshake got a byte no server of this protocol sends.
            return true;
        }
        catch (Exception exception) when (exception is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException)
        {
            // Refused or still starting: that is the database itself, and the caller's wait covers it.
            return false;
        }
    }

    private static int FailedTicks(string output)
    {
        const string FailedTick = "The schedule-dispatch tick failed.";
        var count = 0;

        for (var at = output.IndexOf(FailedTick, StringComparison.Ordinal); at >= 0; at = output.IndexOf(FailedTick, at + FailedTick.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static async Task<JobRecord?> WaitForAsync(PostgresTestContext context, JobRecord job, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        Exception? last = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                return await context.Jobs.GetAsync(job.TenantId, job.Id);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The container is up but PostgreSQL may still be starting.
                last = exception;
                await Task.Delay(200); // delay: retry
            }
        }

        throw new TimeoutException($"The database did not come back within {timeout}.", last);
    }
}
