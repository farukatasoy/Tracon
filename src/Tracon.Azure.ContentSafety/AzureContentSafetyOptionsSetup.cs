using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Reads the <c>Tracon:ContentGuard:AzureContentSafety</c> section into the options, once.</summary>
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

        AzureContentSafetyBuilderExtensions.Bind(configuration.GetSection(AzureContentSafetyOptions.SectionName), options);
    }
}
