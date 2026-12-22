namespace Tracon;

/// <summary>
/// The distance function the knowledge collection of a <c>VectorData</c> store is created with. Both rank by cosine;
/// they differ in the number the connector reports, and not every connector supports both.
/// </summary>
/// <remarks>
/// A collection is created with one function. Changing it means creating the collection again and uploading its
/// documents again.
/// </remarks>
public enum VectorDataKnowledgeDistance
{
    /// <summary>The store reports the cosine similarity of two vectors: larger is closer.</summary>
    CosineSimilarity = 0,

    /// <summary>The store reports the cosine distance of two vectors: smaller is closer.</summary>
    CosineDistance = 1,
}
