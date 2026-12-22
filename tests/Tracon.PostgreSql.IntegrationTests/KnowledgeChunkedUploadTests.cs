using Tracon.PostgreSql.IntegrationTests.Infrastructure;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>Chunks cut from raw text, written to the PostgreSQL store: every one of them must be a text the server takes.</summary>
public sealed class KnowledgeChunkedUploadTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Text_with_an_emoji_at_a_chunk_boundary_is_written()
    {
        await using var context = await PostgresTestContext.CreateAsync(fixture);
        var text = new string('a', 999) + "\U0001F600" + new string('b', 10);

        var chunks = TextChunker.Split(text, chunkSize: 1000, chunkOverlap: 100)
            .Select((content, index) => new VectorChunk { Index = index, Content = content, Embedding = new float[] { 1f, 0f, 0f } })
            .ToArray();

        await context.Vectors.UpsertAsync("default", "kb", "emoji", chunks);

        (await context.ScalarAsync<long>(
            $"SELECT count(*) FROM {context.SchemaName}.document_embeddings WHERE source_id = 'emoji';"))
            .ShouldBe(chunks.Length);
    }
}
