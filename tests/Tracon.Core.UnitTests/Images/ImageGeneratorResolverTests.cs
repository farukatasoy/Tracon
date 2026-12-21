using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Core.UnitTests.Images;

/// <summary>Verifies that the configured provider selects the matching keyed image generator.</summary>
#pragma warning disable MEAI001
public sealed class ImageGeneratorResolverTests
{
    [Fact]
    public void Resolves_the_generator_keyed_by_the_configured_provider()
    {
        var expected = new StubImageGenerator();
        var services = new ServiceCollection();
        services.AddOptions<TraconImageOptions>().Configure(options =>
        {
            options.Enabled = true;
            options.Provider = "second";
            options.Providers["second"] = new TraconImageProviderOptions { Model = "image-1" };
        });
        services.AddKeyedSingleton<IImageGenerator>("first", new StubImageGenerator());
        services.AddKeyedSingleton<IImageGenerator>("second", expected);
        services.AddSingleton<ImageProviderSelection>();
        services.AddSingleton<ImageGeneratorResolver>();

        using var provider = services.BuildServiceProvider();

        AssertRingOver(expected, provider.GetRequiredService<ImageGeneratorResolver>().Resolve());
    }

    [Fact]
    public void Falls_back_to_an_unkeyed_consumer_generator()
    {
        var expected = new StubImageGenerator();
        var services = new ServiceCollection();
        services.AddOptions<TraconImageOptions>().Configure(options =>
        {
            options.Enabled = true;
            options.Provider = "custom";
            options.Providers["custom"] = new TraconImageProviderOptions { Model = "image-1" };
        });
        services.AddSingleton<IImageGenerator>(expected);
        services.AddSingleton<ImageProviderSelection>();
        services.AddSingleton<ImageGeneratorResolver>();

        using var provider = services.BuildServiceProvider();

        AssertRingOver(expected, provider.GetRequiredService<ImageGeneratorResolver>().Resolve());
    }

    [Fact]
    public void Hands_out_the_same_ring_every_time_it_is_asked()
    {
        var generator = new StubImageGenerator();
        var services = new ServiceCollection();
        services.AddOptions<TraconImageOptions>().Configure(options =>
        {
            options.Enabled = true;
            options.Provider = "custom";
            options.Providers["custom"] = new TraconImageProviderOptions { Model = "image-1" };
        });
        services.AddSingleton<IImageGenerator>(generator);
        services.AddSingleton<ImageProviderSelection>();
        services.AddSingleton<ImageGeneratorResolver>();

        using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<ImageGeneratorResolver>();

        // The resolver is asked on every generation; a ring per call would leak an activity source and a meter each time.
        resolver.Resolve().ShouldBeSameAs(resolver.Resolve());
    }

    [Fact]
    public async Task A_tenant_credential_gets_one_ring_however_often_it_is_asked_and_never_the_setup_generator()
    {
        var setup = new MarkedImageGenerator();
        var tenantGenerators = new ConcurrentDictionary<string, MarkedImageGenerator>(StringComparer.Ordinal);
        var services = new ServiceCollection();
        services.AddOptions<TraconImageOptions>().Configure(options =>
        {
            options.Enabled = true;
            options.Provider = "custom";
            options.Providers["custom"] = new TraconImageProviderOptions { Model = "image-1" };
        });
        services.AddKeyedSingleton<IImageGenerator>("custom", setup);
        services.AddKeyedSingleton<TenantImageGeneratorFactory>(
            "custom",
            (_, _) => credential => tenantGenerators.GetOrAdd(credential.ApiKey, static _ => new MarkedImageGenerator()));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection([new("Tracon:ProviderKeys:Custom", "tenant-image-value")])
            .Build());
        services.AddSingleton<ITenantProviderBindingStore, InMemoryTenantProviderBindingStore>();
        services.AddOptions<TraconTenantProviderOptions>();
        services.AddOptions<TraconOptions>();
        services.AddSingleton<TenantProviderCredentialResolver>();
        services.AddSingleton<ImageProviderSelection>();
        services.AddSingleton<ImageGeneratorResolver>();

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<ITenantProviderBindingStore>().UpsertAsync(
            new TenantProviderBinding
            {
                TenantId = "default",
                ProviderName = "custom",
                ApiKeyConfigurationName = "Tracon:ProviderKeys:Custom",
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            TestContext.Current.CancellationToken);
        var resolver = provider.GetRequiredService<ImageGeneratorResolver>();

        var first = await resolver.ResolveForTenantAsync("default", "custom", TestContext.Current.CancellationToken);

        for (var call = 0; call < 5; call++)
        {
            (await resolver.ResolveForTenantAsync("default", "custom", TestContext.Current.CancellationToken))
                .ShouldBeSameAs(first);
        }

        var tenantGenerator = tenantGenerators.ShouldHaveSingleItem().Value;
        first.GetService(typeof(MarkedImageGenerator)).ShouldBeSameAs(tenantGenerator);
        first.GetService(typeof(ActivitySource)).ShouldNotBeNull("the tenant generator is not inside the OpenTelemetry ring");
    }

    [Fact]
    public async Task A_caller_cancelled_while_the_binding_is_read_gets_no_generator()
    {
        // The store does not observe the token and answers anyway, as a store may. The resolver must not build the
        // tenant's generator for a caller that has left.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var built = 0;
        var binding = new TenantProviderBinding
        {
            TenantId = "default",
            ProviderName = "custom",
            ApiKeyConfigurationName = "Tracon:ProviderKeys:Custom",
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IImageGenerator>("custom", new MarkedImageGenerator());
        services.AddKeyedSingleton<TenantImageGeneratorFactory>(
            "custom",
            (_, _) => _ =>
            {
                built++;

                return new MarkedImageGenerator();
            });
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection([new("Tracon:ProviderKeys:Custom", "tenant-image-value")])
            .Build());
        services.AddSingleton<ITenantProviderBindingStore>(new CancellingBindingStore(binding, cancellation));
        services.AddOptions<TraconImageOptions>();
        services.AddOptions<TraconTenantProviderOptions>();
        services.AddOptions<TraconOptions>();
        services.AddSingleton<TenantProviderCredentialResolver>();
        services.AddSingleton<ImageProviderSelection>();
        services.AddSingleton<ImageGeneratorResolver>();

        await using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<ImageGeneratorResolver>();

        await Should.ThrowAsync<OperationCanceledException>(
            async () => await resolver.ResolveForTenantAsync("default", "custom", cancellation.Token));
        built.ShouldBe(0);
    }

    // The resolver returns the registered generator inside the library's OpenTelemetry ring: the ring is what a
    // consumer's generator is called through, and the registered instance is what the ring wraps.
    private static void AssertRingOver(StubImageGenerator registered, IImageGenerator resolved)
    {
        resolved.ShouldNotBeSameAs(registered);
        resolved.GetService(typeof(ActivitySource)).ShouldNotBeNull("the generator is not inside the OpenTelemetry ring");
        resolved.GetService(typeof(StubImageGenerator)).ShouldBeSameAs(registered);
    }

    private sealed class MarkedImageGenerator : ITraconImageGenerator
    {
        public Task<ImageGenerationResponse> GenerateAsync(
            ImageGenerationRequest request,
            ImageGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ImageGenerationResponse());

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    private sealed class CancellingBindingStore(TenantProviderBinding binding, CancellationTokenSource cancellation)
        : ITenantProviderBindingStore
    {
        public async ValueTask<TenantProviderBinding?> GetAsync(string tenantId, string providerName, CancellationToken cancellationToken = default)
        {
            await cancellation.CancelAsync();

            return binding;
        }

        public ValueTask<IReadOnlyList<TenantProviderBinding>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask UpsertAsync(TenantProviderBinding binding, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> DeleteAsync(string tenantId, string providerName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class StubImageGenerator : IImageGenerator
    {
        public Task<ImageGenerationResponse> GenerateAsync(
            ImageGenerationRequest request,
            ImageGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ImageGenerationResponse());

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
#pragma warning restore MEAI001
