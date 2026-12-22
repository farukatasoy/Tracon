using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Mcp.UnitTests;

/// <summary>
/// The progress settings are refused at startup when they cannot work, and only while progress is on.
/// </summary>
public sealed class McpToolProgressOptionsValidationTests
{
    [Fact]
    public void The_defaults_are_on_with_a_hundred_events_a_second_apart()
    {
        var defaults = new TraconMcpOptions().ToolProgress;

        defaults.Enabled.ShouldBeTrue();
        defaults.MaxEventsPerCall.ShouldBe(100);
        defaults.MinInterval.ShouldBe(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("MaxEventsPerCall", "0")]
    [InlineData("MaxEventsPerCall", "-1")]
    [InlineData("MinInterval", "-00:00:01")]
    [InlineData("MinInterval", "50.00:00:00")]
    public void A_progress_setting_that_cannot_work_is_refused_at_startup(string member, string value)
    {
        using var provider = Build(($"Tracon:Mcp:ToolProgress:{member}", value));

        var failure = Should.Throw<OptionsValidationException>(() => provider.RunStartupValidation());

        failure.Message.ShouldContain($"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.ToolProgress)}.{member}", Case.Sensitive);
    }

    [Theory]
    [InlineData("MaxEventsPerCall", "1")]
    [InlineData("MinInterval", "00:00:00")]
    public void The_smallest_values_that_work_start(string member, string value)
    {
        using var provider = Build(($"Tracon:Mcp:ToolProgress:{member}", value));

        provider.RunStartupValidation();
    }

    [Fact]
    public void With_progress_off_its_settings_are_not_checked()
    {
        using var provider = Build(
            ("Tracon:Mcp:ToolProgress:Enabled", "false"),
            ("Tracon:Mcp:ToolProgress:MaxEventsPerCall", "0"));

        provider.RunStartupValidation();
    }

    private static ServiceProvider Build(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => new KeyValuePair<string, string?>(setting.Key, setting.Value)))
            .Build();
        var services = new ServiceCollection();
        services.AddTracon().UseMcp(configuration.GetSection(TraconMcpOptions.SectionName), configure: null);

        return services.BuildServiceProvider();
    }
}
