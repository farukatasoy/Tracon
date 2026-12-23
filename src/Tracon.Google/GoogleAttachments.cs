using Google.GenAI.Types;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>What the Google library's chat client sends of a file.</summary>
/// <remarks>
/// It sends every inline file and every address of a message, and leaves a reference to a hosted file out without an error.
/// In a tool result it has a part for five types and writes every other file as base64 text.
/// </remarks>
internal static class GoogleAttachments
{
    /// <summary>The map of the Gemini API.</summary>
    /// <param name="providerName">The name the provider is registered under.</param>
    /// <returns>The map.</returns>
    public static AttachmentWireMap Map(string providerName) => new()
    {
        ProviderName = providerName,
        ApiName = "Gemini",
        CarriesInMessage = static content => content is not HostedFileContent || content.RawRepresentation is Part,
        CarriesInToolResult = static content => content.RawRepresentation is FunctionResponsePart || content switch
        {
            DataContent data => IsMapped(data.MediaType),
            UriContent uri => IsMapped(uri.MediaType),
            _ => true,
        },
    };

    private static bool IsMapped(string mediaType)
        => mediaType.ToUpperInvariant() is "IMAGE/PNG" or "IMAGE/JPEG" or "IMAGE/WEBP" or "APPLICATION/PDF" or "TEXT/PLAIN";
}
