using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Tracon;

/// <summary>What the Microsoft.Extensions.AI OpenAI adapter sends of a file, on each of its two APIs.</summary>
/// <remarks>
/// It maps an image and a PDF document held inline, an image address and a hosted file on both APIs; WAV and MP3 audio on
/// Chat Completions only; and a PDF address on the Responses API only. It has no part for a <c>text/*</c> file, which goes
/// as text. A file in a tool result is a file part on the Responses API and base64 text on Chat Completions.
/// </remarks>
internal static class OpenAIAttachments
{
    /// <summary>The map of one API.</summary>
    /// <param name="providerName">The name the provider is registered under.</param>
    /// <param name="responsesApi"><see langword="true"/> for the Responses API, <see langword="false"/> for Chat Completions.</param>
    /// <returns>The map.</returns>
    public static AttachmentWireMap Map(string providerName, bool responsesApi) => new()
    {
        ProviderName = providerName,
        ApiName = responsesApi ? "Responses" : "Chat Completions",
        SendsTextFilesAsText = true,
        CarriesInMessage = responsesApi ? IsSentOnResponses : IsSentOnChat,
        CarriesInToolResult = _ => responsesApi,
        SendsMessageAsIs = message => !responsesApi && message.RawRepresentation is OpenAI.Chat.ChatMessage,
    };

    private static bool IsSentOnChat(AIContent content)
        => content.RawRepresentation is OpenAI.Chat.ChatMessageContentPart || content switch
        {
            DataContent data => data.HasTopLevelMediaType("image")
                || IsPdf(data.MediaType)
                || string.Equals(data.MediaType, "audio/mpeg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(data.MediaType, "audio/wav", StringComparison.OrdinalIgnoreCase),
            UriContent uri => uri.HasTopLevelMediaType("image"),
            _ => true,
        };

    private static bool IsSentOnResponses(AIContent content)
    {
        // A part of the adapter's own type goes out as it is. OPENAI001: the library marks its Responses types as
        // experimental; they are only matched here.
#pragma warning disable OPENAI001
        if (content.RawRepresentation is ResponseContentPart or ResponseItem)
        {
            return true;
        }
#pragma warning restore OPENAI001

        return content switch
        {
            DataContent data => data.HasTopLevelMediaType("image") || IsPdf(data.MediaType),
            UriContent uri => uri.HasTopLevelMediaType("image") || IsPdf(uri.MediaType),
            _ => true,
        };
    }

    private static bool IsPdf(string mediaType) => mediaType.StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase);
}
