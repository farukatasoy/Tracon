using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Produces the <c>search_knowledge</c> tool.
/// </summary>
/// <remarks>
/// the code-only tools rule is preserved: the tool is defined here, in code; <see cref="AgentDefinitionCompiler"/>
/// binds this tool only while <see cref="MemorySettings.EnableVectorSearch"/> is
/// on, and it cannot be written from the interface.
/// </remarks>
internal static class VectorSearchToolFactory
{
    /// <summary>The name of the tool the model calls.</summary>
    public const string ToolName = "search_knowledge";

    /// <summary>Builds a <c>search_knowledge</c> tool that looks at a specific collection.</summary>
    /// <param name="store">The vector store.</param>
    /// <param name="embeddings">The embedding generator.</param>
    /// <param name="tenantId">
    /// The tenant the query runs for. Resolved at compile time (see
    /// <see cref="AgentDefinitionCompiler"/>); it does NOT RE-READ an ambient
    /// context at tool-call time — a compiled agent is bound to a single definition.
    /// </param>
    /// <param name="collection">The collection name to search.</param>
    /// <param name="maxResults">The maximum number of results to return.</param>
    /// <param name="mode">
    /// How the search ranks. <see cref="KnowledgeSearchMode.Hybrid"/> passes the query text to the store, which the
    /// compiler has checked can use it.
    /// </param>
    /// <param name="access">The tenant's provider checks the query passes before it is embedded.</param>
    /// <param name="usageMeter">Counts the tokens the query embeds into the run that made the call.</param>
    /// <returns>The tool the model can call.</returns>
    public static AIFunction Create(
        IVectorSearchStore store,
        IEmbeddingGenerator<string, Embedding<float>> embeddings,
        string tenantId,
        string collection,
        int maxResults,
        KnowledgeSearchMode mode,
        EmbeddingProviderAccess access,
        EmbeddingUsageMeter usageMeter)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(usageMeter);

        var body = new VectorSearchToolBody(store, embeddings, tenantId, collection, maxResults, mode, access, usageMeter);

        return AIFunctionFactory.Create(
            body.SearchKnowledgeAsync,
            name: ToolName,
            description: "Performs a semantic search over the knowledge base. Returns " +
                         "semantically close chunks even without a keyword match.");
    }

    private sealed class VectorSearchToolBody(
        IVectorSearchStore store,
        IEmbeddingGenerator<string, Embedding<float>> embeddings,
        string tenantId,
        string collection,
        int maxResults,
        KnowledgeSearchMode mode,
        EmbeddingProviderAccess access,
        EmbeddingUsageMeter usageMeter)
    {
        [Description("Performs a semantic search over the knowledge base.")]
        public async Task<IReadOnlyList<VectorSearchToolResult>> SearchKnowledgeAsync(
            [Description("The natural-language query to search for.")] string query,
            CancellationToken cancellationToken)
        {
            // The query is the tenant's text: its provider checks run first. The
            // policy is read on every call, so a policy saved after the agent was
            // compiled stops the next search.
            await access.EnsureAllowedAsync(tenantId, cancellationToken).ConfigureAwait(false);

            var generated = await embeddings.GenerateAsync([query], options: null, cancellationToken)
                .ConfigureAwait(false);

            // The tokens are spent the moment the provider answers: they are counted before the search, so a
            // store that fails still leaves them in the run. They are the run's tokens on the embedding's own
            // model -- its usage, cost, budget and quota -- and not a line of this call: an item with no amount
            // there would be counted as an unsummed non-token item.
            usageMeter.Record(generated.Usage);

            var hits = await store.SearchAsync(
                new VectorSearchRequest
                {
                    TenantId = tenantId,
                    Collection = collection,
                    QueryEmbedding = generated[0].Vector,
                    QueryText = mode == KnowledgeSearchMode.Hybrid ? query : null,
                    Top = maxResults,
                },
                cancellationToken).ConfigureAwait(false);

            return hits
                .Select(static hit => new VectorSearchToolResult(hit.SourceId, hit.ChunkIndex, hit.Content, hit.Distance))
                .ToArray();
        }
    }
}

/// <summary>A single result of a <c>search_knowledge</c> tool call.</summary>
/// <param name="SourceId">The identity of the source the chunk belongs to.</param>
/// <param name="ChunkIndex">The sequence number within the source.</param>
/// <param name="Content">The chunk's text.</param>
/// <param name="Distance">The cosine distance. A smaller value means closer.</param>
internal sealed record VectorSearchToolResult(string SourceId, int ChunkIndex, string Content, double Distance);
