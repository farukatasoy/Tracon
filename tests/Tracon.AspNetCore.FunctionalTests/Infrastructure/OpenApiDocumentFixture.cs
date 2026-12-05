using System.Text.Json;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// Shared read-only OpenAPI document fetched once from a default
/// <see cref="TraconTestHost"/> (<c>withOpenApi: true</c>).
/// </summary>
/// <remarks>
/// The generated OpenAPI document is an immutable JSON snapshot. Fetching it
/// once per test class avoids booting dozens of identical hosts and
/// regenerating the full schema graph on every read-only assertion.
/// </remarks>
public sealed class DefaultOpenApiDocumentFixture : IAsyncLifetime
{
    private JsonDocument? _parsed;

    /// <summary>The immutable root element of <c>GET /openapi/v1.json</c>.</summary>
    public JsonElement Document => _parsed?.RootElement ?? throw new InvalidOperationException("Fixture not initialized.");

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        await using var host = await TraconTestHost.StartAsync(withOpenApi: true);
        using var response = await host.Client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));
        response.EnsureSuccessStatusCode();
        _parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _parsed?.Dispose();
        _parsed = null;
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Shared read-only OpenAPI document fetched once from the full-surface host
/// (<see cref="OpenApiSnapshotTests.StartFullSurfaceHostAsync"/>).
/// </summary>
public sealed class FullSurfaceOpenApiDocumentFixture : IAsyncLifetime
{
    private JsonDocument? _parsed;

    /// <summary>The immutable root element of <c>GET /openapi/v1.json</c>.</summary>
    public JsonElement Document => _parsed?.RootElement ?? throw new InvalidOperationException("Fixture not initialized.");

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        await using var host = await OpenApiSnapshotTests.StartFullSurfaceHostAsync();
        using var response = await host.Client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));
        response.EnsureSuccessStatusCode();
        _parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _parsed?.Dispose();
        _parsed = null;
        return ValueTask.CompletedTask;
    }
}
