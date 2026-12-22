using System.Buffers.Binary;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.VectorData;

namespace Tracon;

/// <summary>
/// The records of the knowledge collection in a host's vector store, the filters that find them, and their keys.
/// </summary>
/// <remarks>
/// <para>
/// The collection is persisted data: a changed field name, type or key derivation orphans what a host already wrote.
/// </para>
/// <para>
/// Every filter names the tenant and the knowledge collection, and uses only <c>==</c> and <c>&amp;&amp;</c>, the part of an
/// expression every connector translates.
/// </para>
/// </remarks>
internal static class VectorDataKnowledgeSchema
{
    /// <summary>The record field that holds the key.</summary>
    public const string KeyField = "Key";

    /// <summary>The record field that holds the tenant, in its canonical form.</summary>
    public const string TenantField = "TenantId";

    /// <summary>The record field that holds the knowledge collection.</summary>
    public const string CollectionField = "Collection";

    /// <summary>The record field that holds the source.</summary>
    public const string SourceField = "SourceId";

    /// <summary>The record field that holds the sequence number within the source.</summary>
    public const string ChunkIndexField = "ChunkIndex";

    /// <summary>
    /// The record field that is 1 on the chunk with the smallest index of its source and 0 on every other one, so a
    /// source can be listed once without reading every chunk.
    /// </summary>
    public const string HeadField = "Head";

    /// <summary>The record field that holds the text.</summary>
    public const string ContentField = "Content";

    /// <summary>The record field that holds the metadata, as JSON.</summary>
    public const string MetadataField = "Metadata";

    /// <summary>The record field that holds the write time, ISO 8601 in UTC.</summary>
    public const string CreatedAtField = "CreatedAt";

    /// <summary>The record field that holds the embedding.</summary>
    public const string EmbeddingField = "Embedding";

    /// <summary>Builds the definition of the knowledge collection.</summary>
    /// <param name="dimensions">The embedding size.</param>
    /// <param name="distanceFunction">A name of <see cref="DistanceFunction"/>.</param>
    /// <returns>The definition. It names no embedding generator: Tracon embeds, so it meters and prices the call.</returns>
    public static VectorStoreCollectionDefinition CreateDefinition(int dimensions, string distanceFunction)
        => new()
        {
            Properties =
            [
                new VectorStoreKeyProperty(KeyField, typeof(Guid)),
                new VectorStoreDataProperty(TenantField, typeof(string)) { IsIndexed = true },
                new VectorStoreDataProperty(CollectionField, typeof(string)) { IsIndexed = true },
                new VectorStoreDataProperty(SourceField, typeof(string)) { IsIndexed = true },
                new VectorStoreDataProperty(ChunkIndexField, typeof(int)) { IsIndexed = true },
                new VectorStoreDataProperty(HeadField, typeof(int)) { IsIndexed = true },
                new VectorStoreDataProperty(ContentField, typeof(string)) { IsFullTextIndexed = true },
                new VectorStoreDataProperty(MetadataField, typeof(string)),
                new VectorStoreDataProperty(CreatedAtField, typeof(string)) { IsIndexed = true },
                new VectorStoreVectorProperty(EmbeddingField, typeof(ReadOnlyMemory<float>), dimensions)
                {
                    DistanceFunction = distanceFunction,
                },
            ],
        };

    /// <summary>The records of one knowledge collection of one tenant.</summary>
    /// <param name="tenantId">The canonical tenant.</param>
    /// <param name="collection">The knowledge collection.</param>
    /// <returns>The filter.</returns>
    public static Expression<Func<Dictionary<string, object?>, bool>> InCollection(string tenantId, string collection)
        => record => (string?)record[TenantField] == tenantId && (string?)record[CollectionField] == collection;

    /// <summary>The records of one source of one tenant's knowledge collection.</summary>
    /// <param name="tenantId">The canonical tenant.</param>
    /// <param name="collection">The knowledge collection.</param>
    /// <param name="sourceId">The source.</param>
    /// <returns>The filter.</returns>
    public static Expression<Func<Dictionary<string, object?>, bool>> OfSource(string tenantId, string collection, string sourceId)
        => record => (string?)record[TenantField] == tenantId
            && (string?)record[CollectionField] == collection
            && (string?)record[SourceField] == sourceId;

    /// <summary>The head chunk of every source of one tenant's knowledge collection.</summary>
    /// <param name="tenantId">The canonical tenant.</param>
    /// <param name="collection">The knowledge collection.</param>
    /// <returns>The filter.</returns>
    public static Expression<Func<Dictionary<string, object?>, bool>> Heads(string tenantId, string collection)
        => record => (string?)record[TenantField] == tenantId
            && (string?)record[CollectionField] == collection
            && (int)record[HeadField]! == 1;

    /// <summary>
    /// The key of a chunk: the first 16 bytes of the SHA-256 of the tenant, the collection, the source and the chunk
    /// index, each text preceded by its length. The same chunk is written to the same record.
    /// </summary>
    /// <param name="tenantId">The canonical tenant.</param>
    /// <param name="collection">The knowledge collection.</param>
    /// <param name="sourceId">The source.</param>
    /// <param name="chunkIndex">The sequence number within the source.</param>
    /// <returns>The key.</returns>
    public static Guid Key(string tenantId, string collection, string sourceId, int chunkIndex)
    {
        using var buffer = new MemoryStream();
        Span<byte> number = stackalloc byte[sizeof(int)];

        foreach (var text in (ReadOnlySpan<string>)[tenantId, collection, sourceId])
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            BinaryPrimitives.WriteInt32LittleEndian(number, bytes.Length);
            buffer.Write(number);
            buffer.Write(bytes);
        }

        BinaryPrimitives.WriteInt32LittleEndian(number, chunkIndex);
        buffer.Write(number);

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(buffer.ToArray(), hash);

        return new Guid(hash[..16]);
    }
}
