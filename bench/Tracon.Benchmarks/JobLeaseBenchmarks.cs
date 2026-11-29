using System.Globalization;
using BenchmarkDotNet.Attributes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tracon.Benchmarks;

/// <summary>
/// Measures the allocation of leasing one job, with no per-tenant ceiling, with one and with two: the statement a worker
/// runs on every poll of every lane.
/// </summary>
/// <remarks>
/// <para>
/// Each call leases the oldest eligible job and gives it back (<see cref="IJobStore.ReleaseInterruptedAsync"/>), so the queue
/// is the same for the next call. The release is the same in the three, and what differs between them is the lease: the
/// ceiling rows a request carries, and the parameters that bind them. The queue holds 1,500 ready jobs of 50 tenants and three
/// handler keys, with 120 leases held, so several tenants stand at a ceiling of two.
/// </para>
/// <para>
/// Measured on SQLite, not PostgreSQL or SQL Server: no Docker dependency, and the allocation on the managed side is command
/// setup, parameter binding and row reading. The time the statements take on the two servers is not a number this gate
/// compares; it was measured once, against a database server, when the statement was written.
/// </para>
/// </remarks>
[MemoryDiagnoser]
public class JobLeaseBenchmarks : IDisposable
{
    private const int ReadyJobCount = 1_500;
    private const int TenantCount = 50;
    private const int HeldLeaseCount = 120;

    private static readonly JobTenantCap WorkflowCap = new()
    {
        HandlerKeys = [JobHandlerKeys.WorkflowRun, JobHandlerKeys.Workflow],
        MaxLeasedPerTenant = 2,
    };

    private static readonly JobTenantCap AgentCap = new()
    {
        HandlerKeys = [JobHandlerKeys.AgentBatch, JobHandlerKeys.AgentRun],
        MaxLeasedPerTenant = 2,
    };

    private string _databasePath = null!;
    private SqliteDataSource _dataSource = null!;
    private SqlStoreContext _context = null!;
    private SqlJobStore _store = null!;
    private JobLeaseRequest _noCap = null!;
    private JobLeaseRequest _oneCap = null!;
    private JobLeaseRequest _twoCaps = null!;

    [GlobalSetup]
    public void Setup()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"tracon-bench-lease-{Guid.NewGuid():N}.db");
        _dataSource = new SqliteDataSource($"Data Source={_databasePath}");

        var tablePrefix = "bench_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..12] + "_";

        _context = new SqlStoreContext
        {
            DataSource = _dataSource,
            Dialect = new SqliteDialect(tablePrefix),
            CommandTimeoutSeconds = 30,
            ProviderName = "SQLite",
        };

        new MigrationRunner(_context, NullLogger<MigrationRunner>.Instance).ApplyAsync().AsTask().GetAwaiter().GetResult();

        _store = new SqlJobStore(_context);

        string[] keys = [JobHandlerKeys.WorkflowRun, JobHandlerKeys.AgentBatch, JobHandlerKeys.WebhookDelivery];
        var now = DateTimeOffset.UtcNow;

        for (var index = 0; index < ReadyJobCount; index++)
        {
            _store.EnqueueAsync(
                new JobRecord
                {
                    Id = Guid.NewGuid(),
                    TenantId = $"tenant-{index % TenantCount:D2}",
                    HandlerKey = keys[index % keys.Length],
                    TargetName = "bench",
                    Status = JobStatus.Pending,
                    ScheduledFor = now.AddSeconds(-(ReadyJobCount - index) - 60),
                    CreatedAt = now,
                },
                []).AsTask().GetAwaiter().GetResult();
        }

        // Leases that stay held: the oldest jobs, so some tenants are already at a ceiling of two.
        for (var held = 0; held < HeldLeaseCount; held++)
        {
            _store.LeaseAsync(new JobLeaseRequest { Owner = "holder", LeaseDuration = TimeSpan.FromHours(1) }).AsTask().GetAwaiter().GetResult();
        }

        _noCap = new JobLeaseRequest { Owner = "bench", LeaseDuration = TimeSpan.FromHours(1) };
        _oneCap = _noCap with { TenantCaps = [WorkflowCap] };
        _twoCaps = _noCap with { TenantCaps = [WorkflowCap, AgentCap] };
    }

    [GlobalCleanup]
    public void Cleanup() => Dispose();

    /// <summary>Satisfies CA1001 (the class owns <see cref="SqlStoreContext"/>, which owns the data source); BenchmarkDotNet itself calls <see cref="Cleanup"/>, not this.</summary>
    public void Dispose()
    {
        _context?.Dispose();
        SqliteConnection.ClearAllPools();

        if (_databasePath is not null)
        {
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(_databasePath)!, Path.GetFileName(_databasePath) + "*"))
            {
                File.Delete(file);
            }
        }

        GC.SuppressFinalize(this);
    }

    [Benchmark(Baseline = true)]
    public Task<bool> LeaseWithNoCeiling() => LeaseAndGiveBackAsync(_noCap);

    [Benchmark]
    public Task<bool> LeaseWithOneCeiling() => LeaseAndGiveBackAsync(_oneCap);

    [Benchmark]
    public Task<bool> LeaseWithTwoCeilings() => LeaseAndGiveBackAsync(_twoCaps);

    private async Task<bool> LeaseAndGiveBackAsync(JobLeaseRequest request)
    {
        var leased = await _store.LeaseAsync(request).ConfigureAwait(false);

        return leased is not null && await _store.ReleaseInterruptedAsync(JobLease.Of(leased)).ConfigureAwait(false);
    }
}
