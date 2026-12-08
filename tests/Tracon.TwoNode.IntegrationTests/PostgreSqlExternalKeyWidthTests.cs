using Tracon.TwoNode.IntegrationTests.Infrastructure;

namespace Tracon.TwoNode.IntegrationTests;

/// <summary>An approval and a workflow request whose ids are longer than 200 characters, on PostgreSQL.</summary>
/// <remarks>
/// The scenarios are in <see cref="ExternalKeyWidthAcceptanceContract"/>; see <see cref="TwoNodeAcceptanceSerial"/>
/// for why the class shares a collection and its server.
/// </remarks>
[Collection(TwoNodeAcceptanceSerial.Name)]
public sealed class PostgreSqlExternalKeyWidthTests(PostgreSqlTwoNodeServer server)
    : ExternalKeyWidthAcceptanceContract
{
    /// <inheritdoc />
    protected override TwoNodeDatabase NewDatabase() => server.NewDatabase();
}
