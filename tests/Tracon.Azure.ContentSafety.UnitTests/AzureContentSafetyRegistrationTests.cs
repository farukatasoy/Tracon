using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Azure.ContentSafety.UnitTests;

/// <summary>What one call registers, what a second adds, and that the consumer's guards stay.</summary>
public sealed class AzureContentSafetyRegistrationTests
{
    [Fact]
    public void Without_the_call_nothing_is_registered()
    {
        var services = Services();
        services.AddTracon();
        using var provider = services.BuildServiceProvider();

        provider.GetServices<IContentGuard>().ShouldBeEmpty();
        provider.GetServices<IMediaContentGuard>().ShouldBeEmpty();
    }

    [Fact]
    public void Two_calls_register_one_text_guard_and_one_image_guard()
    {
        var services = Services();
        services.AddTracon().AddAzureContentSafetyGuard(Set).AddAzureContentSafetyGuard();
        using var provider = services.BuildServiceProvider();

        provider.GetServices<IContentGuard>().ShouldHaveSingleItem().Name.ShouldBe("azure-content-safety");
        provider.GetServices<IMediaContentGuard>().ShouldHaveSingleItem().Name.ShouldBe("azure-content-safety");
    }

    [Fact]
    public void The_consumers_guards_stay()
    {
        var services = Services();
        services.AddTracon()
            .AddPatternContentGuard(static options => options.DeniedTerms.Add("term"))
            .AddAzureContentSafetyGuard(Set);
        using var provider = services.BuildServiceProvider();

        provider.GetServices<IContentGuard>().Select(static guard => guard.Name)
            .ShouldBe(["pattern", "azure-content-safety"], ignoreOrder: true);
    }

    [Fact]
    public void The_section_is_read_and_code_wins_over_it()
    {
        var services = Services(
            ("Tracon:ContentGuard:AzureContentSafety:Endpoint", "https://from-configuration.example.test/"),
            ("Tracon:ContentGuard:AzureContentSafety:ApiKey", "key"),
            ("Tracon:ContentGuard:AzureContentSafety:SeverityThreshold", "2"),
            ("Tracon:ContentGuard:AzureContentSafety:HateThreshold", "6"));
        services.AddTracon()
            .AddAzureContentSafetyGuard(static options => options.SeverityThreshold = 6)
            .AddAzureContentSafetyGuard();
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<AzureContentSafetyOptions>>().Value;

        options.Endpoint.ShouldBe(new Uri("https://from-configuration.example.test/"));
        options.SeverityThreshold.ShouldBe(6);
        options.HateThreshold.ShouldBe(6);
    }

    [Fact]
    public void An_unreadable_value_stops_the_start()
    {
        var services = Services(
            ("Tracon:ContentGuard:AzureContentSafety:Endpoint", "https://safety.example.test/"),
            ("Tracon:ContentGuard:AzureContentSafety:ApiKey", "key"),
            ("Tracon:ContentGuard:AzureContentSafety:MaxRetries", "two"));
        services.AddTracon().AddAzureContentSafetyGuard();
        using var provider = services.BuildServiceProvider();

        var exception = Should.Throw<OptionsValidationException>(() => provider.RunStartupValidation());

        exception.Message.ShouldContain("Tracon:ContentGuard:AzureContentSafety:MaxRetries");
    }

    private static void Set(AzureContentSafetyOptions options)
    {
        options.Endpoint = new Uri("https://safety.example.test/");
        options.ApiKey = "key";
    }

    private static ServiceCollection Services(params (string Key, string Value)[] values)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(static value => new KeyValuePair<string, string?>(value.Key, value.Value)))
            .Build());

        return services;
    }
}
