using Tracon.PostgreSql.IntegrationTests.Infrastructure;
using Tracon.Testing.Contracts.Knowledge;

namespace Tracon.PostgreSql.IntegrationTests.Contracts;

/// <summary>Runs the vector search store contract against the PostgreSQL store.</summary>
public sealed class PostgresVectorSearchStoreContractTests(PostgresSchemaFixture schema)
    : VectorSearchStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IVectorSearchStore> CreateStoreAsync(int dimensions)
    {
        dimensions.ShouldBe(PostgresTestContext.DefaultVectorDimensions);
        await schema.ResetAsync();
        return schema.Context.Vectors;
    }
}
