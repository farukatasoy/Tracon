using Tracon.Sqlite.IntegrationTests.Infrastructure;

namespace Tracon.Sqlite.IntegrationTests;

/// <summary>
/// The retention target that erases what a workflow's agent steps kept under the workflow's session, on SQLite.
/// </summary>
/// <remarks>The scenarios live in <see cref="WorkflowSessionRetentionContract"/>, which the other two SQL providers run too.</remarks>
/// <param name="schema">The table prefix shared by the tests of this class.</param>
public sealed class WorkflowSessionRetentionTests(SqliteSchemaFixture schema)
    : WorkflowSessionRetentionContract, IClassFixture<SqliteSchemaFixture>
{
    /// <inheritdoc />
    internal override async ValueTask<SqlStoreContext> OpenAsync()
    {
        await schema.ResetAsync();

        return schema.Context.StoreContext;
    }
}
