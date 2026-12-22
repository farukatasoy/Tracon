using System.Text.Json;
using AGUI.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// The opening request of an AG-UI conversation, one with no new input: it returns the conversation
/// (<c>SendMessagesSnapshot</c>), or says the assistant's first sentence, written to the history by the host's own code
/// (<c>ResolveGreeting</c>), with no model call and no run.
/// </summary>
/// <remarks>
/// <para>
/// By the time this runs the request has passed the same gates a run passes and the agent is resolved for the tenant, so a
/// request that is turned away never reaches the host's code or the history.
/// </para>
/// <para>
/// The greeting is said once. A thread that already has a history, and a thread another opening request wrote to first, are
/// not greeted: with <c>SendMessagesSnapshot</c> they get their conversation, without it <c>RUN_STARTED</c> and
/// <c>RUN_FINISHED</c> alone, which is also what a resolver that says nothing gets.
/// </para>
/// </remarks>
internal static class AGUIGreeting
{
    /// <summary>Opens the conversation of a thread.</summary>
    /// <param name="turn">The prepared turn; only its agent is used, nothing is run.</param>
    /// <param name="input">The request body.</param>
    /// <param name="forwarded">What the front end sent in <c>forwardedProps.parameters</c>; untrusted.</param>
    /// <param name="settings">The endpoint's settings.</param>
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">The request's cancellation token.</param>
    /// <returns>The refusal or the event stream.</returns>
    public static async Task<IResult> OpenAsync(
        PreparedTurn turn,
        RunAgentInput input,
        IReadOnlyDictionary<string, string>? forwarded,
        AGUIEndpointSettings settings,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var sessions = httpContext.RequestServices.GetRequiredService<AgentSessionManager>();
        string? greeting = null;
        IReadOnlyList<AGUIMessage>? snapshot = null;
        var unavailable = false;

        try
        {
            // `null` is a thread with no session record, `[]` one with a record and no messages: both are new conversations.
            var history = await sessions
                .ReadHistoryAsync(turn.Agent, input.ThreadId, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (history is not { Count: > 0 } && settings.ResolveGreeting is { } resolveGreeting)
            {
                var text = await ResolveAsync(
                    resolveGreeting,
                    turn.AgentName,
                    input.ThreadId,
                    forwarded,
                    httpContext,
                    cancellationToken).ConfigureAwait(false);

                if (text.Problem is { } resolverProblem)
                {
                    return resolverProblem;
                }

                if (!string.IsNullOrWhiteSpace(text.Value))
                {
                    greeting = await SayAsync(sessions, turn, input.ThreadId, text.Value, cancellationToken).ConfigureAwait(false);
                }
            }

            // Not greeted: the thread had a conversation already, or another request wrote its first sentence meanwhile.
            if (greeting is null && settings.SendMessagesSnapshot)
            {
                (snapshot, unavailable) = await AGUIHistorySnapshot
                    .ReadAsync(turn, input.ThreadId, settings.MaxSnapshotMessages, httpContext, cancellationToken)
                    .ConfigureAwait(false);

                if (unavailable)
                {
                    httpContext.RequestServices
                        .GetRequiredService<ILoggerFactory>()
                        .CreateLogger("Tracon.AGUI")
                        .LogWarning(
                            "The conversation of thread {ThreadId} is not returned: agent '{AgentName}', the registered history " +
                            "provider or an earlier run of the thread does not record which messages a context provider added.",
                            input.ThreadId,
                            turn.AgentName);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client disconnected before anything was written.
            return Results.Empty;
        }
        catch (Exception exception)
        {
            return AgentTurnService.DescribeFailure(exception, turn.RunId, httpContext);
        }

        return new AGUIGreetingStream(input, greeting, snapshot, unavailable);
    }

    /// <summary>Writes the greeting to the history; <see langword="null"/> when another request wrote first.</summary>
    private static async ValueTask<string?> SayAsync(
        AgentSessionManager sessions,
        PreparedTurn turn,
        string threadId,
        string text,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = await sessions
                .GetOrCreateSessionAsync(turn.Agent, threadId, cancellationToken)
                .ConfigureAwait(false);

            // The host's code may have taken its time, and another opening request of the thread may have written while it
            // did. The history is read again now that the session is open, and the save that follows is guarded by the
            // session's version: of two openings, one writes and the other says nothing.
            var current = await sessions
                .ReadHistoryAsync(turn.Agent, threadId, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (current is { Count: > 0 })
            {
                return null;
            }

            await AgentTurnService
                .RecordAssistantMessageAsync(sessions, turn.Agent, session, text, cancellationToken)
                .ConfigureAwait(false);

            return text;
        }
        catch (TraconSessionConflictException)
        {
            // Another opening request of the same thread wrote first; that one said the greeting.
            return null;
        }
    }

    /// <summary>Runs the host's greeting resolver; a failure never carries the exception's text into the answer.</summary>
    private static async ValueTask<(IResult? Problem, string? Value)> ResolveAsync(
        Func<AGUIParameterRequest, CancellationToken, ValueTask<string?>> resolveGreeting,
        string agentName,
        string threadId,
        IReadOnlyDictionary<string, string>? forwarded,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        try
        {
            var text = await resolveGreeting(
                    new AGUIParameterRequest(
                        agentName,
                        threadId,
                        httpContext.User,
                        forwarded ?? new Dictionary<string, string>(StringComparer.Ordinal)),
                    cancellationToken)
                .ConfigureAwait(false);

            return (null, text);
        }
        catch (Exception exception) when (AGUIEventStream.IsFailure(exception, cancellationToken))
        {
            httpContext.RequestServices
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger("Tracon.AGUI")
                .LogError(exception, "The AG-UI greeting resolver failed for agent '{AgentName}', thread {ThreadId}; nothing was written.", agentName, threadId);

            return (
                Results.Problem(
                    title: "The opening could not be resolved",
                    detail: "The host's greeting resolver failed, so nothing was written to the conversation.",
                    statusCode: StatusCodes.Status500InternalServerError,
                    extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["errorType"] = TraconErrorTypes.GreetingResolutionFailed,
                    }),
                null);
        }
    }
}

/// <summary>
/// Writes the events of an opening request: <c>RUN_STARTED</c>, the greeting as one text message, the conversation as
/// <c>MESSAGES_SNAPSHOT</c> or a <c>CUSTOM</c> event that says it is not returned, when there is one, and <c>RUN_FINISHED</c>.
/// </summary>
/// <remarks>
/// There is no <c>tracon.run</c> event: no run exists, so there is no run id to carry. A front end that waits for it before it
/// shows the text would wait for nothing; the text message is what it shows.
/// </remarks>
internal sealed class AGUIGreetingStream(
    RunAgentInput input,
    string? greeting,
    IReadOnlyList<AGUIMessage>? snapshot,
    bool snapshotUnavailable) : IResult
{
    /// <inheritdoc />
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var cancellationToken = httpContext.RequestAborted;
        var writer = await SseWriter.StartAsync(httpContext.Response, cancellationToken).ConfigureAwait(false);

        await using var writerScope = writer.ConfigureAwait(false);

        try
        {
            await WriteAsync(writer, new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId, ProtocolVersion = AGUIProtocol.Version }, cancellationToken)
                .ConfigureAwait(false);

            if (greeting is not null)
            {
                var messageId = Guid.NewGuid().ToString("N");

                await WriteAsync(writer, new TextMessageStartEvent { MessageId = messageId, Role = "assistant" }, cancellationToken).ConfigureAwait(false);
                await WriteAsync(writer, new TextMessageContentEvent { MessageId = messageId, Delta = greeting }, cancellationToken).ConfigureAwait(false);
                await WriteAsync(writer, new TextMessageEndEvent { MessageId = messageId }, cancellationToken).ConfigureAwait(false);
            }

            if (snapshotUnavailable)
            {
                var prefix = httpContext.RequestServices.GetRequiredService<IOptions<TraconOptions>>()
                    .Value.Identity.EffectiveProtocolPrefix;

                await WriteAsync(
                    writer,
                    new CustomEvent
                    {
                        Name = prefix + ".snapshot_unavailable",
                        Value = JsonSerializer.SerializeToElement(new { threadId = input.ThreadId }),
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            if (snapshot is { Count: > 0 })
            {
                await WriteAsync(writer, new MessagesSnapshotEvent { Messages = [.. snapshot] }, cancellationToken).ConfigureAwait(false);
            }

            await WriteAsync(
                writer,
                new RunFinishedEvent { ThreadId = input.ThreadId, RunId = input.RunId, Outcome = new RunFinishedSuccessOutcome() },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client disconnected. The greeting is already in the history.
        }
    }

    private static Task WriteAsync(SseWriter writer, BaseEvent aguiEvent, CancellationToken cancellationToken)
        => writer.WriteEventAsync(
            id: null,
            eventName: null,
            JsonSerializer.Serialize(aguiEvent, AGUIJsonSerializerContext.Default.BaseEvent),
            cancellationToken);
}
