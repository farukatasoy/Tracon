using System.Data.Common;
using Tracon.SqlServer.IntegrationTests.Infrastructure;
using Tracon.Testing.Contracts.Storage;

namespace Tracon.SqlServer.IntegrationTests;

/// <summary>
/// A lease locks only the job it takes, so a lease that finds nothing does not make another worker's lease pass over a
/// ready job.
/// </summary>
/// <remarks>
/// <para>
/// A lease reads with <c>READPAST</c>: it passes over a row another statement holds. The lease statement used to read the
/// queue with <c>UPDLOCK</c>, which holds an update lock on every row the read touches until the statement ends, not only
/// on the row it takes: a row in another lane, a row of a tenant at its ceiling, every ready row the sort read before it
/// picked one. A worker that leased at that moment found no job although one was ready for it. The race was seen
/// between a worker that serves one lane and a worker that serves every lane.
/// </para>
/// <para>
/// The holder below runs the store's own lease statement inside a transaction that stays open, so whatever it leaves
/// locked stays locked while the store leases. The statement asks for a lane no job is in, so it takes nothing.
/// </para>
/// </remarks>
public sealed class JobLeaseLockTests(SqlServerSchemaFixture schema) : IClassFixture<SqlServerSchemaFixture>
{
    private const string LaneWithoutJobs = "media";

    [Fact]
    public async Task A_lease_that_takes_nothing_leaves_a_ready_job_to_another_lease()
        => await AssertReadyJobIsLeasedAsync(withCeiling: false);

    [Fact]
    public async Task A_lease_under_a_ceiling_that_takes_nothing_leaves_a_ready_job_to_another_lease()
        => await AssertReadyJobIsLeasedAsync(withCeiling: true);

    private async Task AssertReadyJobIsLeasedAsync(bool withCeiling)
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await schema.ResetAsync();
        var jobs = schema.Context.Jobs;
        var job = await jobs.EnqueueAsync(TestData.Job(), ["input"], cancellationToken);
        var context = schema.Context.StoreContext;

        await using var holder = await schema.Context.DataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await holder.BeginTransactionAsync(cancellationToken);

        await using (var lease = holder.CreateCommand())
        {
            lease.Transaction = transaction;
            lease.CommandText = withCeiling ? context.Sql.LeaseJobWithTenantCaps : context.Sql.LeaseJob;
            Add(lease, "owner", "holder");
            context.Dialect.AddLeaseWindow(lease, TimeProvider.System, TimeSpan.FromMinutes(1));
            context.Dialect.AddTextArray(lease, "lanes", [LaneWithoutJobs]);

            if (withCeiling)
            {
                Add(lease, "cap_rows", $$"""[{"k":"{{job.HandlerKey}}","g":0,"m":1}]""");
            }

            await using var reader = await lease.ExecuteReaderAsync(cancellationToken);
            Assert.False(await reader.ReadAsync(cancellationToken));
        }

        var leased = await jobs.LeaseAsync(
            new JobLeaseRequest
            {
                Owner = "worker",
                LeaseDuration = TimeSpan.FromMinutes(1),
                TenantCaps = withCeiling ? [new JobTenantCap { HandlerKeys = [job.HandlerKey], MaxLeasedPerTenant = 1 }] : null,
            },
            cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        Assert.Equal(job.Id, leased?.Id);

        await transaction.RollbackAsync(cancellationToken);
    }

    private static void Add(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
