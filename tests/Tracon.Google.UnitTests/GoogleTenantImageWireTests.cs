using Microsoft.Extensions.AI;
using Tracon.ProviderCore.Tests;

namespace Tracon.Google.UnitTests;

/// <summary>
/// The Gemini image generator of a tenant's own credential: it sends the tenant's key, to the setup address unless the
/// tenant names its own, from the client the tenant's chat calls use.
/// </summary>
#pragma warning disable MEAI001
public sealed class GoogleTenantImageWireTests
{
    private const string SetupKey = "setup-image-key-0f4b9d2e";
    private const string TenantKey = "tenant-image-key-8a1c3e57";
    private const string Model = "gemini-test-image";

    private const string Answer =
        """{"candidates":[{"content":{"role":"model","parts":[{"inlineData":{"mimeType":"image/png","data":"aGk="}}]},"finishReason":"STOP","index":0}]}""";

    [Fact]
    public async Task A_tenant_generation_posts_to_the_setup_address_with_the_tenant_key()
    {
        await using var setup = StubHttpServer.Respond(200, "OK", Answer);
        var provider = Provider(setup.BaseAddress);

        await GenerateAsync(provider, new ModelProviderCredential { ApiKey = TenantKey });

        var head = await setup.RequestHead;
        head.ShouldContain($"{Model}:generateContent");
        head.ShouldContain(TenantKey);
        head.ShouldNotContain(SetupKey);
    }

    [Fact]
    public async Task A_tenant_endpoint_takes_the_call_and_the_setup_address_sees_nothing()
    {
        await using var setup = StubHttpServer.Respond(200, "OK", Answer);
        await using var own = StubHttpServer.Respond(200, "OK", Answer);
        var provider = Provider(setup.BaseAddress);

        await GenerateAsync(provider, new ModelProviderCredential { ApiKey = TenantKey, Endpoint = own.BaseAddress.ToString() });

        (await own.RequestHead).ShouldContain(TenantKey);
        setup.Requests.ShouldBe(0);
    }

    [Fact]
    public async Task The_tenant_factory_hands_out_one_generator_and_a_rotated_key_replaces_it()
    {
        await using var setup = StubHttpServer.RespondToEvery(200, "OK", Answer);
        var provider = Provider(setup.BaseAddress);
        var credential = new ModelProviderCredential { ApiKey = TenantKey };

        var generators = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(
            () => provider.GetTenantFactory(credential).SharedImageGenerator(),
            TestContext.Current.CancellationToken)));

        generators.Distinct().ShouldHaveSingleItem();

        const string Rotated = "tenant-image-key-rotated-5d";
        var rotated = provider.GetTenantFactory(new ModelProviderCredential { ApiKey = Rotated }).SharedImageGenerator();
        rotated.ShouldNotBeSameAs(generators[0]);

        await rotated.GenerateAsync(
            new ImageGenerationRequest("a lighthouse"),
            new ImageGenerationOptions { ModelId = Model },
            TestContext.Current.CancellationToken);

        (await setup.RequestHead).ShouldContain(Rotated);
    }

    private static Task<ImageGenerationResponse> GenerateAsync(GoogleModelProvider provider, ModelProviderCredential credential)
        => provider.GetTenantFactory(credential).SharedImageGenerator().GenerateAsync(
            new ImageGenerationRequest("a lighthouse"),
            new ImageGenerationOptions { ModelId = Model },
            TestContext.Current.CancellationToken);

    private static GoogleModelProvider Provider(Uri endpoint)
    {
        var options = new GoogleProviderOptions { ApiKey = SetupKey, Endpoint = endpoint };

        return new GoogleModelProvider(
            GoogleProviderNames.Google,
            new GoogleChatClientFactory(options),
            [],
            healthCheckOptions: options);
    }
}
#pragma warning restore MEAI001
