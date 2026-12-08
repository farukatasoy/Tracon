using Tracon.TwoNode.IntegrationTests.Infrastructure;

namespace Tracon.TwoNode.IntegrationTests;

/// <summary>An approval and a workflow request whose ids are longer than 200 characters, on SQL Server.</summary>
/// <remarks>
/// The scenarios are in <see cref="ExternalKeyWidthAcceptanceContract"/>; see <see cref="TwoNodeAcceptanceSerial"/>
/// for why the class shares a collection and its server.
/// </remarks>
[Collection(TwoNodeAcceptanceSerial.Name)]
public sealed class SqlServerExternalKeyWidthTests(SqlServerTwoNodeServer server)
    : ExternalKeyWidthAcceptanceContract
{
    /// <inheritdoc />
    protected override TwoNodeDatabase NewDatabase() => server.NewDatabase();

    /// <inheritdoc />
    protected override int? ExternalKeyLimit => 400;
}
