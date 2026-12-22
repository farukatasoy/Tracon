using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Mcp.UnitTests;

/// <summary>
/// <c>UseMcp(IConfiguration)</c> actually binds the settings.
/// </summary>
/// <remarks>
/// 🚨 This test exists because of a measured defect (2026-08-08 report):
/// <see cref="TraconMcpOptions.SectionName"/> was defined, but no code
/// called <c>Bind</c>. An environment variable such as <c>Tracon:Mcp:RefreshInterval</c>
/// did NOTHING, WITHOUT ANY ERROR. Silent configuration loss is a typical trap
/// in container/K8s deployments.
/// </remarks>
public sealed class McpOptionsConfigurationBindingTests
{
    [Fact]
    public void Configuration_section_binds_all_settings()
    {
        var options = Resolve(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Tracon:Mcp:Enabled"] = "false",
            ["Tracon:Mcp:RefreshInterval"] = "00:10:00",
            ["Tracon:Mcp:ConnectionTimeout"] = "00:00:45",
            ["Tracon:Mcp:MaxToolsPerServer"] = "7",
            ["Tracon:Mcp:EnableTasks"] = "true",
            ["Tracon:Mcp:TaskTimeout"] = "00:30:00",
            ["Tracon:Mcp:TaskMinPollInterval"] = "00:00:02",
            ["Tracon:Mcp:TaskMaxPollInterval"] = "00:00:40",
            ["Tracon:Mcp:ToolProgress:Enabled"] = "false",
            ["Tracon:Mcp:ToolProgress:MaxEventsPerCall"] = "12",
            ["Tracon:Mcp:ToolProgress:MinInterval"] = "00:00:05",
            ["Tracon:Mcp:MaxResponseBytes"] = "2097152",
            ["Tracon:Mcp:MaxResourcesPerServer"] = "11",
            ["Tracon:Mcp:MaxPromptsPerServer"] = "13",
            ["Tracon:Mcp:MaxResourceBytesPerResource"] = "1024",
            ["Tracon:Mcp:MaxResourceBytesTotal"] = "4096",
            ["Tracon:Mcp:OAuthCallbackBaseUri"] = "https://myapp.example.com/",
            ["Tracon:Mcp:OAuthTokenStore"] = "DistributedCache",
            ["Tracon:Mcp:OAuthTokenSlidingLifetime"] = "7.00:00:00",
        });

        options.Enabled.ShouldBeFalse();
        options.RefreshInterval.ShouldBe(TimeSpan.FromMinutes(10));
        options.ConnectionTimeout.ShouldBe(TimeSpan.FromSeconds(45));
        options.MaxToolsPerServer.ShouldBe(7);
        options.EnableTasks.ShouldBeTrue();
        options.TaskTimeout.ShouldBe(TimeSpan.FromMinutes(30));
        options.TaskMinPollInterval.ShouldBe(TimeSpan.FromSeconds(2));
        options.TaskMaxPollInterval.ShouldBe(TimeSpan.FromSeconds(40));
        options.ToolProgress.Enabled.ShouldBeFalse();
        options.ToolProgress.MaxEventsPerCall.ShouldBe(12);
        options.ToolProgress.MinInterval.ShouldBe(TimeSpan.FromSeconds(5));
        options.MaxResponseBytes.ShouldBe(2097152);
        options.MaxResourcesPerServer.ShouldBe(11);
        options.MaxPromptsPerServer.ShouldBe(13);
        options.MaxResourceBytesPerResource.ShouldBe(1024);
        options.MaxResourceBytesTotal.ShouldBe(4096);
        options.OAuthCallbackBaseUri.ShouldBe(new Uri("https://myapp.example.com/"));
        options.OAuthTokenStore.ShouldBe(McpOAuthTokenStore.DistributedCache);
        options.OAuthTokenSlidingLifetime.ShouldBe(TimeSpan.FromDays(7));
    }

    [Fact]
    public void Empty_section_does_not_break_defaults()
    {
        var defaults = new TraconMcpOptions();

        var options = Resolve([]);

        options.Enabled.ShouldBe(defaults.Enabled);
        options.RefreshInterval.ShouldBe(defaults.RefreshInterval);
        options.ConnectionTimeout.ShouldBe(defaults.ConnectionTimeout);
        options.MaxToolsPerServer.ShouldBe(defaults.MaxToolsPerServer);
        options.EnableTasks.ShouldBe(defaults.EnableTasks);
        options.TaskTimeout.ShouldBe(defaults.TaskTimeout);
        options.TaskMinPollInterval.ShouldBe(defaults.TaskMinPollInterval);
        options.TaskMaxPollInterval.ShouldBe(defaults.TaskMaxPollInterval);
        options.MaxResponseBytes.ShouldBe(defaults.MaxResponseBytes);
        options.MaxResourcesPerServer.ShouldBe(defaults.MaxResourcesPerServer);
        options.MaxPromptsPerServer.ShouldBe(defaults.MaxPromptsPerServer);
        options.MaxResourceBytesPerResource.ShouldBe(defaults.MaxResourceBytesPerResource);
        options.MaxResourceBytesTotal.ShouldBe(defaults.MaxResourceBytesTotal);
        options.OAuthCallbackBaseUri.ShouldBeNull();
        options.OAuthTokenStore.ShouldBe(McpOAuthTokenStore.Memory);
        options.OAuthTokenSlidingLifetime.ShouldBe(TimeSpan.FromDays(30));
    }

    /// <summary>
    /// A value given in code OVERWRITES the value coming from configuration. The order
    /// is deliberate: <c>Bind</c> runs first, <c>configure</c> runs after.
    /// </summary>
    [Fact]
    public void Code_side_configure_overwrites_configuration()
    {
        var options = Resolve(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Tracon:Mcp:MaxToolsPerServer"] = "7",
            },
            configure: o => o.MaxToolsPerServer = 42);

        options.MaxToolsPerServer.ShouldBe(42);
    }

    /// <summary>
    /// Resolves the setting through the REAL registration path: <c>AddTracon().UseMcp(section)</c> →
    /// <c>IOptions&lt;TraconMcpOptions&gt;</c>. It is the setup itself that is measured, not a
    /// probe object ("an isolated measurement does not prove integrated behavior").
    /// </summary>
    private static TraconMcpOptions Resolve(
        Dictionary<string, string?> settings,
        Action<TraconMcpOptions>? configure = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        var services = new ServiceCollection();

        services.AddTracon()
            .UseMcp(configuration.GetSection(TraconMcpOptions.SectionName), configure);

        // What Tracon:Mcp:OAuthTokenStore = DistributedCache needs to start (the startup check reads the container).
        services.AddSingleton<Microsoft.Extensions.Caching.Distributed.IDistributedCache>(new RecordingDistributedCache());
        services.AddSingleton<IContentProtector>(McpOAuthTestKit.Protector());

        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<TraconMcpOptions>>().Value;
    }
}
