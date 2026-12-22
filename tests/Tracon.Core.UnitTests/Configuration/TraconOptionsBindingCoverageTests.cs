using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Core.UnitTests.Configuration;

/// <summary>
/// <c>TraconOptions</c> is bound by hand (AOT). This structurally locks
/// out the "new field added but not added to <c>Bind()</c>" defect — the same
/// defect was found independently three times: <c>RunRecording.RecordRunInput</c>
/// <c>Observability.IncludeAgentVersionTag</c>, and
/// <c>Validation.McpTimeout</c> (defined but never bound).
/// </summary>
/// <remarks>
/// This test fills EVERY scalar (bool/int/long/double/decimal/string/TimeSpan/enum)
/// field in the <c>TraconOptions</c> tree with a single configuration set and
/// reads it back, serving as durable proof that <c>Bind()</c> really processes
/// every field — instead of adding individual regression tests, this test breaks
/// if a future field is forgotten in Bind().
/// </remarks>
public sealed class TraconOptionsBindingCoverageTests
{
    /// <summary>
    /// Dictionary/collection-typed fields (<c>Providers</c>, <c>Voice</c>,
    /// <c>AllowedMediaTypes</c>, <c>SkillRoots</c>, <c>Interpreters</c>,
    /// <c>EnvironmentAllowList</c>) and the custom-conversion <c>Pricing</c>/
    /// <c>UtilityModel</c> fields are already covered by their own independent
    /// tests (BindPricing/BindUtilityModel scenarios, family O provider tests);
    /// this generic scanner only verifies "flat" (property name = config key) binding.
    /// </summary>
    /// <summary>
    /// Text fields whose format the start-up check enforces: the generic sentinel (<c>sentinel-…</c>) would stop the
    /// host before the binding could be read back, so they get a value of their own shape.
    /// </summary>
    private static readonly Dictionary<string, string> FormattedSentinels = new(StringComparer.Ordinal)
    {
        ["Identity.ApiKeyPrefix"] = "sentinel_",
    };

    private static readonly HashSet<string> ExcludedPaths = new(StringComparer.Ordinal)
    {
        "Pricing",
        "UtilityModel",
        "Skills.Scripts.SkillRoots",
        "Skills.Scripts.Interpreters",

        // 🚨 NOT bound on purpose, and this is a security boundary rather than a
        // gap in the scanner. AllowStoredScripts widens what may be executed on
        // the server, and the shipped documentation promises that script
        // execution "can only be turned on in code". Binding merged INTO the
        // code-supplied values instead of replacing them, so configuration could
        // only ever ADD to the executable surface - an environment variable was
        // enough to open the stored-script path the application had deliberately
        // left closed. SkillRoots and Interpreters above are closed for the same
        // reason, not merely because they are collections.
        //
        // Enabled and PlatformIsolationAcknowledged stay bound: they cannot widen
        // anything, they only switch the feature off or acknowledge the platform
        // limits.
        "Skills.Scripts.AllowStoredScripts",
        "Skills.Scripts.EnvironmentAllowList",
        "Attachments.AllowedMediaTypes",

        // A set, like AllowedMediaTypes; its binding is covered by Provider_file_providers_bind_from_configuration.
        "Attachments.ProviderFiles.Providers",
        "Identity.LegacyApiKeyPrefixes",

        // The generic int sentinel is "(current ?? 0) + 7"; this field's own
        // TraconOptionsValidator floor is TruncatingAIFunction.MinimumEnvelopeBytes
        // (57 at time of writing) — the generic +7 sentinel would fail that
        // check before the scan ever reads the bound value back. Covered
        // directly by DefaultMaxOutputBytes_binds_from_configuration below.
        "Tools.DefaultMaxOutputBytes",
    };

    [Fact]
    public void Every_scalar_field_in_TraconOptions_tree_is_bound_from_configuration()
    {
        var configValues = new Dictionary<string, string?>(StringComparer.Ordinal);
        var expectations = new List<(string Path, PropertyInfo Property, object Expected)>();

        Collect(new TraconOptions(), TraconOptions.SectionName, [], configValues, expectations);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(configValues).Build();
        var services = new ServiceCollection();
        services.AddTracon(configuration.GetSection(TraconOptions.SectionName));

        using var provider = services.BuildServiceProvider();
        var bound = provider.GetRequiredService<IOptions<TraconOptions>>().Value;

        var failures = new List<string>();

        foreach (var (path, property, expected) in expectations)
        {
            var actual = ResolveValue(bound, path, property);

            if (!Equals(actual, expected))
            {
                failures.Add($"'{path}': expected '{expected}', got '{actual}' — may have been forgotten in Bind().");
            }
        }

        failures.ShouldBeEmpty(customMessage: string.Join('\n', failures));
    }

    /// <summary>Excluded from the generic scan above: a set is not a scalar.</summary>
    [Fact]
    public void Provider_file_providers_bind_from_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Tracon:Attachments:ProviderFiles:Providers:0"] = "openai-responses",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddTracon(configuration.GetSection(TraconOptions.SectionName));

        using var provider = services.BuildServiceProvider();
        var providers = provider.GetRequiredService<IOptions<TraconOptions>>().Value.Attachments.ProviderFiles.Providers;

        providers.ShouldBe(["openai-responses"]);
        providers.Contains("OpenAI-Responses").ShouldBeTrue("Provider names are matched without case.");
    }

    /// <summary>
    /// Excluded from the generic scan above (see <see cref="ExcludedPaths"/>);
    /// covered directly here with a value that clears the field's own
    /// validation floor.
    /// </summary>
    [Fact]
    public void DefaultMaxOutputBytes_binds_from_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [$"{TraconOptions.SectionName}:Tools:DefaultMaxOutputBytes"] = "500",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddTracon(configuration.GetSection(TraconOptions.SectionName));

        using var provider = services.BuildServiceProvider();
        var bound = provider.GetRequiredService<IOptions<TraconOptions>>().Value;

        bound.Tools.DefaultMaxOutputBytes.ShouldBe(500);
    }

    /// <summary>
    /// A number the binder cannot read used to leave the default in place, so
    /// <c>"10MB"</c> kept the output size unbounded. The host must refuse to start and
    /// name the key and the text.
    /// </summary>
    [Fact]
    public void DefaultMaxOutputBytes_text_that_is_not_a_number_fails_at_startup()
    {
        var failure = SectionBinding.FailsAtStartup(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Tracon:Tools:DefaultMaxOutputBytes"] = "10MB",
        });

        failure.Message.ShouldContain("Tracon:Tools:DefaultMaxOutputBytes");
        failure.Message.ShouldContain("'10MB'");
    }

    /// <summary>
    /// <c>RequireTenantPolicy</c> is a fail-closed switch: a typo such as "yes" must stop the host and not read as
    /// the default "off", which would leave a deployment that wrote the key believing tenants without a policy run
    /// no tool.
    /// </summary>
    [Fact]
    public void RequireTenantPolicy_text_that_is_not_a_boolean_fails_at_startup()
    {
        var failure = SectionBinding.FailsAtStartup(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Tracon:Tools:RequireTenantPolicy"] = "yes",
        });

        failure.Message.ShouldContain("Tracon:Tools:RequireTenantPolicy");
    }

    private static void Collect(
        object instance,
        string configPrefix,
        string[] propertyPath,
        Dictionary<string, string?> configValues,
        List<(string Path, PropertyInfo Property, object Expected)> expectations)
    {
        foreach (var property in instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0 || !property.CanRead)
            {
                continue;
            }

            var path = propertyPath.Length == 0 ? property.Name : string.Join('.', propertyPath) + "." + property.Name;

            if (ExcludedPaths.Contains(path))
            {
                continue;
            }

            var value = property.GetValue(instance);

            if (IsLeafType(property.PropertyType))
            {
                if (!property.CanWrite)
                {
                    continue;
                }

                var (configValue, expected) = FormattedSentinels.TryGetValue(path, out var formatted)
                    ? (formatted, formatted)
                    : GenerateSentinel(property.PropertyType, value);
                configValues[configPrefix + ":" + property.Name] = configValue;
                expectations.Add((path, property, expected));
                continue;
            }

            if (IsRecursableOptionType(property.PropertyType) && value is not null)
            {
                Collect(value, configPrefix + ":" + property.Name, [.. propertyPath, property.Name], configValues, expectations);
                continue;
            }

            throw new InvalidOperationException(
                $"'{path}' ({property.PropertyType}) is neither a scalar nor a known nested-options type. " +
                "It must be brought into Bind() scope (leaf) or added to ExcludedPaths with a reason.");
        }
    }

    private static object ResolveValue(object root, string path, PropertyInfo leafProperty)
    {
        var segments = path.Split('.');
        var current = root;

        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = current.GetType().GetProperty(segments[i])!.GetValue(current)!;
        }

        return leafProperty.GetValue(current)!;
    }

    private static bool IsLeafType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;

        return underlying == typeof(bool)
            || underlying == typeof(int)
            || underlying == typeof(long)
            || underlying == typeof(double)
            || underlying == typeof(decimal)
            || underlying == typeof(string)
            || underlying == typeof(TimeSpan)
            || underlying.IsEnum;
    }

    private static bool IsRecursableOptionType(Type type)
        => type.IsClass
            && string.Equals(type.Namespace, "Tracon", StringComparison.Ordinal)
            && type.Name.StartsWith("Tracon", StringComparison.Ordinal)
            && type.Name.EndsWith("Options", StringComparison.Ordinal)
            && type.GetConstructor(Type.EmptyTypes) is not null;

    private static (string ConfigValue, object Expected) GenerateSentinel(Type propertyType, object? current)
    {
        var underlying = Nullable.GetUnderlyingType(propertyType) ?? propertyType;

        if (underlying == typeof(bool))
        {
            var next = current is not true;

            return (next.ToString(), next);
        }

        if (underlying == typeof(int))
        {
            var next = (current as int? ?? 0) + 7;

            return (next.ToString(CultureInfo.InvariantCulture), next);
        }

        if (underlying == typeof(long))
        {
            var next = (current as long? ?? 0L) + 7L;

            return (next.ToString(CultureInfo.InvariantCulture), next);
        }

        if (underlying == typeof(double))
        {
            var next = (current as double? ?? 0d) + 0.0123;

            return (next.ToString(CultureInfo.InvariantCulture), next);
        }

        if (underlying == typeof(decimal))
        {
            var next = (current as decimal? ?? 0m) + 0.5m;

            return (next.ToString(CultureInfo.InvariantCulture), next);
        }

        if (underlying == typeof(TimeSpan))
        {
            var next = (current as TimeSpan? ?? TimeSpan.Zero) + TimeSpan.FromMinutes(7) + TimeSpan.FromSeconds(3);

            return (next.ToString(), next);
        }

        if (underlying == typeof(string))
        {
            var next = "sentinel-" + Guid.NewGuid().ToString("N")[..8];

            return (next, next);
        }

        if (underlying.IsEnum)
        {
            var values = Enum.GetValues(underlying).Cast<object>().ToArray();
            var next = values.First(candidate => !candidate.Equals(current));

            return (next.ToString()!, next);
        }

        throw new NotSupportedException($"Sentinel type not supported: {underlying}");
    }
}
