using System.Text.Json;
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
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The messages that have something to show, each with its position in the conversation: the user's and the assistant's
    /// text and calls, and tool results under <see cref="ChatRole.Tool"/>. Empty when the session has no history, or when the
    /// authorization handler does not let the caller read it.
    /// </returns>
    /// <remarks>The caller has passed the run gates, session ownership among them.</remarks>
    public static async ValueTask<IReadOnlyList<BrowserMessage>> ReadAsync(
        PreparedTurn turn,
        string sessionId,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(httpContext);

        var services = httpContext.RequestServices;

        var history = await services.GetRequiredService<AgentSessionManager>()
            .ReadHistoryAsync(turn.Agent, sessionId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (history is not { Count: > 0 })
        {
            return [];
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
            return [];
        }

        return await ProjectAsync(
                history,
                services.GetService<ContentGuardPipeline>(),
                turn.RecordedModelId,
                services.GetRequiredService<IOptions<TraconOptions>>().Value.RunRecording.RecordToolPayloads,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask<IReadOnlyList<BrowserMessage>> ProjectAsync(
        IReadOnlyList<ChatMessage> history,
        ContentGuardPipeline? guards,
        string? modelId,
        bool includeToolPayloads,
        CancellationToken cancellationToken)
    {
        var positions = new List<int>(history.Count);
        var messages = new List<ChatMessage>(history.Count);

        for (var position = 0; position < history.Count; position++)
        {
            foreach (var shown in Shown(history[position]))
            {
                positions.Add(position);
                messages.Add(shown);
            }
        }

        var masked = await MaskAsync(messages, guards, modelId, cancellationToken).ConfigureAwait(false);
        var result = new List<BrowserMessage>(masked.Count);

        for (var index = 0; index < masked.Count; index++)
        {
            result.Add(new BrowserMessage(
                positions[index],
                includeToolPayloads ? masked[index] : WithoutToolPayloads(masked[index])));
        }

        return result;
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

        if (results is not null)
        {
            yield return new ChatMessage(ChatRole.Tool, results) { MessageId = message.MessageId };
        }
    }

    private static async ValueTask<IReadOnlyList<ChatMessage>> MaskAsync(
        List<ChatMessage> messages,
        ContentGuardPipeline? guards,
        string? modelId,
        CancellationToken cancellationToken)
    {
        if (guards is not { HasGuards: true } || messages.Count == 0)
        {
            return messages;
        }

        // The user's text and the tool results entered the model (input); the assistant's text left it (output).
        var input = guards.Options.InspectInput
            ? await ContentGuardMessageMasker
                .PreviewAsync(guards, ContentGuardDirection.Input, messages, modelId, cancellationToken)
                .ConfigureAwait(false)
            : messages;

        var output = guards.Options.InspectOutput
            ? await ContentGuardMessageMasker
                .PreviewAsync(guards, ContentGuardDirection.Output, messages, modelId, cancellationToken)
                .ConfigureAwait(false)
            : messages;

        return [.. messages.Select((message, index) => message.Role == ChatRole.Assistant ? output[index] : input[index])];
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

/// <summary>One message of a conversation as a browser may see it.</summary>
/// <param name="Position">The position of the stored message it comes from, in the conversation.</param>
/// <param name="Message">What is shown of it.</param>
internal readonly record struct BrowserMessage(int Position, ChatMessage Message);
