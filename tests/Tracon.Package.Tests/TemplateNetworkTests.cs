using System.Net;
using System.Net.Sockets;
using Tracon.Package.Tests.Infrastructure;

namespace Tracon.Package.Tests;

/// <summary>
/// Generating a project must not depend on the network. After <c>dotnet new</c>
/// has written the project it asks the package source whether the template has
/// a newer version, and it does not exit until the source answers. A source that
/// accepts the connection and stays silent keeps the command alive: the project
/// is on disk, the output says so, and the test that generated it fails on its
/// timeout two minutes later.
/// </summary>
public sealed class TemplateNetworkTests(TemplateFixture fixture)
{
    [Fact]
    public async Task Generating_a_project_opens_no_network_connection()
    {
        using var dir = new TempDirectory();

        // A proxy that accepts and never answers: any request the command makes
        // lands here instead of on the real package source.
        using var silentProxy = new TcpListener(IPAddress.Loopback, 0);
        silentProxy.Start();
        var address = $"http://127.0.0.1:{((IPEndPoint)silentProxy.LocalEndpoint).Port}";
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HTTPS_PROXY"] = address,
            ["HTTP_PROXY"] = address,
            ["ALL_PROXY"] = address,
            ["NO_PROXY"] = "",
        };

        using var stopListening = new CancellationTokenSource();
        var connection = silentProxy.AcceptTcpClientAsync(stopListening.Token).AsTask();
        var generation = fixture.NewAsync("Offline.Agent", dir.Path, environment: environment);

        var first = await Task.WhenAny(generation, connection);

        if (first == connection)
        {
            // Closing the connection fails the request, so the command exits
            // now instead of on its timeout.
            (await connection).Dispose();
            silentProxy.Stop();
            var late = await generation;
            Assert.Fail($"'dotnet new tracon-api' opened a network connection after it wrote the project.{Environment.NewLine}{late.Combined}");
        }

        await stopListening.CancelAsync();
        var result = await generation;
        result.ExitCode.ShouldBe(0, result.Combined);
        File.Exists(Path.Combine(dir.Path, "Offline.Agent.csproj")).ShouldBeTrue();
    }
}
