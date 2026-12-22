using System.Reflection;
using Tracon.Testing.Contracts;
using Tracon.Testing.Contracts.Knowledge;
using ConnectorStore = CommunityToolkit.VectorData.InMemory.InMemoryVectorStore;
using InMemoryVectorStore = Tracon.Tests.Common.InMemoryVectorStore;

namespace Tracon.Core.UnitTests.Knowledge;

/// <summary>
/// The vector search store contract against the <c>VectorData</c> store over the in-memory double. The double runs the
/// filters it is given; a real connector's translation of them is proved against PostgreSQL.
/// </summary>
public sealed class VectorDataKnowledgeStoreContractTests : VectorSearchStoreContract
{
    private readonly InMemoryVectorStore _store = new();

    protected override ValueTask<IVectorSearchStore> CreateStoreAsync(int dimensions)
        => new(new VectorDataKnowledgeStore(_store, dimensions, new TraconVectorDataKnowledgeOptions()));

    protected override ValueTask OnDisposeAsync()
    {
        _store.Dispose();

        return default;
    }

    [Fact]
    public void Every_knowledge_contract_class_has_a_derived_test_in_this_project()
        => ContractCoverage.MissingDerivedTypes(Assembly.GetExecutingAssembly(), ContractCoverage.KnowledgeContracts)
            .ShouldBeEmpty();
}

/// <summary>
/// The same contract over a connector that offers keyword hybrid search and the cosine distance function, so the hybrid
/// scenarios run and the distance conversion of the other function is covered.
/// </summary>
public sealed class VectorDataKnowledgeStoreHybridContractTests : VectorSearchStoreContract
{
    private readonly InMemoryVectorStore _store = new() { HybridSearch = true };

    protected override bool SupportsMaxDistanceWithKeywordSearch => false;

    protected override ValueTask<IVectorSearchStore> CreateStoreAsync(int dimensions)
        => new(new VectorDataKnowledgeStore(
            _store,
            dimensions,
            new TraconVectorDataKnowledgeOptions { Distance = VectorDataKnowledgeDistance.CosineDistance }));

    protected override ValueTask OnDisposeAsync()
    {
        _store.Dispose();

        return default;
    }
}

/// <summary>The contract over a published connector, the maintained in-memory one.</summary>
public sealed class VectorDataKnowledgeStoreInMemoryConnectorTests : VectorSearchStoreContract
{
    private readonly ConnectorStore _store = new();

    protected override bool SupportsMaxDistanceWithKeywordSearch => false;

    [Fact]
    public void The_connector_offers_no_keyword_search()
        => Store.SupportsKeywordSearch.ShouldBeFalse();

    protected override ValueTask<IVectorSearchStore> CreateStoreAsync(int dimensions)
        => new(new VectorDataKnowledgeStore(_store, dimensions, new TraconVectorDataKnowledgeOptions()));

    protected override ValueTask OnDisposeAsync()
    {
        _store.Dispose();

        return default;
    }
}
