using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Validates <see cref="AzureOpenAIProviderOptions"/> when the application starts.
/// </summary>
/// <remarks>
/// <para>
/// Validation is written by hand; <c>ValidateDataAnnotations()</c> relies on
/// reflection and produces <c>IL2026</c>. <c>Tracon.Azure</c> must stay AOT
/// compatible.
/// </para>
/// <para>
/// <strong>Error messages contain neither the API key nor the endpoint
/// address.</strong> Validation messages go to the log and to the startup
/// exception.
/// </para>
/// </remarks>
internal sealed class AzureOpenAIProviderOptionsValidator(IConfiguration? configuration = null) : IValidateOptions<AzureOpenAIProviderOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, AzureOpenAIProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string>? failures = null;

        // A key or an address the host names a configuration key for is read when a call is made; the host still has to
        // start with one, so a missing value stops it here as it does for a literal.
        var nameGivesKey = SetupConfigurationName.GivesUsableKey(
            configuration,
            options.ApiKeyConfigurationName,
            AzureOpenAIChatClientFactory.ApiKeyOptionName);
        var nameGivesEndpoint = SetupConfigurationName.GivesEndpoint(configuration, options.EndpointConfigurationName);

        OptionText.AddWhenOnlyWhiteSpace(options.ApiKeyConfigurationName, nameof(AzureOpenAIProviderOptions), nameof(AzureOpenAIProviderOptions.ApiKeyConfigurationName), ref failures);
        OptionText.AddWhenOnlyWhiteSpace(options.EndpointConfigurationName, nameof(AzureOpenAIProviderOptions), nameof(AzureOpenAIProviderOptions.EndpointConfigurationName), ref failures);

        // A credential factory wins over a key, so a name for the key would be read by nothing. Refused, not ignored.
        if (options.CredentialFactory is not null && !string.IsNullOrWhiteSpace(options.ApiKeyConfigurationName))
        {
            (failures ??= []).Add(
                $"{nameof(AzureOpenAIProviderOptions)}.{nameof(AzureOpenAIProviderOptions.ApiKeyConfigurationName)} cannot be used with " +
                $"{nameof(AzureOpenAIProviderOptions)}.{nameof(AzureOpenAIProviderOptions.CredentialFactory)}: a credential factory " +
                "wins over a key, so the name would never be read. Remove one of the two.");
        }

        if (options.Endpoint is null && !nameGivesEndpoint)
        {
            (failures ??= []).Add(
                $"{nameof(AzureOpenAIProviderOptions)}.{nameof(AzureOpenAIProviderOptions.Endpoint)} cannot be empty. " +
                "Azure OpenAI has no single global address; each resource has its own address. " +
                $"Give the '{AzureOpenAIProviderOptions.SectionName}:{nameof(AzureOpenAIProviderOptions.Endpoint)}' " +
                "option in the form 'https://<resource-name>.openai.azure.com/'.");
        }
        else if (options.Endpoint is { IsAbsoluteUri: false })
        {
            // The address value itself is NOT written into the message: an
            // organization's resource name exposes a topology, and validation
            // messages go to the log.
            (failures ??= []).Add(
                $"{nameof(AzureOpenAIProviderOptions)}.{nameof(AzureOpenAIProviderOptions.Endpoint)} " +
                "must be an absolute address.");
        }

        if (string.IsNullOrWhiteSpace(options.ApiKey) && options.CredentialFactory is null && !nameGivesKey)
        {
            (failures ??= []).Add(
                $"{nameof(AzureOpenAIProviderOptions)}.{nameof(AzureOpenAIProviderOptions.ApiKey)} or " +
                $"{nameof(AzureOpenAIProviderOptions)}.{nameof(AzureOpenAIProviderOptions.CredentialFactory)} " +
                "must be filled in. Give the key in the `UseAzureOpenAI(endpoint, apiKey)` call, " +
                $"define the '{AzureOpenAIProviderOptions.SectionName}:{nameof(AzureOpenAIProviderOptions.ApiKey)}' " +
                "option inside `dotnet user-secrets`, or give a " +
                $"{nameof(AzureOpenAIProviderOptions.CredentialFactory)} for a managed credential.");
        }
        else if (options.CredentialFactory is null
            && OutboundApiKey.Refusal(AzureOpenAIChatClientFactory.ApiKeyOptionName, options.ApiKey) is { } refusal)
        {
            // A credential factory wins over the key, so a key that is never sent is not judged.
            (failures ??= []).Add(refusal);
        }

        // The request timeout reaches the SDK's HTTP stack and the health
        // check's CancellationTokenSource; past int.MaxValue ms one refuses it at the
        // first request and another wraps it into a negative value.
        if (options.Timeout is { } timeout && !TimerPeriod.IsValidHttpTimeout(timeout))
        {
            (failures ??= []).Add(TimerPeriod.HttpTimeoutFailure(
                $"{nameof(AzureOpenAIProviderOptions)}.{nameof(AzureOpenAIProviderOptions.Timeout)}",
                timeout));
        }

        // The same bounds as the OpenAI package: a count past ten turns one failed call into a long wait that the circuit
        // breaker and the fallback chain above never see the end of.
        if (options.MaxRetries is { } maxRetries && maxRetries is < 0 or > OpenAIBoundedRetryPolicy.MaximumMaxRetries)
        {
            (failures ??= []).Add(
                $"{nameof(AzureOpenAIProviderOptions)}.{nameof(AzureOpenAIProviderOptions.MaxRetries)} must be from 0 to " +
                $"{OpenAIBoundedRetryPolicy.MaximumMaxRetries}. Received value: {maxRetries}.");
        }

        // A text of blanks is a typing mistake: the host would call a model called "   ". The check is on the value
        // the options hold, so a value that code assigns is refused too.
        // The messages carry the member name and the length, never the value: the audience and the deployment are
        // part of an organization's topology.
        OptionText.AddWhenOnlyWhiteSpace(options.DefaultDeployment, nameof(AzureOpenAIProviderOptions), nameof(AzureOpenAIProviderOptions.DefaultDeployment), ref failures);
        OptionText.AddWhenOnlyWhiteSpace(options.Audience, nameof(AzureOpenAIProviderOptions), nameof(AzureOpenAIProviderOptions.Audience), ref failures);

        for (var index = 0; index < options.Models.Count; index++)
        {
            if (string.IsNullOrWhiteSpace(options.Models[index]?.Name))
            {
                (failures ??= []).Add(
                    $"{nameof(AzureOpenAIProviderOptions)}.{nameof(AzureOpenAIProviderOptions.Models)}[{index}] " +
                    "deployment name cannot be empty.");
            }
        }

        return failures is null
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
