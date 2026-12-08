using Tracon.SqlServer.IntegrationTests.Infrastructure;

namespace Tracon.SqlServer.IntegrationTests;

/// <summary>
/// A parent or a root of another tenant never reaches a run's row, on SQL Server.
/// </summary>
/// <remarks>The scenarios live in <see cref="ForeignParentLineageScenario"/>, which the other two SQL providers run too.</remarks>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class ForeignParentLineageTests(SqlServerSchemaFixture schema)
    : ForeignParentLineageScenario, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask ResetAsync() => await schema.ResetAsync();

    /// <inheritdoc />
    protected override void UseStore(ITraconBuilder tracon)
        => tracon.UseSqlServer(options =>
            {
                options.ConnectionString = schema.Context.Options.ConnectionString;
                options.SchemaName = schema.Context.SchemaName;
                options.AutoApplyMigrations = false;
            });
}
