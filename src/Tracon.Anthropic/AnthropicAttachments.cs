using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>What the Anthropic library's chat client sends of a file.</summary>
/// <remarks>
/// It maps an image, a PDF document and a <c>text/*</c> file held inline, an image or a PDF address, and a hosted file. It
/// leaves everything else of a message out without an error, and writes everything else of a tool result as base64 text.
/// </remarks>
internal static class AnthropicAttachments
{
    /// <summary>The map of the Messages API.</summary>
    /// <param name="providerName">The name the provider is registered under.</param>
    /// <returns>The map.</returns>
    public static AttachmentWireMap Map(string providerName) => new()
    {
        ProviderName = providerName,
        ApiName = "Anthropic Messages",
        CarriesInMessage = static content => content.RawRepresentation is ContentBlockParam || IsMapped(content),
        CarriesInToolResult = static content => content.RawRepresentation is Block || IsMapped(content),
    };

    private static bool IsMapped(AIContent content) => content switch
    {
        DataContent data => data.HasTopLevelMediaType("image") || data.HasTopLevelMediaType("text") || IsPdf(data.MediaType),
        UriContent uri => uri.HasTopLevelMediaType("image") || IsPdf(uri.MediaType),
        _ => true,
    };

    // The library compares the whole type: one with a parameter is not a PDF to it.
    private static bool IsPdf(string mediaType) => string.Equals(mediaType, "application/pdf", StringComparison.OrdinalIgnoreCase);
}
