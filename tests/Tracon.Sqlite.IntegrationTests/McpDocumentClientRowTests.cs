using Tracon.Sqlite.IntegrationTests.Infrastructure;

namespace Tracon.Sqlite.IntegrationTests;

/// <summary>
/// What a build that does not know the client registration column reads from a document client's row. It reads the
/// client id column alone; an empty one would make its MCP SDK register a client dynamically and keep the client
/// secret that returns, so the column is never empty for such a row.
/// </summary>
/// <remarks>The three SQL providers write the row through the same store.</remarks>
public sealed class McpDocumentClientRowTests(SqliteFixture fixture)
{
    [Fact]
    public async Task A_document_client_row_keeps_a_client_id_an_older_build_can_read()
    {
        await using var context = await SqliteTestContext.CreateAsync(fixture);

        var saved = await context.McpServers.SaveAsync(new McpServerDefinition
        {
            Id = Guid.NewGuid(),
            TenantId = "default",
            Name = "documented",
            Endpoint = new Uri("https://mcp.example.com/mcp"),
            OAuthEnabled = true,
            OAuthClientRegistration = McpOAuthClientRegistration.ClientMetadataDocument,
        });

        var column = await context.ScalarAsync<string>(
            $"SELECT oauth_client_id FROM {context.TablePrefix}mcp_servers WHERE name = 'documented';");

        column.ShouldBe("tracon:client-id-metadata-document");
        saved.OAuthClientId.ShouldBeNull();
        (await context.McpServers.GetAsync("default", "documented")).ShouldNotBeNull().OAuthClientId.ShouldBeNull();
    }
}
