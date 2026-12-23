using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Gets the files of a request into a form the provider library's chat client sends: a file it has no part for is refused
/// or replaced, never left out without a word, and a file a tool returned never goes as base64 text.
/// </summary>
/// <remarks>
/// <para>
/// A library drops a content item it cannot map without an error, so the model answered a question about a file it never
/// received and the run was a success. What each library maps is measured on it and stated in an
/// <see cref="AttachmentWireMap"/>.
/// </para>
/// <para>
/// A file the library does not map fails the call when it is part of this turn
/// (<see cref="TraconAttachmentUnsupportedException"/>), before anything is sent, so a fallback link that can read it is
/// tried. A file of an earlier turn, or of a message a context provider added, is replaced by a short note: refusing it
/// would fail every later turn of a conversation that once held such a file. Which files belong to the turn is decided
/// by <see cref="TurnFiles"/>.
/// </para>
/// <para>
/// A call another part of the run makes, such as a loop judge or the compaction summarizer, is never the caller's turn: it
/// quotes the input, so the file goes as a note.
/// </para>
/// <para>
/// A file in a tool result has another failure: a library with no part for it writes the bytes as base64 text, which costs
/// tokens and which no model reads as a file. It is replaced by a note that says the model did not see it. A tool result
/// read back from a stored conversation is plain JSON, and a file in it would go as base64 text with every library, so it
/// is replaced by a note as well.
/// </para>
/// <para>
/// It sits right above the library's client, below the content guards: a guard reads the file as a file and masks or
/// refuses it before this change. The caller's messages are never changed, because the next model of a fallback chain and
/// the conversation history hold the same instances.
/// </para>
/// </remarks>
/// <param name="innerClient">The library's chat client.</param>
/// <param name="map">What the library sends.</param>
internal sealed class AttachmentChatClient(IChatClient innerClient, AttachmentWireMap map)
    : DelegatingChatClient(innerClient), ITurnFileCheck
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

    /// <inheritdoc />
    public void Check(IReadOnlyList<ChatMessage> messages) => Prepare(messages);

    private IReadOnlyList<ChatMessage> Prepare(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        List<ChatMessage>? changed = null;
        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var quoting = TraconRunContext.Current?.SideChannelFallback is not null;
        var lastAnswer = TurnFiles.LastAnswer(list);

        for (var index = 0; index < list.Count; index++)
        {
            if (Prepare(list[index], refusable: !quoting && TurnFiles.BelongToTurn(list[index], index, lastAnswer)) is { } message)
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
        var sentAsIs = map.SendsMessageAsIs(message);
        List<AIContent>? contents = null;

        for (var index = 0; index < message.Contents.Count; index++)
        {
            var content = message.Contents[index];
            AIContent replacement;

            if (map.SendsTextFilesAsText && TextFiles.Find(content) is { } file)
            {
                replacement = new TextContent(TextOf(file)) { AdditionalProperties = content.AdditionalProperties };
            }
            else if (sentAsIs)
            {
                continue;
            }
            else if (content is FunctionResultContent function)
            {
                if (WithoutBase64(function.Result) is not { } result)
                {
                    continue;
                }

                replacement = new FunctionResultContent(function.CallId, result)
                {
                    Exception = function.Exception,
                    AdditionalProperties = function.AdditionalProperties,
                };
            }
            else if (message.Role == ChatRole.User && !map.CarriesInMessage(content))
            {
                if (refusable)
                {
                    throw Refusal(content);
                }

                replacement = new TextContent(Note(content)) { AdditionalProperties = content.AdditionalProperties };
            }
            else
            {
                continue;
            }

            contents ??= [.. message.Contents];
            contents[index] = replacement;
        }

        if (contents is null)
        {
            return null;
        }

        var copy = message.Clone();
        copy.Contents = contents;

        return copy;
    }

    // Null when the result goes as it is.
    private object? WithoutBase64(object? result)
    {
        switch (result)
        {
            case AIContent single:
                return GoesAsBase64(single) is { } only ? ToolNote(only) : null;

            case IEnumerable<AIContent> sequence:
                // Read once: a sequence that is not a list may not give its items a second time.
                var items = sequence as IReadOnlyList<AIContent> ?? [.. sequence];
                List<AIContent>? replaced = null;

                for (var index = 0; index < items.Count; index++)
                {
                    if (GoesAsBase64(items[index]) is { } file)
                    {
                        replaced ??= [.. items];
                        replaced[index] = new TextContent(ToolNote(file));
                    }
                }

                return replaced ?? (ReferenceEquals(items, sequence) ? null : items);

            case JsonElement stored:
                return StoredToolFiles.WithoutFiles(stored, StoredNote);

            default:
                return null;
        }
    }

    /// <summary>The inline file a library writes as base64 text; <see langword="null"/> for content that goes another way.</summary>
    private DataContent? GoesAsBase64(AIContent? content)
        => content switch
        {
            DataContent data when !map.CarriesInToolResult(data) => data,
            UriContent { Uri: { IsAbsoluteUri: true, Scheme: "data" } } uri when !map.CarriesInToolResult(uri)
                => new DataContent(uri.Uri.OriginalString, uri.MediaType),
            _ => null,
        };

    // The provider, the API and the media type: never the file's name, content or address, since a run record keeps this.
    private TraconAttachmentUnsupportedException Refusal(AIContent content)
    {
        var mediaType = MediaTypeOf(content);

        return new TraconAttachmentUnsupportedException(
            $"Provider '{map.ProviderName}' cannot send an attachment of media type '{mediaType}' on the {map.ApiName} API, " +
            "so the request was not sent. Send the file in a type the model reads, or add a fallback to a model whose " +
            "provider can read it.")
        {
            ProviderName = map.ProviderName,
            MediaType = mediaType,
        };
    }

    private static string Note(AIContent content)
    {
        var mediaType = MediaTypeOf(content);

        return ShortName(content switch
        {
            DataContent data => data.Name,
            HostedFileContent hosted => hosted.Name,
            _ => null,
        }) is { } name
            ? $"[The attachment \"{name}\" of type {mediaType} is not included: this model cannot read it.]"
            : $"[An attachment of type {mediaType} is not included: this model cannot read it.]";
    }

    private string ToolNote(DataContent file)
        => $"[The tool returned {Described(file.Name, MediaTypeOf(file), file.Data.Length)}. The model did not see the file: " +
            $"the {map.ApiName} API cannot carry it in a tool result.]";

    private static string StoredNote(string? name, string mediaType, long bytes)
        => $"[The tool returned {Described(name, Shortened(mediaType), bytes)} earlier in this conversation. The file is not included.]";

    private static string Described(string? name, string mediaType, long bytes)
        => ShortName(name) is { } line
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"a file \"{line}\" of type {mediaType} ({bytes} bytes)")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"a file of type {mediaType} ({bytes} bytes)");

    // A caller or a tool chose the name. It stays one short line.
    private static string? ShortName(string? name)
        => string.IsNullOrWhiteSpace(name)
            ? null
            : string.Create(Math.Min(name.Length, MaxNameLength), name, static (span, source) =>
            {
                for (var index = 0; index < span.Length; index++)
                {
                    span[index] = char.IsControl(source[index]) || char.IsSurrogate(source[index]) ? ' ' : source[index];
                }
            });

    private static string MediaTypeOf(AIContent content)
        => Shortened(content switch
        {
            DataContent data => data.MediaType,
            UriContent uri => uri.MediaType,
            HostedFileContent { MediaType: { } mediaType } => mediaType,
            _ => "unknown",
        });

    private static string Shortened(string mediaType)
        => mediaType.Length <= MaxMediaTypeLength ? mediaType : mediaType[..MaxMediaTypeLength];

    // Read by its byte order mark, and as UTF-8 without one. A byte that is not valid becomes the replacement character:
    // the model sees that something is there.
    private static string TextOf(DataContent file)
    {
        using var reader = new StreamReader(new MemoryStream(file.Data.ToArray()), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();

        return string.IsNullOrWhiteSpace(file.Name) ? text : $"File: {file.Name}\n\n{text}";
    }
}
