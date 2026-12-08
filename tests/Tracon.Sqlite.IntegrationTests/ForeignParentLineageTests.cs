using Tracon.Sqlite.IntegrationTests.Infrastructure;

namespace Tracon.Sqlite.IntegrationTests;

/// <summary>
/// A parent or a root of another tenant never reaches a run's row, on SQLite.
/// </summary>
/// <remarks>The scenarios live in <see cref="ForeignParentLineageScenario"/>, which the other two SQL providers run too.</remarks>
/// <param name="schema">The table prefix shared by the tests of this class.</param>
public sealed class ForeignParentLineageTests(SqliteSchemaFixture schema)
    : ForeignParentLineageScenario, IClassFixture<SqliteSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask ResetAsync() => await schema.ResetAsync();

    /// <inheritdoc />
    protected override void UseStore(ITraconBuilder tracon)
        => tracon.UseSqlite(options =>
            {
                options.ConnectionString = schema.Context.Options.ConnectionString;
                options.TablePrefix = schema.Context.TablePrefix;
                options.AutoApplyMigrations = false;
            });
}
