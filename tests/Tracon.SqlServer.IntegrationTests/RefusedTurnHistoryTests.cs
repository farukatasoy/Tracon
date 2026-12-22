using Tracon.SqlServer.IntegrationTests.Infrastructure;

namespace Tracon.SqlServer.IntegrationTests;

/// <summary>What a refused turn leaves in the chat history, on SQL Server.</summary>
/// <remarks>The scenario lives in <see cref="RefusedTurnHistoryContract"/>, which the other two SQL providers run too.</remarks>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class RefusedTurnHistoryTests(SqlServerSchemaFixture schema)
    : RefusedTurnHistoryContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    internal override async ValueTask<SqlStoreContext> OpenAsync()
    {
        await schema.ResetAsync();

        return schema.Context.StoreContext;
    }
}
