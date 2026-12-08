using Tracon.PostgreSql.IntegrationTests.Infrastructure;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>
/// A parent or a root of another tenant never reaches a run's row, on PostgreSQL.
/// </summary>
/// <remarks>The scenarios live in <see cref="ForeignParentLineageScenario"/>, which the other two SQL providers run too.</remarks>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class ForeignParentLineageTests(PostgresSchemaFixture schema)
    : ForeignParentLineageScenario, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask ResetAsync() => await schema.ResetAsync();

    /// <inheritdoc />
    protected override void UseStore(ITraconBuilder tracon)
        => tracon.UsePostgreSql(options =>
            {
                options.ConnectionString = schema.Context.Options.ConnectionString;
                options.SchemaName = schema.Context.SchemaName;
                options.AutoApplyMigrations = false;
            });
}
