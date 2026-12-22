using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Tracon;

/// <summary>How a knowledge search ranks the chunks of a collection.</summary>
[Description("How a knowledge search ranks the chunks of a collection.")]
[JsonConverter(typeof(JsonStringEnumConverter<KnowledgeSearchMode>))]
public enum KnowledgeSearchMode
{
    /// <summary>By the cosine distance between the query's embedding and each chunk's embedding.</summary>
    Vector = 0,

    /// <summary>
    /// By a fusion of the vector ranking and a keyword ranking of the query text, so a chunk that
    /// holds an exact code or number is found even when its embedding is far from the query. It
    /// needs a store that declares <see cref="IVectorSearchStore.SupportsKeywordSearch"/>.
    /// </summary>
    Hybrid = 1,
}
