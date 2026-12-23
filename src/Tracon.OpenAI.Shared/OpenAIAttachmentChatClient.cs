using System.Text;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Tracon;

/// <summary>
/// Gets the files of a request into a form the OpenAI adapter sends: a text file goes as text, and a file the adapter
/// has no part for is refused or replaced, never left out without a word.
/// </summary>
/// <remarks>
/// <para>
/// The adapter drops a content item it cannot map without an error, so the model answered a question about a file it
/// never received and the run was a success. It maps an image and a PDF document held inline, an image address and a
/// hosted file on both surfaces; WAV and MP3 audio on Chat Completions only; and a PDF address on the Responses API only.
/// </para>
/// <para>
/// A <c>text/*</c> file is sent as text. Anything else the surface does not map fails the call when it is part of this
/// turn (<see cref="TraconAttachmentUnsupportedException"/>), before anything is sent, so a fallback link that can read
/// it is tried. A file of an earlier turn, or of a message a context provider added, is replaced by a short note:
/// refusing it would fail every later turn of a conversation that once held such a file.
/// </para>
/// <para>
/// A file belongs to this turn when the caller's input holds it and no answer of the model follows it. A message read from
/// the conversation history is stamped as such; a client that keeps the history itself sends earlier turns as input,
/// followed by the answers they got. A call another part of the run makes, such as a loop judge or the compaction
/// summarizer, is never the caller's turn: it quotes the input, so the file goes as a note.
/// </para>
/// <para>
/// It sits right above the provider client, below the content guards: a guard reads the file as a file
/// (<see cref="TextFiles"/>) and masks or refuses it before this change. The caller's messages are never changed, because
/// the next model of a fallback chain and the conversation history hold the same instances.
/// </para>
/// <para>
/// The text of a text file is read by its byte order mark, and as UTF-8 without one. A byte that is not valid becomes the
/// replacement character: the model sees that something is there.
/// </para>
/// </remarks>
/// <param name="innerClient">The provider client.</param>
/// <param name="providerName">The name the provider is registered under; a refusal carries it.</param>
/// <param name="responsesApi"><see langword="true"/> for the Responses API, <see langword="false"/> for Chat Completions.</param>
internal sealed class OpenAIAttachmentChatClient(IChatClient innerClient, string providerName, bool responsesApi)
    : DelegatingChatClient(innerClient)
{
    private const int MaxNameLength = 200;

    private const int MaxMediaTypeLength = 128;

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => await base.GetResponseAsync(Prepare(messages), options, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base
            .GetStreamingResponseAsync(Prepare(messages), options, cancellationToken)
            .ConfigureAwait(false))
        {
            yield return update;
        }
    }

    private IReadOnlyList<ChatMessage> Prepare(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        List<ChatMessage>? changed = null;
        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var quoting = TraconRunContext.Current?.SideChannelFallback is not null;
        var lastAnswer = LastAnswer(list);

        for (var index = 0; index < list.Count; index++)
        {
            if (Prepare(list[index], refusable: !quoting && index > lastAnswer) is { } message)
            {
                changed ??= [.. list];
                changed[index] = message;
            }
        }

        return changed ?? list;
    }

    // Null when the message goes as it is.
    private ChatMessage? Prepare(ChatMessage message, bool refusable)
    {
        // The Chat Completions adapter sends a message of its own type as it is, whatever the contents say.
        var sentAsIs = !responsesApi && message.RawRepresentation is OpenAI.Chat.ChatMessage;
        List<AIContent>? contents = null;

        for (var index = 0; index < message.Contents.Count; index++)
        {
            var content = message.Contents[index];
            string text;

            if (TextFiles.Find(content) is { } file)
            {
                text = TextOf(file);
            }
            else if (!sentAsIs && message.Role == ChatRole.User && !IsSent(content))
            {
                if (refusable && message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.External)
                {
                    throw Refusal(content);
                }

                text = Note(content);
            }
            else
            {
                continue;
            }

            contents ??= [.. message.Contents];
            contents[index] = new TextContent(text) { AdditionalProperties = content.AdditionalProperties };
        }

        if (contents is null)
        {
            return null;
        }

        var copy = message.Clone();
        copy.Contents = contents;

        return copy;
    }

    // The index of the last message in which the model answered. A message that only calls tools or asks for input is part
    // of the turn that is running, and a context provider adds its own messages after the input, an assistant one included.
    private static int LastAnswer(IReadOnlyList<ChatMessage> messages)
    {
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            var message = messages[index];

            if (message.Role == ChatRole.Assistant
                && message.GetAgentRequestMessageSourceType() != AgentRequestMessageSourceType.AIContextProvider
                && !message.Contents.Any(static content => content is ToolCallContent or InputRequestContent)
                && message.Contents.Any(static content => content is TextContent or DataContent or UriContent))
            {
                return index;
            }
        }

        return -1;
    }

    // What the adapter maps in a user message, measured on the library.
    private bool IsSent(AIContent content)
    {
        // A part of the adapter's own type goes out as it is. OPENAI001: the library marks its Responses types as
        // experimental; they are only matched here.
#pragma warning disable OPENAI001
        var isAdapterPart = responsesApi
            ? content.RawRepresentation is ResponseContentPart or ResponseItem
            : content.RawRepresentation is OpenAI.Chat.ChatMessageContentPart;
#pragma warning restore OPENAI001

        if (isAdapterPart)
        {
            return true;
        }

        return content switch
        {
            DataContent data => data.HasTopLevelMediaType("image")
                || IsPdf(data.MediaType)
                || (!responsesApi
                    && (string.Equals(data.MediaType, "audio/mpeg", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(data.MediaType, "audio/wav", StringComparison.OrdinalIgnoreCase))),
            UriContent uri => uri.HasTopLevelMediaType("image") || (responsesApi && IsPdf(uri.MediaType)),
            _ => true,
        };
    }

    private static bool IsPdf(string mediaType) => mediaType.StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase);

    // The provider, the surface and the media type: never the file's name, content or address, since a run record keeps this.
    private TraconAttachmentUnsupportedException Refusal(AIContent content)
    {
        var mediaType = MediaTypeOf(content);
        var surface = responsesApi ? "Responses" : "Chat Completions";

        return new TraconAttachmentUnsupportedException(
            $"Provider '{providerName}' cannot send an attachment of media type '{mediaType}' on the {surface} API, " +
            "so the request was not sent. Send the file in a type the model reads, or add a fallback to a model whose " +
            "provider can read it.")
        {
            ProviderName = providerName,
            MediaType = mediaType,
        };
    }

    private static string Note(AIContent content)
    {
        var mediaType = MediaTypeOf(content);
        var name = content is DataContent data ? data.Name : null;

        if (string.IsNullOrWhiteSpace(name))
        {
            return $"[An attachment of type {mediaType} is not included: this model cannot read it.]";
        }

        // A caller chose the name. It stays one short line.
        var line = string.Create(Math.Min(name.Length, MaxNameLength), name, static (span, source) =>
        {
            for (var index = 0; index < span.Length; index++)
            {
                span[index] = char.IsControl(source[index]) || char.IsSurrogate(source[index]) ? ' ' : source[index];
            }
        });

        return $"[The attachment \"{line}\" of type {mediaType} is not included: this model cannot read it.]";
    }

    private static string MediaTypeOf(AIContent content)
    {
        var mediaType = content switch
        {
            DataContent data => data.MediaType,
            UriContent uri => uri.MediaType,
            _ => "unknown",
        };

        return mediaType.Length <= MaxMediaTypeLength ? mediaType : mediaType[..MaxMediaTypeLength];
    }

    private static string TextOf(DataContent file)
    {
        using var reader = new StreamReader(new MemoryStream(file.Data.ToArray()), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();

        return string.IsNullOrWhiteSpace(file.Name) ? text : $"File: {file.Name}\n\n{text}";
    }
}
