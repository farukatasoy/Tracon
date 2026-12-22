using Tracon.Sqlite.IntegrationTests.Infrastructure;

namespace Tracon.Sqlite.IntegrationTests;

/// <summary>What a refused turn leaves in the chat history, on SQLite.</summary>
/// <remarks>The scenario lives in <see cref="RefusedTurnHistoryContract"/>, which the other two SQL providers run too.</remarks>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class RefusedTurnHistoryTests(SqliteSchemaFixture schema)
    : RefusedTurnHistoryContract, IClassFixture<SqliteSchemaFixture>
{
    /// <inheritdoc />
    internal override async ValueTask<SqlStoreContext> OpenAsync()
    {
        await schema.ResetAsync();

        return schema.Context.StoreContext;
    }
}
