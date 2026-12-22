namespace Tracon;

/// <summary>
/// The unit <see cref="TraconKnowledgeOptions.ChunkSize"/> and
/// <see cref="TraconKnowledgeOptions.ChunkOverlap"/> are counted in.
/// </summary>
public enum KnowledgeChunkUnit
{
    /// <summary>UTF-16 characters, as .NET counts a string's length.</summary>
    Characters = 0,

    /// <summary>
    /// Tokens, counted with the <c>o200k_base</c> encoding. The count is an estimate: the
    /// embedding provider may count the same text differently.
    /// </summary>
    Tokens = 1,
}
