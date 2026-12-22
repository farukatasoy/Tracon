using Tracon.PostgreSql.IntegrationTests.Infrastructure;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>
/// <c>document_embeddings</c> is recognized as a retention target
/// (<see cref="RetentionTargets.DocumentEmbeddings"/>).
/// </summary>
public sealed class KnowledgeRetentionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private PostgresTestContext _context = null!;

    public async ValueTask InitializeAsync() => _context = await PostgresTestContext.CreateAsync(fixture);

    public async ValueTask DisposeAsync() => await _context.DisposeAsync();

    [Fact]
    public async Task Old_chunks_are_deleted_new_ones_remain()
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-30);

        await SeedChunkAsync("old", cutoff.AddDays(-5));
        await SeedChunkAsync("new", cutoff.AddDays(5));

        (await _context.RetentionData.CountOlderThanAsync(RetentionTargets.DocumentEmbeddings, tenantId: null, cutoff))
            .ShouldBe(1);

        var deleted = await _context.RetentionData.DeleteBatchAsync(
            RetentionTargets.DocumentEmbeddings, tenantId: null, cutoff, batchSize: 100);

        deleted.ShouldBe(1);

        var sources = await _context.Vectors.ListSourcesAsync("default", "kb");
        sources.ShouldBe(["new"]);

        // The keyword row of a deleted chunk goes with it.
        (await _context.ScalarAsync<long>($"SELECT count(*) FROM {_context.SchemaName}.document_embedding_terms;")).ShouldBe(1);
    }

    [Fact]
    public async Task Tenant_filter_deletes_only_that_tenants_rows()
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-30);

        await SeedChunkAsync("tenant-a-source", cutoff.AddDays(-5), tenantId: "tenant-a");
        await SeedChunkAsync("tenant-b-source", cutoff.AddDays(-5), tenantId: "tenant-b");

        var deleted = await _context.RetentionData.DeleteBatchAsync(
            RetentionTargets.DocumentEmbeddings, tenantId: "tenant-a", cutoff, batchSize: 100);

        deleted.ShouldBe(1);

        (await _context.Vectors.ListSourcesAsync("tenant-a", "kb")).ShouldBeEmpty();
        (await _context.Vectors.ListSourcesAsync("tenant-b", "kb")).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task An_archived_chunk_holds_every_column_of_its_row_and_is_deleted()
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
        await SeedChunkAsync("old", cutoff.AddDays(-5));

        var archived = new List<ArchiveRow>();
        var deleted = await _context.RetentionData.ArchiveBatchAsync(
            RetentionTargets.DocumentEmbeddings,
            tenantId: null,
            cutoff,
            batchSize: 100,
            (rows, _) =>
            {
                archived.AddRange(rows);
                return ValueTask.CompletedTask;
            });

        deleted.ShouldBe(1);

        var columns = new List<string>();

        await using (var command = _context.DataSource.CreateCommand(
            $"SELECT column_name FROM information_schema.columns WHERE table_schema = '{_context.SchemaName}' " +
            "AND table_name = 'document_embeddings' ORDER BY ordinal_position;"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(0));
            }
        }

        using var row = System.Text.Json.JsonDocument.Parse(archived.ShouldHaveSingleItem().Json);
        row.RootElement.EnumerateObject().Select(static property => property.Name).ToList().ShouldBe(columns);
        row.RootElement.GetProperty("content").GetString().ShouldBe("content");

        // The embedding goes out as the text pgvector reads back.
        row.RootElement.GetProperty("embedding").GetString().ShouldBe("[1,0,0]");
    }

    private async Task SeedChunkAsync(string sourceId, DateTimeOffset createdAt, string tenantId = "default")
    {
        var schema = _context.SchemaName;

        // The metadata column is not specified; 0001_vector's DEFAULT '{}'::jsonb kicks in.
        await _context.ExecuteAsync($"""
            INSERT INTO {schema}.document_embeddings
                (id, tenant_id, collection, source_id, chunk_index, content, embedding, created_at)
            VALUES
                (md5(random()::text || clock_timestamp()::text)::uuid, '{tenantId}', 'kb', '{sourceId}', 0, 'content',
                 '[1,0,0]'::vector, '{createdAt:O}');
            """);
    }
}
