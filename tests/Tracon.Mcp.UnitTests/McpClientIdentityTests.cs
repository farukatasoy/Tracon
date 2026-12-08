using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tracon.Mcp.UnitTests;

/// <summary>
/// The name an MCP connection reports to the server comes from the installation's identity: a server learns neither the
/// host application's assembly nor the library build.
/// </summary>
public sealed class McpClientIdentityTests
{
    [Fact]
    public void The_registered_options_carry_the_identity_name_and_a_neutral_version()
    {
        Resolve(name: null).ClientInfo.Name.ShouldBe("tracon");
        Resolve(name: null).ClientInfo.Version.ShouldBe("1.0.0");
        Resolve(name: "acme").ClientInfo.Name.ShouldBe("acme");

        var overridden = Resolve(name: "acme", clientName: "acme-agents", clientVersion: "4.2");

        overridden.ClientInfo.Name.ShouldBe("acme-agents");
        overridden.ClientInfo.Version.ShouldBe("4.2");
    }

    [Fact]
    public async Task A_connection_reports_the_identity_to_the_server()
    {
        await using var server = ScriptedMcpServer.Start((method, _, _, _) => Task.FromResult<string?>(
            string.Equals(method, "tools/list", StringComparison.Ordinal) ? "{\"tools\":[]}" : "{}"));

        var servers = new InMemoryMcpServerStore();

        await servers.SaveAsync(
            new McpServerDefinition { Id = Guid.NewGuid(), TenantId = "default", Name = "probe", Endpoint = server.Endpoint },
            TestContext.Current.CancellationToken);

        await using var catalog = new McpToolCatalog(
            servers,
            new InMemoryTenantStore(),
            new EmptyMcpConfiguration(),
            Options.Create(new TraconOptions()),
            Options.Create(Resolve(name: "acme")),
            NullLoggerFactory.Instance,
            new McpOAuthTokenCacheRegistry(),
            new AllowAllToolAuthorizationHandler(),
            McpToolPolicyTestGates.Open(),
            McpToolPolicyTestGates.NoApprovalPolicies(),
            NoOpToolArgumentsValidator.Instance,
            attribution: null,
            egressGuard: new EgressSocketGuard(static () => new EgressAddressPolicy(AllowPrivateNetworkTargets: true, AllowLoopback: true)));

        await catalog.RefreshAsync(TestContext.Current.CancellationToken);

        List<JsonNode> messages;

        lock (server.Requests)
        {
            messages = [.. server.Messages];
        }

        // The handshake carries the client's name: in `initialize` and, for the stateless revision, in every request's
        // metadata. Wherever the SDK puts it, it is the identity's, and the SDK's default (the entry assembly) is nowhere.
        var wire = string.Join('\n', messages.Select(static message => message.ToJsonString()));
        var named = messages
            .SelectMany(static message => Find(message, "clientInfo"))
            .ToList();

        named.ShouldNotBeEmpty(wire);
        named.ShouldAllBe(static info => info!["name"]!.GetValue<string>() == "acme" && info["version"]!.GetValue<string>() == "1.0.0", wire);
        wire.ShouldNotContain("testhost", Case.Insensitive);
        wire.ShouldNotContain("Tracon.Mcp", Case.Insensitive);
    }

    private static TraconMcpOptions Resolve(string? name, string? clientName = null, string? clientVersion = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Tracon:Identity:Name"] = name,
                ["Tracon:Identity:McpClientName"] = clientName,
                ["Tracon:Identity:McpClientVersion"] = clientVersion,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddTracon(configuration.GetSection(TraconOptions.SectionName))
            .UseMcp(configuration.GetSection(TraconMcpOptions.SectionName), configure: null);

        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<TraconMcpOptions>>().Value;
    }

    /// <summary>Every object stored under <paramref name="property"/> (bare or namespaced), at any depth.</summary>
    private static IEnumerable<JsonNode?> Find(JsonNode? node, string property)
    {
        if (node is JsonObject json)
        {
            foreach (var (key, value) in json)
            {
                // `clientInfo` in `initialize`, `io.modelcontextprotocol/clientInfo` in the stateless revision's metadata.
                if (string.Equals(key, property, StringComparison.Ordinal) || key.EndsWith("/" + property, StringComparison.Ordinal))
                {
                    yield return value;
                }

                foreach (var nested in Find(value, property))
                {
                    yield return nested;
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                foreach (var nested in Find(item, property))
                {
                    yield return nested;
                }
            }
        }
    }
}
