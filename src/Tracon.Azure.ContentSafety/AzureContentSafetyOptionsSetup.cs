using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Reads the <c>Tracon:ContentGuard:AzureContentSafety</c> section by hand, so the package stays AOT safe.</summary>
/// <remarks>
/// <see cref="AzureContentSafetyOptions.CredentialFactory"/> is not read: choosing a credential is a decision made in code.
/// </remarks>
internal sealed class AzureContentSafetyOptionsSetup(IConfiguration? configuration) : IConfigureOptions<AzureContentSafetyOptions>
{
    /// <inheritdoc />
    public void Configure(AzureContentSafetyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (configuration is null)
        {
            return;
        }

        var section = configuration.GetSection(AzureContentSafetyOptions.SectionName);
        var read = ConfigurationValueReader.For(section, options);

        read.Uri(
            nameof(AzureContentSafetyOptions.Endpoint),
            static o => o.Endpoint,
            static (o, v) => o.Endpoint = v);

        if (section[nameof(AzureContentSafetyOptions.ApiKey)] is { Length: > 0 } apiKey)
        {
            options.ApiKey = apiKey;
        }

        if (section[nameof(AzureContentSafetyOptions.ApiKeyConfigurationName)] is { Length: > 0 } apiKeyConfigurationName)
        {
            options.ApiKeyConfigurationName = apiKeyConfigurationName;
        }

        read.Boolean(nameof(AzureContentSafetyOptions.PromptShields), static o => o.PromptShields, static (o, v) => o.PromptShields = v);
        read.Boolean(nameof(AzureContentSafetyOptions.TextModeration), static o => o.TextModeration, static (o, v) => o.TextModeration = v);
        read.Boolean(nameof(AzureContentSafetyOptions.ImageModeration), static o => o.ImageModeration, static (o, v) => o.ImageModeration = v);
        read.Int32(nameof(AzureContentSafetyOptions.SeverityThreshold), static o => o.SeverityThreshold, static (o, v) => o.SeverityThreshold = v);
        read.Int32(nameof(AzureContentSafetyOptions.HateThreshold), static o => o.HateThreshold, static (o, v) => o.HateThreshold = v);
        read.Int32(nameof(AzureContentSafetyOptions.SelfHarmThreshold), static o => o.SelfHarmThreshold, static (o, v) => o.SelfHarmThreshold = v);
        read.Int32(nameof(AzureContentSafetyOptions.SexualThreshold), static o => o.SexualThreshold, static (o, v) => o.SexualThreshold = v);
        read.Int32(nameof(AzureContentSafetyOptions.ViolenceThreshold), static o => o.ViolenceThreshold, static (o, v) => o.ViolenceThreshold = v);
        read.TimeSpan(nameof(AzureContentSafetyOptions.RequestTimeout), static o => o.RequestTimeout, static (o, v) => o.RequestTimeout = v);
        read.Int32(nameof(AzureContentSafetyOptions.MaxRetries), static o => o.MaxRetries, static (o, v) => o.MaxRetries = v);
        read.Int32(nameof(AzureContentSafetyOptions.MaxSegmentsPerText), static o => o.MaxSegmentsPerText, static (o, v) => o.MaxSegmentsPerText = v);
        read.Int32(nameof(AzureContentSafetyOptions.VerdictCacheSize), static o => o.VerdictCacheSize, static (o, v) => o.VerdictCacheSize = v);
        read.TimeSpan(nameof(AzureContentSafetyOptions.VerdictCacheDuration), static o => o.VerdictCacheDuration, static (o, v) => o.VerdictCacheDuration = v);
    }
}
