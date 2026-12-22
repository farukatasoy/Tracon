namespace Tracon;

/// <summary>
/// The sentence for a hybrid search on a store without keyword search. The search endpoint, the knowledge service
/// and the agent compiler refuse with it, so each names the setting.
/// </summary>
internal static class KnowledgeSearchRefusal
{
    /// <summary>What is wrong and what to do about it.</summary>
    public const string Message =
        "Hybrid search is asked for (Tracon:Knowledge:SearchMode, or the mode of the search request), but the vector " +
        "search store does not support keyword search. Use the PostgreSQL store, implement " +
        "IVectorSearchStore.SupportsKeywordSearch in your own store, or set the mode to Vector.";
}
