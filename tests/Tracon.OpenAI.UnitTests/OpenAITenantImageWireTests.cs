using System.ClientModel;
using Microsoft.Extensions.AI;
using Tracon.OpenAI.UnitTests.Infrastructure;
using Tracon.ProviderCore.Tests;

namespace Tracon.OpenAI.UnitTests;

/// <summary>
/// The image generator of a tenant's own credential: it sends the tenant's key, to the setup address unless the tenant
/// names its own, from the factory the tenant's chat calls use.
/// </summary>
#pragma warning disable MEAI001
public sealed class OpenAITenantImageWireTests
{
    private const string SetupKey = "setup-image-key-0f4b9d2e";
    private const string TenantKey = "tenant-image-key-8a1c3e57";
    private const string Answer = """{"created":1,"data":[{"b64_json":"aGk="}]}""";

    [Fact]
    public async Task A_tenant_generation_posts_to_the_setup_address_with_the_tenant_key()
    {
        await using var setup = StubHttpServer.Respond(200, "OK", Answer);
        var provider = Provider(new Uri(setup.BaseAddress, "v1"));

        await GenerateAsync(provider, new ModelProviderCredential { ApiKey = TenantKey });

        var head = await setup.RequestHead;
        head.ShouldStartWith("POST /v1/images/generations HTTP/1.1");
        head.ShouldContain($"Authorization: Bearer {TenantKey}");
        head.ShouldNotContain(SetupKey);
    }

    [Fact]
    public async Task A_tenant_endpoint_takes_the_call_and_the_setup_address_sees_nothing()
    {
        await using var setup = StubHttpServer.Respond(200, "OK", Answer);
        await using var own = StubHttpServer.Respond(200, "OK", Answer);
        var provider = Provider(new Uri(setup.BaseAddress, "v1"));

        await GenerateAsync(provider, new ModelProviderCredential { ApiKey = TenantKey, Endpoint = new Uri(own.BaseAddress, "v1").ToString() });

        (await own.RequestHead).ShouldContain($"Authorization: Bearer {TenantKey}");
        setup.Requests.ShouldBe(0);
    }

    [Fact]
    public async Task The_tenant_factory_hands_out_one_generator_and_a_rotated_key_replaces_it()
    {
        await using var setup = StubHttpServer.RespondToEvery(200, "OK", Answer);
        var provider = Provider(new Uri(setup.BaseAddress, "v1"));
        var credential = new ModelProviderCredential { ApiKey = TenantKey };

        // The first calls of a credential at once: one factory and one generator come out of them.
        var generators = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(
            () => provider.GetTenantFactory(credential).SharedImageGenerator("gpt-image-1"),
            TestContext.Current.CancellationToken)));

        generators.Distinct().ShouldHaveSingleItem();

        const string Rotated = "tenant-image-key-rotated-5d";
        var rotated = provider.GetTenantFactory(new ModelProviderCredential { ApiKey = Rotated }).SharedImageGenerator("gpt-image-1");
        rotated.ShouldNotBeSameAs(generators[0]);

        await rotated.GenerateAsync(new ImageGenerationRequest("a red kite"), cancellationToken: TestContext.Current.CancellationToken);

        (await setup.RequestHead).ShouldContain($"Authorization: Bearer {Rotated}");
    }

    [Fact]
    public async Task The_retry_ceiling_of_a_call_applies_to_the_tenant_client()
    {
        await using var setup = StubHttpServer.RespondToEvery(500, "Internal Server Error", """{"error":{"type":"server_error"}}""");
        var provider = Provider(new Uri(setup.BaseAddress, "v1"));
        var generator = provider.GetTenantFactory(new ModelProviderCredential { ApiKey = TenantKey }).SharedImageGenerator("gpt-image-1");

        await Should.ThrowAsync<ClientResultException>(() => generator.GenerateAsync(
            new ImageGenerationRequest("a red kite"),
            new ImageGenerationOptions { AdditionalProperties = new() { ["tracon.maxRetries"] = 0 } },
            TestContext.Current.CancellationToken));

        setup.Requests.ShouldBe(1);
    }

    private static Task<ImageGenerationResponse> GenerateAsync(OpenAIModelProvider provider, ModelProviderCredential credential)
        => provider.GetTenantFactory(credential).SharedImageGenerator("gpt-image-1")
            .GenerateAsync(new ImageGenerationRequest("a red kite"), cancellationToken: TestContext.Current.CancellationToken);

    private static OpenAIModelProvider Provider(Uri endpoint)
    {
        var options = new OpenAIProviderOptions { ApiKey = SetupKey, Endpoint = endpoint };

        return new OpenAIModelProvider(
            OpenAIProviderNames.ChatCompletions,
            OpenAIApiSurface.ChatCompletions,
            new OpenAIChatClientFactory(options),
            [],
            healthCheckOptions: options);
    }
}
#pragma warning restore MEAI001
