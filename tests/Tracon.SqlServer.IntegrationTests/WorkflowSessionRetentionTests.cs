using Tracon.SqlServer.IntegrationTests.Infrastructure;

namespace Tracon.SqlServer.IntegrationTests;

/// <summary>
/// The retention target that erases what a workflow's agent steps kept under the workflow's session, on SQL Server.
/// </summary>
/// <remarks>The scenarios live in <see cref="WorkflowSessionRetentionContract"/>, which the other two SQL providers run too.</remarks>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class WorkflowSessionRetentionTests(SqlServerSchemaFixture schema)
    : WorkflowSessionRetentionContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    internal override async ValueTask<SqlStoreContext> OpenAsync()
    {
        await schema.ResetAsync();

        return schema.Context.StoreContext;
    }
}
