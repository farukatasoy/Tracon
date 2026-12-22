namespace Tracon;

/// <summary>Settings of the knowledge base in a <c>VectorData</c> store, set with <c>UseVectorDataKnowledgeStore</c>.</summary>
/// <remarks>
/// The embedding size is <see cref="TraconKnowledgeOptions.Dimensions"/>: a second setting would let the two disagree.
/// </remarks>
public sealed class TraconVectorDataKnowledgeOptions
{
    /// <summary>
    /// The name of the collection that holds every chunk of every tenant and knowledge collection. The default is
    /// <c>tracon_knowledge</c>.
    /// </summary>
    /// <remarks>
    /// The tenant and the knowledge collection are fields of each record, not part of the name. Do not give this name to
    /// another collection of the same store, such as the one conversation memory writes to.
    /// </remarks>
    public string CollectionName { get; set; } = "tracon_knowledge";

    /// <summary>
    /// The distance function the collection is created with. The default is
    /// <see cref="VectorDataKnowledgeDistance.CosineSimilarity"/>.
    /// </summary>
    public VectorDataKnowledgeDistance Distance { get; set; } = VectorDataKnowledgeDistance.CosineSimilarity;
}
