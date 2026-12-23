using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Authentication;

namespace Tracon.Mcp.UnitTests;

/// <summary>
/// The SDK registers a client dynamically when it gets an empty client id, and it keeps the client secret
/// that registration returns with the token. So every OAuth option Tracon builds, on the background and on
/// the interactive path, names a client id and configures no registration.
/// </summary>
public sealed class McpOAuthClientIdInvariantTests
{
    private const string CallbackBase = "https://tracon.example.test/tracon/";

    [Theory]
    [InlineData(McpOAuthClientRegistration.PreRegistered, "client")]
    [InlineData(McpOAuthClientRegistration.ClientMetadataDocument, null)]
    public void Both_paths_give_the_SDK_a_client_id_and_no_registration(McpOAuthClientRegistration kind, string? clientId)
    {
        var server = Server(kind, clientId);
        var expected = clientId ?? CallbackBase + "api/mcp-servers/prod/oauth/client-metadata";

        var background = McpTransportFactory.BuildTransportOptions(
            server,
            new ConfigurationBuilder().Build(),
            CimdOptions(CallbackBase),
            KeySpace(),
            new InMemoryMcpTokenCache(),
            NullLogger.Instance).OAuth;
        var interactive = McpTransportFactory.BuildOAuthOptions(
            server,
            new ConfigurationBuilder().Build(),
            CimdOptions(CallbackBase),
            KeySpace(),
            new ReauthorizationTokenCache(new InMemoryMcpTokenCache(), recorded: null, McpAuthorizationFlow.InteractiveWithoutSecret),
            NullLogger.Instance,
            static (_, _) => Task.FromResult<AuthorizationResult?>(null));

        foreach (var oauth in new[] { background, interactive })
        {
            oauth.ShouldNotBeNull().ClientId.ShouldBe(expected);
            oauth.DynamicClientRegistration.ShouldBeNull();
            oauth.ClientMetadataDocumentUri.ShouldBeNull();
            oauth.RedirectUri.ShouldBe(new Uri(CallbackBase + "api/mcp-servers/prod/oauth/callback"));
        }
    }

    [Theory]
    [InlineData(McpOAuthClientRegistration.PreRegistered, null, CallbackBase, "prod")]
    [InlineData(McpOAuthClientRegistration.PreRegistered, "  ", CallbackBase, "prod")]
    [InlineData(McpOAuthClientRegistration.ClientMetadataDocument, null, "http://tracon.example.test/tracon/", "prod")]
    [InlineData(McpOAuthClientRegistration.ClientMetadataDocument, null, "https://someone@tracon.example.test/", "prod")]
    [InlineData(McpOAuthClientRegistration.ClientMetadataDocument, null, CallbackBase, "not a server name")]
    [InlineData((McpOAuthClientRegistration)7, "client", CallbackBase, "prod")]
    public void A_server_with_no_client_id_to_present_gets_no_OAuth_options(
        McpOAuthClientRegistration kind,
        string? clientId,
        string callbackBase,
        string name)
    {
        var server = Server(kind, clientId) with { Name = name };
        var options = CimdOptions(callbackBase);

        McpTransportFactory.BuildTransportOptions(
            server,
            new ConfigurationBuilder().Build(),
            options,
            KeySpace(),
            new InMemoryMcpTokenCache(),
            NullLogger.Instance).OAuth.ShouldBeNull("an OAuth provider with an empty client id would register one.");
        McpTransportFactory.RequiresUnconfiguredCallback(server, options).ShouldBeTrue("the server is skipped, not connected without OAuth.");
    }

    [Fact]
    public void A_document_client_sends_no_secret_even_when_a_stored_row_names_one()
    {
        var server = Server(McpOAuthClientRegistration.ClientMetadataDocument, clientId: null) with
        {
            OAuthClientSecretConfigurationKey = "Tracon:McpSecrets:Leftover",
        };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { ["Tracon:McpSecrets:Leftover"] = "left-over" })
            .Build();

        var oauth = McpTransportFactory.BuildTransportOptions(
            server,
            configuration,
            CimdOptions(CallbackBase),
            KeySpace(),
            new InMemoryMcpTokenCache(),
            NullLogger.Instance).OAuth;

        oauth.ShouldNotBeNull().ClientSecret.ShouldBeNull();
    }

    private static McpServerDefinition Server(McpOAuthClientRegistration kind, string? clientId)
        => new()
        {
            Id = Guid.NewGuid(),
            TenantId = "default",
            Name = "prod",
            Endpoint = new Uri("https://mcp.example.com/mcp"),
            OAuthEnabled = true,
            OAuthClientId = clientId,
            OAuthClientRegistration = kind,
        };

    private static TraconMcpOptions CimdOptions(string callbackBase)
        => new() { OAuthCallbackBaseUri = new Uri(callbackBase) };

    private static McpKeySpace KeySpace()
        => McpKeySpace.From(securityOptions: null, Options.Create(new TraconOptions()));
}
