namespace Tracon;

/// <summary>Options for the knowledge base (semantic search).</summary>
/// <remarks>
/// Reads values from the <c>Tracon:Knowledge</c> configuration section. It does
/// not require a separate <c>Use...()</c> call, for the same reason as scheduling
/// and quotas. It becomes functional only when <see cref="IVectorSearchStore"/> and
/// <c>IEmbeddingGenerator</c> are registered.
/// </remarks>
public sealed class TraconKnowledgeOptions
{
    /// <summary>The configuration section name.</summary>
    public const string SectionName = "Tracon:Knowledge";

    /// <summary>
    /// The embedding dimensions. They are fixed with the schema. Changing them
    /// invalidates all embeddings.
    /// </summary>
    /// <remarks>
    /// The knowledge tables of PostgreSQL (<c>EnableKnowledge</c>) take at most 2000: the index over the vectors takes
    /// no more. A larger value is refused at startup. A <c>VectorData</c> store has the limit of its own index.
    /// </remarks>
    public int Dimensions { get; set; } = 1536;

    /// <summary>
    /// The longest chunk the server cuts uploaded text into, in the unit
    /// <see cref="ChunkUnit"/> selects. The default is 1000 (characters, unless
    /// <see cref="ChunkUnit"/> says otherwise; with <see cref="KnowledgeChunkUnit.Tokens"/>
    /// it means 1000 tokens).
    /// </summary>
    public int ChunkSize { get; set; } = 1000;

    /// <summary>
    /// The overlap between consecutive chunks, in the unit <see cref="ChunkUnit"/> selects.
    /// The default is 100. It must be less than <see cref="ChunkSize"/>.
    /// </summary>
    public int ChunkOverlap { get; set; } = 100;

    /// <summary>
    /// The unit of <see cref="ChunkSize"/> and <see cref="ChunkOverlap"/>. The default is
    /// <see cref="KnowledgeChunkUnit.Characters"/>.
    /// </summary>
    /// <remarks>
    /// Token counts are estimates made with the <c>o200k_base</c> encoding, so
    /// <see cref="ChunkSize"/> is a target for the embedding provider's limit, not a guarantee.
    /// A change applies to documents uploaded after it.
    /// </remarks>
    public KnowledgeChunkUnit ChunkUnit { get; set; }

    /// <summary>
    /// Whether uploaded text is first cut at Markdown headings, so that no chunk spans two
    /// sections. The default is <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// A heading is a line that starts with one to six <c>#</c> characters followed by a space
    /// (up to three leading spaces are allowed), outside a fenced code block. Each section is then
    /// split by <see cref="ChunkUnit"/>: the heading line stays in the first chunk of its section,
    /// and the overlap never reaches into another section.
    /// </remarks>
    public bool SplitOnMarkdownHeadings { get; set; }

    /// <summary>
    /// How a knowledge search ranks chunks. The default is
    /// <see cref="KnowledgeSearchMode.Vector"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="KnowledgeSearchMode.Hybrid"/> needs a store that declares
    /// <see cref="IVectorSearchStore.SupportsKeywordSearch"/> (the PostgreSQL store does, a
    /// <c>VectorData</c> store when its connector offers hybrid search). With a
    /// store that does not, an agent with semantic search does not compile and a search request is
    /// answered with <c>501</c>; the host never falls back to vector search in silence. A search
    /// request may choose its own mode, which is meant for comparing the two.
    /// </remarks>
    public KnowledgeSearchMode SearchMode { get; set; }

    /// <summary>The maximum number of results returned by the <c>search_knowledge</c> tool.</summary>
    public int MaxResults { get; set; } = 5;

    /// <summary>
    /// The name of the provider the registered embedding generator calls, as a
    /// tenant egress policy names it (for example <c>azure-openai</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every embedding call — a <c>search_knowledge</c> query, a knowledge search and
    /// a document upload — checks the tenant's egress policy against this name
    /// before the text leaves the process, and refuses a tenant that has its own
    /// credential for this provider: the generator was built with the setup key and
    /// cannot use the tenant's.
    /// </para>
    /// <para>
    /// When it is not set, the provider name the generator reports is used. That
    /// name does not always match a policy name: the OpenAI and the Azure OpenAI
    /// generators both report <c>openai</c>. When neither name is known, a tenant
    /// with an egress policy is refused, and a tenant without one is not.
    /// </para>
    /// </remarks>
    public string? EmbeddingProvider { get; set; }

    /// <summary>
    /// The name of the model the registered embedding generator calls, as the price table keys it
    /// (<c>Tracon:Pricing:{provider}:{model}</c>, or the provider's model catalog).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The tokens a <c>search_knowledge</c> query embeds are part of the run: they enter the run's
    /// usage, its token budget and the tenant's quota, and they are priced at this model under
    /// <see cref="EmbeddingProvider"/>, apart from the agent's own model.
    /// </para>
    /// <para>
    /// When it is not set, the default model the generator reports is used. That name does not
    /// always match a price key. When neither name is known, the tokens are still counted but carry
    /// no price, and a warning at startup names this setting.
    /// </para>
    /// </remarks>
    public string? EmbeddingModel { get; set; }
}
