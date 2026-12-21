using Microsoft.Extensions.AI;
using Tracon.ProviderCore.Tests;

namespace Tracon.Azure.UnitTests;

/// <summary>
/// The Azure image generator of a tenant's own credential: it sends the tenant's key to the v1 images address of the
/// setup resource, or of the tenant's own resource when the binding names one.
/// </summary>
#pragma warning disable MEAI001
public sealed class AzureOpenAITenantImageWireTests
{
    private const string SetupKey = "setup-image-key-0f4b9d2e";
    private const string TenantKey = "tenant-image-key-8a1c3e57";
    private const string Answer = """{"created":1,"data":[{"b64_json":"aGk="}]}""";

    [Fact]
    public async Task A_tenant_generation_posts_to_the_setup_resource_with_the_tenant_key()
    {
        await using var setup = StubHttpServer.Respond(200, "OK", Answer);
        var provider = Provider(setup.BaseAddress);

        await GenerateAsync(provider, new ModelProviderCredential { ApiKey = TenantKey });

        var head = await setup.RequestHead;
        head.ShouldStartWith("POST /openai/v1/images/generations HTTP/1.1");
        head.ShouldContain($"Authorization: Bearer {TenantKey}");
        head.ShouldNotContain(SetupKey);
    }

    [Fact]
    public async Task A_tenant_resource_takes_the_call_and_the_setup_resource_sees_nothing()
    {
        await using var setup = StubHttpServer.Respond(200, "OK", Answer);
        await using var own = StubHttpServer.Respond(200, "OK", Answer);
        var provider = Provider(setup.BaseAddress);

        await GenerateAsync(provider, new ModelProviderCredential { ApiKey = TenantKey, Endpoint = own.BaseAddress.ToString() });

        var head = await own.RequestHead;
        head.ShouldStartWith("POST /openai/v1/images/generations HTTP/1.1");
        head.ShouldContain($"Authorization: Bearer {TenantKey}");
        setup.Requests.ShouldBe(0);
    }

    [Fact]
    public async Task The_tenant_factory_hands_out_one_generator_and_a_rotated_key_replaces_it()
    {
        await using var setup = StubHttpServer.RespondToEvery(200, "OK", Answer);
        var provider = Provider(setup.BaseAddress);
        var credential = new ModelProviderCredential { ApiKey = TenantKey };

        var generators = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(
            () => provider.GetTenantFactory(credential).SharedImageGenerator("image-deployment"),
            TestContext.Current.CancellationToken)));

        generators.Distinct().ShouldHaveSingleItem();

        const string Rotated = "tenant-image-key-rotated-5d";
        var rotated = provider.GetTenantFactory(new ModelProviderCredential { ApiKey = Rotated }).SharedImageGenerator("image-deployment");
        rotated.ShouldNotBeSameAs(generators[0]);

        await rotated.GenerateAsync(new ImageGenerationRequest("a red kite"), cancellationToken: TestContext.Current.CancellationToken);

        (await setup.RequestHead).ShouldContain($"Authorization: Bearer {Rotated}");
    }

    private static Task<ImageGenerationResponse> GenerateAsync(AzureOpenAIModelProvider provider, ModelProviderCredential credential)
        => provider.GetTenantFactory(credential).SharedImageGenerator("image-deployment")
            .GenerateAsync(new ImageGenerationRequest("a red kite"), cancellationToken: TestContext.Current.CancellationToken);

    private static AzureOpenAIModelProvider Provider(Uri endpoint)
    {
        var options = new AzureOpenAIProviderOptions { ApiKey = SetupKey, Endpoint = endpoint };

        return new AzureOpenAIModelProvider(
            AzureOpenAIProviderNames.AzureOpenAI,
            new AzureOpenAIChatClientFactory(options),
            [],
            healthCheckOptions: options);
    }
}
#pragma warning restore MEAI001
