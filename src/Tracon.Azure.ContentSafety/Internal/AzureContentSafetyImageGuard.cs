namespace Tracon;

/// <summary>The four-category image moderation, as an <see cref="IMediaContentGuard"/>.</summary>
/// <remarks>
/// Content that does not declare an image type is not this guard's job. An image it cannot have rated is blocked.
/// </remarks>
internal sealed class AzureContentSafetyImageGuard(
    AzureContentSafetyOptions options,
    AzureContentSafetyClient client,
    VerdictCache cache,
    AzureContentSafetyMetrics metrics) : IMediaContentGuard
{
    public string Name => AzureContentSafetyTextGuard.GuardName;

    public async ValueTask<ContentGuardResult> InspectAsync(
        MediaGuardContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!options.ImageModeration || !context.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return ContentGuardResult.Allow;
        }

        if (context.Data.Length > ImageSignature.MaxImageBytes)
        {
            return NotInspectable("The image is larger than the 4 MB Azure AI Content Safety takes.");
        }

        if (!ImageSignature.IsReadable(context.Data.Span))
        {
            return NotInspectable("The content is not a JPEG, PNG, GIF, BMP, TIFF or WEBP image.");
        }

        var key = VerdictCache.KeyFor(context.TenantId, "image", AzureContentSafetyFingerprint.Of(options), context.Data.Span);

        if (cache.Allowed(key))
        {
            metrics.RecordCacheHit(AzureContentSafetyClient.AnalyzeImageOperation);

            return ContentGuardResult.Allow;
        }

        if (await client.AnalyzeImageAsync(context.Data, cancellationToken).ConfigureAwait(false) is not { } response)
        {
            return NotInspectable("Azure AI Content Safety refused the image (HTTP 400).");
        }

        var verdict = ContentCategories.Judge(response, options, image: true);

        if (verdict.Action == ContentGuardAction.Allow)
        {
            cache.Allow(key);
        }

        return verdict;
    }

    private static ContentGuardResult NotInspectable(string reason)
        => ContentGuardResult.Block(AzureContentSafetyRuleNames.ImageNotInspectable, reason);
}
