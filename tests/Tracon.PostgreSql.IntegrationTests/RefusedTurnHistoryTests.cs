using Tracon.PostgreSql.IntegrationTests.Infrastructure;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>What a refused turn leaves in the chat history, on PostgreSQL.</summary>
/// <remarks>The scenario lives in <see cref="RefusedTurnHistoryContract"/>, which the other two SQL providers run too.</remarks>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class RefusedTurnHistoryTests(PostgresSchemaFixture schema)
    : RefusedTurnHistoryContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    internal override async ValueTask<SqlStoreContext> OpenAsync()
    {
        await schema.ResetAsync();

        return schema.Context.StoreContext;
    }
}
