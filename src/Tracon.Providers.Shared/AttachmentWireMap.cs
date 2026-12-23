using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>What a provider library's chat client does with a file, measured on the library.</summary>
/// <remarks>
/// Each provider package states its own, and its <c>*AdapterContentMapTests</c> compares it with the body of a real
/// request, so a library upgrade that changes a row turns that test red.
/// </remarks>
internal sealed record AttachmentWireMap
{
    /// <summary>The name the provider is registered under; a refusal carries it.</summary>
    public required string ProviderName { get; init; }

    /// <summary>The API's name as a refusal and a note write it, without the word "API".</summary>
    public required string ApiName { get; init; }

    /// <summary>
    /// Whether the library sends a content item of a user message. It leaves an item it does not send out of the request
    /// without an error. Asked for every item: one that is not a file is answered with <see langword="true"/>.
    /// </summary>
    public required Func<AIContent, bool> CarriesInMessage { get; init; }

    /// <summary>
    /// Whether the library sends an inline file of a tool result as a file. It writes one it does not send as base64 text.
    /// </summary>
    public required Func<AIContent, bool> CarriesInToolResult { get; init; }

    /// <summary>Whether a <c>text/*</c> file goes as its text: the library has no part for it, and the model can read it.</summary>
    public bool SendsTextFilesAsText { get; init; }

    /// <summary>Whether the library sends a message of its own type whatever the message's contents say.</summary>
    public Func<ChatMessage, bool> SendsMessageAsIs { get; init; } = static _ => false;
}
