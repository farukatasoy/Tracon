using System.Text;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Gives the model the text of a text file as text, because the OpenAI adapter has no file part for it.
/// </summary>
/// <remarks>
/// <para>
/// On both API surfaces the adapter maps an image, a PDF and, on Chat Completions, WAV and MP3 audio.
/// It leaves a <c>text/*</c> <see cref="DataContent"/> out of the request without an error, so the model answered a question
/// about a file it never received and the run was a success.
/// </para>
/// <para>
/// It sits right above the provider client, below the content guards: a guard reads the file as a file
/// (<see cref="TextFiles"/>) and masks or refuses it before this change. The caller's messages are never changed, because
/// the next model of a fallback chain and the conversation history hold the same instances.
/// </para>
/// <para>
/// The text is read by its byte order mark, and as UTF-8 without one. A byte that is not valid becomes the replacement
/// character: the model sees that something is there.
/// </para>
/// </remarks>
/// <param name="innerClient">The provider client.</param>
internal sealed class OpenAITextFileChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => base.GetResponseAsync(WithText(messages), options, cancellationToken);

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => base.GetStreamingResponseAsync(WithText(messages), options, cancellationToken);

    private static IEnumerable<ChatMessage> WithText(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        List<ChatMessage>? changed = null;
        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];

        for (var index = 0; index < list.Count; index++)
        {
            if (WithText(list[index]) is { } message)
            {
                changed ??= [.. list];
                changed[index] = message;
            }
        }

        return changed ?? list;
    }

    // Null when the message carries no text file.
    private static ChatMessage? WithText(ChatMessage message)
    {
        List<AIContent>? contents = null;

        for (var index = 0; index < message.Contents.Count; index++)
        {
            if (TextFiles.Find(message.Contents[index]) is { } file)
            {
                contents ??= [.. message.Contents];
                contents[index] = new TextContent(TextOf(file)) { AdditionalProperties = message.Contents[index].AdditionalProperties };
            }
        }

        if (contents is null)
        {
            return null;
        }

        var copy = message.Clone();
        copy.Contents = contents;

        return copy;
    }

    private static string TextOf(DataContent file)
    {
        using var reader = new StreamReader(new MemoryStream(file.Data.ToArray()), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();

        return string.IsNullOrWhiteSpace(file.Name) ? text : $"File: {file.Name}\n\n{text}";
    }
}
