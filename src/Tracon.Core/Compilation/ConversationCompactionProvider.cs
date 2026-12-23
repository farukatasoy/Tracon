using System.Security.Cryptography;
using System.Text;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// The framework's compaction, told exactly which messages it has seen before.
/// </summary>
/// <remarks>
/// <para>
/// <c>CompactionProvider</c> keeps an index of the conversation in the session and adds the messages that follow the last one
/// it saw. It finds that message by the message's id, and by its content when one of the two has none. A content it does not
/// know, an approval's answer among them, is compared by type alone, and a context provider can add the same text to every
/// turn (a todo list, a search that found the same). The last message then equals the one it saw last, the index is taken
/// for up to date, and the turn before is handed on in place of the new one: the user's message never reached the model, and
/// an approval's answer never reached its tool.
/// </para>
/// <para>
/// Each message is therefore given an id that names its place in the conversation: a hash of what it says and of every
/// message before it. Two messages have the same id only when the conversations up to them are the same, which is what the
/// index assumes. The id is on a copy the index alone sees; what is handed on are the messages that came in.
/// </para>
/// <para>
/// An approval that was answered and whose tool ran is handed to the index as the call and its result
/// (<see cref="AnsweredApprovals"/>). The index keeps a call and its result together, but knows nothing of a request and its
/// answer: a compaction that dropped the call left an approved request with no result, which the tool-call loop refuses.
/// </para>
/// </remarks>
// MAAI001: Microsoft.Agents.AI.Compaction.* is marked "evaluation purposes only"; the same rationale as
// AgentDefinitionCompiler.Compaction.cs.
#pragma warning disable MAAI001
internal sealed class ConversationCompactionProvider(CompactionStrategy strategy, ILoggerFactory? loggerFactory) : AIContextProvider
{
    private readonly CompactionProvider _inner = new(strategy, stateKey: null, loggerFactory);

    /// <inheritdoc />
    public override IReadOnlyList<string> StateKeys => _inner.StateKeys;

    /// <inheritdoc />
    public override object? GetService(Type serviceType, object? serviceKey = null)
        => base.GetService(serviceType, serviceKey) ?? _inner.GetService(serviceType, serviceKey);

    /// <inheritdoc />
    protected override async ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        if (context.AIContext.Messages is not { } given)
        {
            return await _inner.InvokingAsync(context, cancellationToken).ConfigureAwait(false);
        }

        var originals = new Dictionary<string, ChatMessage>(StringComparer.Ordinal);
        var placed = new List<ChatMessage>();
        var place = Array.Empty<byte>();

        foreach (var message in AnsweredApprovals.AsCalls(given, withResponses: true))
        {
            place = PlaceOf(message, place);

            var copy = message.Clone();
            copy.MessageId = Convert.ToHexStringLower(place);

            // The index stamps the source of the messages it keeps; the caller's message is not its to change.
            copy.AdditionalProperties = message.AdditionalProperties is { } properties ? new AdditionalPropertiesDictionary(properties) : null;
            placed.Add(copy);
            originals[copy.MessageId] = message;
        }

        var compacted = await _inner.InvokingAsync(
            new InvokingContext(
                context.Agent,
                context.Session,
                new AIContext { Instructions = context.AIContext.Instructions, Messages = placed, Tools = context.AIContext.Tools }),
            cancellationToken).ConfigureAwait(false);

        // A summary is the index's own message and has no original.
        compacted.Messages = compacted.Messages?
            .Select(message => message.MessageId is { } id && originals.TryGetValue(id, out var original) ? original : message)
            .ToList();

        return compacted;
    }

    /// <inheritdoc />
    protected override ValueTask InvokedCoreAsync(InvokedContext context, CancellationToken cancellationToken = default)
        => _inner.InvokedAsync(context, cancellationToken);

    /// <summary>
    /// The place after one more message. Only what a message keeps through a store is read: its role and what its contents
    /// say or name. A message that reads back differently would make the index start over in every turn.
    /// </summary>
    private static byte[] PlaceOf(ChatMessage message, byte[] before)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(before);
        Append(hash, message.Role.Value);

        foreach (var content in message.Contents)
        {
            Append(hash, content.GetType().Name);
            Append(hash, content switch
            {
                TextContent text => text.Text,
                FunctionCallContent call => call.CallId,
                FunctionResultContent result => result.CallId,
                InputRequestContent request => request.RequestId,
                InputResponseContent response => response.RequestId,
                UriContent uri => uri.Uri.OriginalString,
                HostedFileContent file => file.FileId,
                _ => string.Empty,
            });

            if (content is DataContent data)
            {
                hash.AppendData(data.Data.Span);
            }
        }

        return hash.GetHashAndReset();
    }

    // The length first, so two texts never read as one.
    private static void Append(IncrementalHash hash, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        hash.AppendData(BitConverter.GetBytes(bytes.Length));
        hash.AppendData(bytes);
    }
}
#pragma warning restore MAAI001
