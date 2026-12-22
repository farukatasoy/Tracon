using System.Globalization;

namespace Tracon;

/// <summary>The settings a cached verdict depends on.</summary>
internal static class AzureContentSafetyFingerprint
{
    public static string Of(AzureContentSafetyOptions options)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{options.Endpoint?.AbsoluteUri}|{AzureContentSafetyClient.ApiVersion}|" +
            $"{ContentCategories.Threshold(options, 0)},{ContentCategories.Threshold(options, 1)}," +
            $"{ContentCategories.Threshold(options, 2)},{ContentCategories.Threshold(options, 3)}");
}
