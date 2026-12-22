using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Mcp.UnitTests;

/// <summary>
/// The four task settings are refused at startup when they cannot work, and only while tasks are on.
/// </summary>
/// <remarks>
/// A wait of zero would poll a server as fast as the machine can, and a task timeout shorter than the timeout of any
/// other tool call would cut a task sooner than a direct call. While <see cref="TraconMcpOptions.EnableTasks"/> is off,
/// none of the four is read, so a host whose <see cref="TraconToolOptions.DefaultTimeout"/> is longer than the default
/// task timeout still starts.
/// </remarks>
public sealed class McpTaskOptionsValidationTests
{
    [Theory]
    [InlineData("TaskTimeout", "00:00:00", "TaskTimeout")]
    [InlineData("TaskTimeout", "-00:00:01", "TaskTimeout")]
    [InlineData("TaskTimeout", "50.00:00:00", "TaskTimeout")]
    [InlineData("TaskTimeout", "00:00:29", "DefaultTimeout")]
    [InlineData("TaskMinPollInterval", "00:00:00", "at least 100 milliseconds")]
    [InlineData("TaskMinPollInterval", "00:00:00.099", "at least 100 milliseconds")]
    [InlineData("TaskMinPollInterval", "00:00:31", "TaskMaxPollInterval")]
    [InlineData("TaskMaxPollInterval", "50.00:00:00", "TaskMaxPollInterval")]
    public void A_task_setting_that_cannot_work_is_refused_at_startup(string member, string value, string expected)
    {
        using var provider = Build(("Tracon:Mcp:EnableTasks", "true"), ($"Tracon:Mcp:{member}", value));

        var failure = Should.Throw<OptionsValidationException>(() => provider.RunStartupValidation());

        failure.Message.ShouldContain($"{nameof(TraconMcpOptions)}.", Case.Sensitive);
        failure.Message.ShouldContain(expected, Case.Sensitive);
    }

    [Theory]
    [InlineData("TaskTimeout", "00:00:30")]
    [InlineData("TaskMinPollInterval", "00:00:00.100")]
    [InlineData("TaskMinPollInterval", "00:00:30")]
    public void The_smallest_and_largest_values_that_work_start(string member, string value)
    {
        using var provider = Build(("Tracon:Mcp:EnableTasks", "true"), ($"Tracon:Mcp:{member}", value));

        provider.RunStartupValidation();
    }

    [Fact]
    public void With_tasks_off_the_task_settings_are_not_checked()
    {
        using var provider = Build(
            ("Tracon:Mcp:TaskTimeout", "00:00:00"),
            ("Tracon:Mcp:TaskMinPollInterval", "00:00:00"));

        provider.RunStartupValidation();
    }

    [Fact]
    public void With_tasks_off_a_long_default_tool_timeout_still_starts()
    {
        var services = new ServiceCollection();
        services.AddTracon().UseMcp();
        services.Configure<TraconOptions>(static options => options.Tools.DefaultTimeout = TimeSpan.FromHours(1));
        using var provider = services.BuildServiceProvider();

        provider.RunStartupValidation();
    }

    [Fact]
    public void The_defaults_are_off_with_ten_minutes_one_second_and_thirty_seconds()
    {
        var defaults = new TraconMcpOptions();

        defaults.EnableTasks.ShouldBeFalse();
        defaults.TaskTimeout.ShouldBe(TimeSpan.FromMinutes(10));
        defaults.TaskMinPollInterval.ShouldBe(TimeSpan.FromSeconds(1));
        defaults.TaskMaxPollInterval.ShouldBe(TimeSpan.FromSeconds(30));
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
