using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Validates <see cref="AzureContentSafetyOptions"/> when the host starts.</summary>
/// <remarks>Messages carry neither the API key nor the endpoint address.</remarks>
internal sealed class AzureContentSafetyOptionsValidator(IConfiguration? configuration = null)
    : IValidateOptions<AzureContentSafetyOptions>
{
    internal const int MaximumMaxRetries = 10;
    internal const int MaximumMaxSegmentsPerText = 10_000;

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, AzureContentSafetyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string>? failures = null;

        ValidateEndpoint(options, ref failures);
        ValidateCredential(options, ref failures);

        if (!options.PromptShields && !options.TextModeration && !options.ImageModeration)
        {
            (failures ??= []).Add(
                $"{Member(nameof(AzureContentSafetyOptions.PromptShields))}, {Member(nameof(AzureContentSafetyOptions.TextModeration))} " +
                $"and {Member(nameof(AzureContentSafetyOptions.ImageModeration))} are all off: the guard would inspect nothing. " +
                "Turn one on, or remove the guard registration.");
        }

        Threshold(options.SeverityThreshold, nameof(AzureContentSafetyOptions.SeverityThreshold), ref failures);
        Threshold(options.HateThreshold, nameof(AzureContentSafetyOptions.HateThreshold), ref failures);
        Threshold(options.SelfHarmThreshold, nameof(AzureContentSafetyOptions.SelfHarmThreshold), ref failures);
        Threshold(options.SexualThreshold, nameof(AzureContentSafetyOptions.SexualThreshold), ref failures);
        Threshold(options.ViolenceThreshold, nameof(AzureContentSafetyOptions.ViolenceThreshold), ref failures);

        if (!TimerPeriod.IsValidHttpTimeout(options.RequestTimeout))
        {
            (failures ??= []).Add(TimerPeriod.HttpTimeoutFailure(
                Member(nameof(AzureContentSafetyOptions.RequestTimeout)), options.RequestTimeout));
        }

        Range(options.MaxRetries, 0, MaximumMaxRetries, nameof(AzureContentSafetyOptions.MaxRetries), ref failures);
        Range(options.MaxSegmentsPerText, 1, MaximumMaxSegmentsPerText, nameof(AzureContentSafetyOptions.MaxSegmentsPerText), ref failures);
        Range(options.VerdictCacheSize, 0, int.MaxValue, nameof(AzureContentSafetyOptions.VerdictCacheSize), ref failures);

        if (options.VerdictCacheDuration <= TimeSpan.Zero)
        {
            (failures ??= []).Add(
                $"{Member(nameof(AzureContentSafetyOptions.VerdictCacheDuration))} must be positive; set " +
                $"{Member(nameof(AzureContentSafetyOptions.VerdictCacheSize))} to 0 to turn the cache off. " +
                $"Actual value: {options.VerdictCacheDuration}.");
        }

        return failures is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidateEndpoint(AzureContentSafetyOptions options, ref List<string>? failures)
    {
        var member = Member(nameof(AzureContentSafetyOptions.Endpoint));

        if (options.Endpoint is not { } endpoint)
        {
            (failures ??= []).Add(
                $"{member} cannot be empty. Give the '{AzureContentSafetyOptions.SectionName}:{nameof(AzureContentSafetyOptions.Endpoint)}' " +
                "option in the form 'https://<resource-name>.cognitiveservices.azure.com/'.");

            return;
        }

        if (!endpoint.IsAbsoluteUri ||
            (!IsScheme(endpoint, Uri.UriSchemeHttps) && !IsScheme(endpoint, Uri.UriSchemeHttp)) ||
            endpoint.Query.Length > 0 ||
            endpoint.Fragment.Length > 0)
        {
            (failures ??= []).Add($"{member} must be an absolute http or https address without a query or a fragment.");

            return;
        }

        if (options.CredentialFactory is not null && !IsScheme(endpoint, Uri.UriSchemeHttps) && !endpoint.IsLoopback)
        {
            (failures ??= []).Add(
                $"{member} must use https when {Member(nameof(AzureContentSafetyOptions.CredentialFactory))} is set: " +
                "a bearer token is not sent over plain http.");
        }
    }

    private static bool IsScheme(Uri endpoint, string scheme)
        => string.Equals(endpoint.Scheme, scheme, StringComparison.OrdinalIgnoreCase);

    private void ValidateCredential(AzureContentSafetyOptions options, ref List<string>? failures)
    {
        OptionText.AddWhenOnlyWhiteSpace(
            options.ApiKeyConfigurationName,
            nameof(AzureContentSafetyOptions),
            nameof(AzureContentSafetyOptions.ApiKeyConfigurationName),
            ref failures);
        OptionText.AddWhenOnlyWhiteSpace(
            options.Audience,
            nameof(AzureContentSafetyOptions),
            nameof(AzureContentSafetyOptions.Audience),
            ref failures);

        if (options.CredentialFactory is not null)
        {
            if (!string.IsNullOrWhiteSpace(options.ApiKeyConfigurationName))
            {
                (failures ??= []).Add(
                    $"{Member(nameof(AzureContentSafetyOptions.ApiKeyConfigurationName))} cannot be used with " +
                    $"{Member(nameof(AzureContentSafetyOptions.CredentialFactory))}: the credential wins over a key, so the " +
                    "name would never be read. Remove one of the two.");
            }

            return;
        }

        var named = string.IsNullOrWhiteSpace(options.ApiKeyConfigurationName)
            ? null
            : configuration?[options.ApiKeyConfigurationName];
        var key = string.IsNullOrWhiteSpace(named) ? options.ApiKey : named;

        if (string.IsNullOrWhiteSpace(key))
        {
            (failures ??= []).Add(
                $"{Member(nameof(AzureContentSafetyOptions.ApiKey))}, {Member(nameof(AzureContentSafetyOptions.ApiKeyConfigurationName))} " +
                $"or {Member(nameof(AzureContentSafetyOptions.CredentialFactory))} must give a credential. Keep the key in " +
                "`dotnet user-secrets`, an environment variable or a secret manager.");
        }
        else if (OutboundApiKey.Refusal(Member(nameof(AzureContentSafetyOptions.ApiKey)), key) is { } refusal)
        {
            (failures ??= []).Add(refusal);
        }
    }

    private static void Threshold(int? value, string member, ref List<string>? failures)
    {
        // The service rates 0, 2, 4 and 6: a threshold above 6 would block nothing, and 0 would block everything.
        if (value is { } threshold)
        {
            Range(threshold, 1, 6, member, ref failures);
        }
    }

    private static void Range(int value, int minimum, int maximum, string member, ref List<string>? failures)
    {
        if (value < minimum || value > maximum)
        {
            (failures ??= []).Add($"{Member(member)} must be between {minimum} and {maximum}. Actual value: {value}.");
        }
    }

    private static string Member(string name) => $"{nameof(AzureContentSafetyOptions)}.{name}";
}
