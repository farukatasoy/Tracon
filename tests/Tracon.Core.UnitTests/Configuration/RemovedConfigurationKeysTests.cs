using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Core.UnitTests.Configuration;

/// <summary>
/// A configuration key an earlier version read and this one does not stops the host with the key that takes its place.
/// </summary>
/// <remarks>
/// <c>Tracon:Images:Model</c> was the case without a word: the model moved to each provider, the old key was ignored, and the
/// host found out at the first image request, with a message that named neither key.
/// </remarks>
public sealed class RemovedConfigurationKeysTests
{
    [Theory]
    [InlineData("Tracon:Images:Model", "gpt-image-2", "Tracon:Images:Providers:")]
    [InlineData("Tracon:Scheduling:MaxLeasedPerTenant", "2", "Tracon:Scheduling:TenantCaps:0:MaxLeasedPerTenant")]
    [InlineData("Tracon:Scheduling:TenantCapHandlerKeys:0", "contoso.report", "Tracon:Scheduling:TenantCaps:0:HandlerKeys:0")]
    public void A_removed_key_that_is_still_set_is_named_with_its_replacement(string key, string value, string replacement)
    {
        var failure = Should.Throw<OptionsValidationException>(() => Read(key, value));

        failure.Message.ShouldContain("is no longer read");
        failure.Message.ShouldContain(replacement);
        RemovedConfigurationKeys.Paths.ShouldContain(path => key.StartsWith(path, StringComparison.Ordinal), key);
    }

    [Fact]
    public void Every_removed_key_has_a_case_above_or_the_list_grew_without_a_test()
        => RemovedConfigurationKeys.Paths.Count().ShouldBe(3);

    [Theory]
    [InlineData("Tracon:Images:Model", "")]
    [InlineData("Tracon:Images:Providers:openai:Model", "gpt-image-2")]
    public void An_empty_removed_key_and_the_key_that_replaced_it_start(string key, string value)
        => Should.NotThrow(() => Read(key, value));

    private static void Read(string key, string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { [key] = value })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTracon(configuration.GetSection(TraconOptions.SectionName));

        using var provider = services.BuildServiceProvider();

        _ = provider.GetRequiredService<IOptions<TraconImageOptions>>().Value;
        _ = provider.GetRequiredService<IOptions<TraconSchedulingOptions>>().Value;
    }
}
