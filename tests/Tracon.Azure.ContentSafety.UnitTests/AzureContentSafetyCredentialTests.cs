using System.Net;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using Tracon.Azure.ContentSafety.UnitTests.Infrastructure;

namespace Tracon.Azure.ContentSafety.UnitTests;

/// <summary>Which credential a request carries, and how a token is reused.</summary>
public sealed class AzureContentSafetyCredentialTests
{
    [Fact]
    public async Task A_named_key_is_read_before_every_request()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var handler = ScriptedHandler.Clean();
        using var harness = new GuardHarness(
            handler,
            options => options.ApiKeyConfigurationName = "Secrets:Safety",
            configuration);

        await harness.Client.AnalyzeTextAsync("a", TestContext.Current.CancellationToken);
        configuration["Secrets:Safety"] = "rotated";
        await harness.Client.AnalyzeTextAsync("b", TestContext.Current.CancellationToken);

        // The literal key serves while the name has no value.
        handler.Requests.Select(static request => request.Key).ShouldBe([GuardHarness.Key, "rotated"]);
    }

    [Fact]
    public async Task A_credential_sends_a_bearer_token_for_the_cognitive_services_scope_and_reuses_it()
    {
        var clock = new ManualClock();
        var credential = new CountingCredential(clock);
        var handler = ScriptedHandler.Clean();
        using var harness = new GuardHarness(
            handler,
            options => options.CredentialFactory = () => credential,
            clock: clock);

        await harness.Client.AnalyzeTextAsync("a", TestContext.Current.CancellationToken);
        await harness.Client.AnalyzeTextAsync("b", TestContext.Current.CancellationToken);

        credential.Calls.ShouldBe(1);
        credential.Scopes.ShouldBe(["https://cognitiveservices.azure.com/.default"]);
        handler.Requests.ShouldAllBe(static request => request.Key == null);
        handler.Requests.Select(static request => request.Authorization).ShouldBe(["Bearer token-1", "Bearer token-1"]);

        clock.Advance(TimeSpan.FromMinutes(56));
        await harness.Client.AnalyzeTextAsync("c", TestContext.Current.CancellationToken);

        credential.Calls.ShouldBe(2);
        handler.Requests[^1].Authorization.ShouldBe("Bearer token-2");
    }

    [Theory]
    [InlineData("https://cognitiveservices.azure.us/.default", "https://cognitiveservices.azure.us/.default")]
    [InlineData("", "https://cognitiveservices.azure.com/.default")]
    public async Task The_audience_is_the_scope_the_token_is_requested_for(string audience, string expected)
    {
        var clock = new ManualClock();
        var credential = new CountingCredential(clock);
        using var harness = new GuardHarness(
            ScriptedHandler.Clean(),
            options =>
            {
                options.CredentialFactory = () => credential;
                options.Audience = audience;
            },
            clock: clock);

        await harness.Client.AnalyzeTextAsync("a", TestContext.Current.CancellationToken);

        credential.Scopes.ShouldBe([expected]);
    }

    [Fact]
    public async Task A_credential_that_gives_no_token_fails_without_a_request()
    {
        var handler = ScriptedHandler.Clean();
        using var harness = new GuardHarness(handler, options => options.CredentialFactory = static () => new FailingCredential());

        var exception = await Should.ThrowAsync<TraconException>(
            () => harness.Client.AnalyzeTextAsync("a", TestContext.Current.CancellationToken));

        exception.Message.ShouldContain("no Microsoft Entra token (InvalidOperationException)");
        exception.Message.ShouldNotContain("tenant-identifier");
        handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_redirect_is_not_followed_by_the_handler_the_client_builds()
    {
        // The client's own handler, not a scripted one: the answer must reach it as a failure.
        await using var server = Tracon.ProviderCore.Tests.StubHttpServer.Respond(
            (int)HttpStatusCode.TemporaryRedirect, "Temporary Redirect", "{}");
        using var metrics = new AzureContentSafetyMetrics(meterFactory: null);
        using var client = new AzureContentSafetyClient(
            new AzureContentSafetyOptions { Endpoint = server.BaseAddress, ApiKey = "key", MaxRetries = 0 },
            configuration: null,
            TimeProvider.System,
            metrics,
            logger: null);

        var exception = await Should.ThrowAsync<TraconException>(
            () => client.AnalyzeTextAsync("a", TestContext.Current.CancellationToken));

        exception.Message.ShouldContain("HTTP 307");
        server.Requests.ShouldBe(1);
    }

    private sealed class CountingCredential(TimeProvider clock) : TokenCredential
    {
        public int Calls { get; private set; }

        public string[] Scopes { get; private set; } = [];

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Scopes = requestContext.Scopes;

            return new AccessToken($"token-{++Calls}", clock.GetUtcNow() + TimeSpan.FromHours(1));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class FailingCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => throw new InvalidOperationException("tenant-identifier");

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => throw new InvalidOperationException("tenant-identifier");
    }
}
