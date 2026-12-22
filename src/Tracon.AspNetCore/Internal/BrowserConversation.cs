using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// The part of a stored conversation a browser may be given back: what the person wrote, what the assistant answered and the
/// tool calls between them.
/// </summary>
/// <remarks>
/// <para>
/// A history holds what the model was asked. Much of that never went to the browser: the documents a run was given, a
/// context provider's memories and search results, the system text, an approval's request and answer, reasoning. The list is
/// an <strong>allow list</strong>: a kind of content nobody named here stays on the server.
/// </para>
/// <para>
/// The registered content guards mask it as they mask the run record, because the history keeps the person's text and a
/// tool's result as they were, and a surface that gives them back is a second way out for them.
/// </para>
/// </remarks>
internal static class BrowserConversation
{
    /// <summary>Reads the conversation of a session the caller may read, as a browser may see it.</summary>
    /// <param name="turn">The prepared turn; its agent reads the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="maxMessages">The most messages to return.</param>
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The messages that have something to show: the user's and the assistant's text and calls, and tool results under
    /// <see cref="ChatRole.Tool"/>. Empty when the session has no history or the authorization handler does not let the caller
    /// read it; <see cref="BrowserConversationView.Unavailable"/> when the history cannot vouch for where its messages came
    /// from.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The caller has passed the run gates, session ownership among them.
    /// </para>
    /// <para>
    /// A list that is not empty ends with an assistant message: a front end sends the conversation back with its next message,
    /// and only what follows the last assistant message is new input. A turn whose answer is not shown gets an empty one.
    /// </para>
    /// </remarks>
    public static async ValueTask<BrowserConversationView> ReadAsync(
        PreparedTurn turn,
        string sessionId,
        int maxMessages,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(httpContext);

        var services = httpContext.RequestServices;
        var chatHistory = services.GetRequiredService<ChatHistoryProvider>();

        var session = await services.GetRequiredService<AgentSessionManager>()
            .GetExistingSessionAsync(turn.Agent, sessionId, cancellationToken)
            .ConfigureAwait(false);

        if (session is null)
        {
            return BrowserConversationView.Empty;
        }

        var history = await ChatHistoryReader
            .ReadAsync(turn.Agent, session, chatHistory, cancellationToken)
            .ConfigureAwait(false);

        if (history.Count == 0)
        {
            return BrowserConversationView.Empty;
        }

        // A read of the session: the handler that guards GET /api/sessions/{id} guards it too. A refusal shows nothing, and
        // answers exactly like a session with nothing to show.
        if (await RunAuthorizationGate
                .CheckSessionAsync(
                    services.GetService<IRunAuthorizationHandler>(),
                    services.GetRequiredService<ITenantContext>(),
                    sessionId,
                    services.GetService<IRunAttributionContext>(),
                    SessionAccess.Read,
                    httpContext,
                    cancellationToken)
                .ConfigureAwait(false) is not null)
        {
            return BrowserConversationView.Empty;
        }

        // What a context provider added is told apart by its mark alone. A history provider that may not keep it, an agent
        // that may not write it, or a session such an agent has written, is not given back: unknown is not shown.
        if (!TraconHistoryProviders.IsOwn(chatHistory)
            || !turn.MarksContextMessages
            || session.StateBag.TryGetValue<string>(RunRecordingAgent.UnmarkedHistoryKey, out _, TraconCoreJsonContext.Default.Options))
        {
            return BrowserConversationView.Unknown;
        }

        var options = services.GetRequiredService<IOptions<TraconOptions>>().Value;
        var shown = Cut(Project(history), maxMessages, history.Count);
        var guards = services.GetService<ContentGuardPipeline>()?.ForAgent(turn.Agent.Name ?? turn.AgentName);
        var masked = await MaskAsync(shown, guards, turn.RecordedModelId, cancellationToken).ConfigureAwait(false);

        return new BrowserConversationView(
            options.RunRecording.RecordToolPayloads
                ? masked
                : [.. masked.Select(static item => item with { Message = WithoutToolPayloads(item.Message) })],
            Unavailable: false);
    }

    /// <summary>Every shown message of the history, with the position it comes from.</summary>
    private static List<BrowserMessage> Project(IReadOnlyList<ChatMessage> history)
    {
        var shown = new List<BrowserMessage>(history.Count);

        for (var position = 0; position < history.Count; position++)
        {
            foreach (var message in Shown(history[position]))
            {
                shown.Add(new BrowserMessage(position, message));
            }
        }

        return shown;
    }

    /// <summary>
    /// Keeps the last messages, starting at a user message when one is among them, drops a tool result whose call is not in
    /// the list, and ends the list with an assistant message.
    /// </summary>
    private static List<BrowserMessage> Cut(List<BrowserMessage> shown, int maxMessages, int historyCount)
    {
        if (shown.Count == 0)
        {
            return shown;
        }

        // The closing message of an unanswered turn counts towards the limit.
        var limit = shown[^1].Message.Role == ChatRole.Assistant ? maxMessages : maxMessages - 1;
        var start = 0;

        if (shown.Count > limit)
        {
            start = shown.Count - limit;

            var user = shown.FindIndex(start, static item => item.Message.Role == ChatRole.User);

            if (user >= 0)
            {
                start = user;
            }
        }

        var calls = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<BrowserMessage>(shown.Count - start + 1);

        for (var index = start; index < shown.Count; index++)
        {
            var message = shown[index].Message;

            if (message.Role == ChatRole.Tool && !message.Contents.OfType<FunctionResultContent>().All(result => calls.Contains(result.CallId)))
            {
                continue;
            }

            foreach (var call in message.Contents.OfType<FunctionCallContent>())
            {
                calls.Add(call.CallId);
            }

            kept.Add(shown[index]);
        }

        if (kept.Count > 0 && kept[^1].Message.Role != ChatRole.Assistant)
        {
            kept.Add(new BrowserMessage(historyCount, new ChatMessage(ChatRole.Assistant, [])));
        }

        return kept;
    }

    /// <summary>
    /// The parts of one message a browser may see: at most one message of the sender's text and calls, and one of the tool
    /// results it carries, in that order.
    /// </summary>
    private static IEnumerable<ChatMessage> Shown(ChatMessage message)
    {
        if (ContextMessageOrigin.IsContextMessage(message) ||
            TurnDocuments.IsTurnDocument(message) ||
            DocumentChannelMessageBuilder.IsDocumentMessage(message))
        {
            yield break;
        }

        var user = message.Role == ChatRole.User;
        var assistant = message.Role == ChatRole.Assistant;

        if (!user && !assistant && message.Role != ChatRole.Tool)
        {
            yield break;
        }

        List<AIContent>? said = null;
        List<AIContent>? results = null;

        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent { Text.Length: > 0 } text when (user || assistant)
                    && !DocumentChannelMessageBuilder.TryGetSummary(text, out _):
                    (said ??= []).Add(new TextContent(text.Text));

                    break;

                case FunctionCallContent call when assistant:
                    (said ??= []).Add(new FunctionCallContent(call.CallId, call.Name, call.Arguments));

                    break;

                case FunctionResultContent result:
                    // A result that was a string comes back from a stored history as a JSON string element; given as that
                    // element it would be quoted a second time and differ from what the live stream showed.
                    var value = result.Result is JsonElement { ValueKind: JsonValueKind.String } stored ? stored.GetString() : result.Result;

                    (results ??= []).Add(new FunctionResultContent(result.CallId, value));

                    break;

                default:
                    break;
            }
        }

        if (said is not null)
        {
            yield return new ChatMessage(message.Role, said) { MessageId = message.MessageId };
        }

        foreach (var result in results ?? [])
        {
            yield return new ChatMessage(ChatRole.Tool, [result]) { MessageId = message.MessageId };
        }
    }

    /// <summary>Masks the shown messages, each direction reading only the messages that went that way.</summary>
    private static async ValueTask<IReadOnlyList<BrowserMessage>> MaskAsync(
        List<BrowserMessage> shown,
        ContentGuardPipeline? guards,
        string? modelId,
        CancellationToken cancellationToken)
    {
        if (guards is not { HasGuards: true } || shown.Count == 0)
        {
            return shown;
        }

        var masked = shown.ToArray();

        // The user's text and the tool results entered the model (input). The calls go with them, unread, so a guard knows
        // which tool a result came from.
        if (guards.Options.InspectInput)
        {
            var read = shown.Select(static item => item.Message.Role == ChatRole.Assistant
                ? new ChatMessage(ChatRole.Assistant, [.. item.Message.Contents.OfType<FunctionCallContent>()])
                : item.Message).ToList();
            var input = await ContentGuardMessageMasker
                .PreviewAsync(guards, ContentGuardDirection.Input, read, modelId, cancellationToken)
                .ConfigureAwait(false);

            for (var index = 0; index < masked.Length; index++)
            {
                if (masked[index].Message.Role != ChatRole.Assistant)
                {
                    masked[index] = masked[index] with { Message = input[index] };
                }
            }
        }

        // The assistant's text left the model (output).
        if (guards.Options.InspectOutput)
        {
            var assistant = Enumerable.Range(0, masked.Length).Where(index => masked[index].Message.Role == ChatRole.Assistant).ToList();
            var output = await ContentGuardMessageMasker
                .PreviewAsync(
                    guards,
                    ContentGuardDirection.Output,
                    [.. assistant.Select(index => masked[index].Message)],
                    modelId,
                    cancellationToken)
                .ConfigureAwait(false);

            for (var index = 0; index < assistant.Count; index++)
            {
                masked[assistant[index]] = masked[assistant[index]] with { Message = output[index] };
            }
        }

        return masked;
    }

    private static ChatMessage WithoutToolPayloads(ChatMessage message)
    {
        if (!message.Contents.Any(static content => content is FunctionCallContent or FunctionResultContent))
        {
            return message;
        }

        return new ChatMessage(
            message.Role,
            [.. message.Contents.Select(static content => content switch
            {
                FunctionCallContent call => new FunctionCallContent(call.CallId, call.Name, new Dictionary<string, object?>(StringComparer.Ordinal)),
                FunctionResultContent result => new FunctionResultContent(result.CallId, string.Empty),
                _ => content,
            })])
        {
            MessageId = message.MessageId,
        };
    }
}

/// <summary>A conversation as a browser may see it.</summary>
/// <param name="Messages">What is shown.</param>
/// <param name="Unavailable">Whether the history cannot vouch for where its messages came from, so nothing is shown.</param>
internal sealed record BrowserConversationView(IReadOnlyList<BrowserMessage> Messages, bool Unavailable)
{
    /// <summary>Gets a conversation with nothing to show.</summary>
    public static BrowserConversationView Empty { get; } = new([], false);

    /// <summary>Gets a conversation that is not given back.</summary>
    public static BrowserConversationView Unknown { get; } = new([], true);
}

/// <summary>One message of a conversation as a browser may see it.</summary>
/// <param name="Position">The position of the stored message it comes from, in the conversation.</param>
/// <param name="Message">What is shown of it.</param>
internal readonly record struct BrowserMessage(int Position, ChatMessage Message);
