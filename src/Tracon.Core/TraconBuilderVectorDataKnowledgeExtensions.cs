using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Setup of the knowledge base in a <c>VectorData</c> store.</summary>
public static class TraconBuilderVectorDataKnowledgeExtensions
{
    /// <summary>
    /// Keeps the knowledge base (<c>search_knowledge</c>, <c>/api/knowledge/*</c>) in the host's
    /// <c>Microsoft.Extensions.VectorData.VectorStore</c> instead of the PostgreSQL knowledge tables.
    /// </summary>
    /// <param name="builder">The Tracon configuration chain.</param>
    /// <param name="configure">Sets <see cref="TraconVectorDataKnowledgeOptions"/>; the defaults suit a new collection.</param>
    /// <returns>The chain, for further configuration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// Register the connector's <c>VectorStore</c> and an
    /// <c>IEmbeddingGenerator&lt;string, Embedding&lt;float&gt;&gt;</c> in the service collection. Tracon embeds the
    /// text itself, so embedding calls keep their metering, pricing and tenant checks; the store only writes, searches,
    /// lists and deletes. The embedding size is <see cref="TraconKnowledgeOptions.Dimensions"/>. Without a registered
    /// <c>VectorStore</c>, the first use of the store fails and names the missing registration.
    /// </para>
    /// <para>
    /// It registers an <see cref="IVectorSearchStore"/>, so it also wins over the knowledge store of
    /// <c>UsePostgreSql()</c>. Your own <see cref="IVectorSearchStore"/> registration wins over it.
    /// </para>
    /// <para>
    /// One collection holds every tenant's chunks, filtered by tenant and knowledge collection on every call. The
    /// connector translates that filter, so every record read back is checked again and one outside it fails the call.
    /// Run <c>VectorSearchStoreContract</c> of <c>Tracon.Testing.Contracts.Xunit</c> against your connector before you
    /// rely on it.
    /// </para>
    /// <para>
    /// Hybrid search is available when the connector's collection implements
    /// <c>IKeywordHybridSearchable</c>; such a search takes no <see cref="VectorSearchRequest.MaxDistance"/>. A vector
    /// store has no transaction: an upload writes the new chunks first and then removes the old ones, and two processes
    /// that upload one source at the same moment can leave a mix of both. The retention of knowledge documents covers
    /// the PostgreSQL tables only, not this collection; the host logs a warning at startup when a rule for them exists.
    /// </para>
    /// <example>
    /// <code>
    /// builder.Services.AddSingleton&lt;Microsoft.Extensions.VectorData.VectorStore&gt;(
    ///     new CommunityToolkit.VectorData.PgVector.PostgresVectorStore(connectionString));
    /// builder.AddTracon()
    ///        .UseVectorDataKnowledgeStore(options =&gt; options.CollectionName = "tracon_knowledge");
    /// </code>
    /// </example>
    /// </remarks>
    public static ITraconBuilder UseVectorDataKnowledgeStore(
        this ITraconBuilder builder,
        Action<TraconVectorDataKnowledgeOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = builder.Services.AddOptions<TraconVectorDataKnowledgeOptions>().ValidateOnStart();

        if (configure is not null)
        {
            options.Configure(configure);
        }

        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<TraconVectorDataKnowledgeOptions>, TraconVectorDataKnowledgeOptionsValidator>());

        // Never a null factory result: a container other than Microsoft's refuses one.
        builder.Services.TryAddSingleton<IVectorSearchStore>(static provider => VectorDataKnowledgeStore.Create(provider));

        // A retention rule for knowledge documents reaches the PostgreSQL table only; a host that wrote one hears so at start.
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ITraconStartupCheck, KnowledgeRetentionGapWarningService>());

        return builder;
    }
}
