using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// PreparedTurn, OpenedTurn, and pending announcement payloads.
/// <summary>
/// A pending tool approval, as the <c>approvals</c> SSE frame announces it: the request and how to show it.
/// </summary>
/// <param name="RequestId">The approval request's identity.</param>
/// <param name="ToolName">The tool the call waits to run.</param>
/// <param name="EntityType">The kind of entity the call acts on, when the tool names one.</param>
/// <param name="EntityId">The entity's identity.</param>
/// <param name="EntityName">The entity's display name.</param>
/// <param name="Message">The text the approval is shown with.</param>
internal sealed record PendingApprovalAnnouncement(
    string RequestId,
    string ToolName,
    string? EntityType,
    string? EntityId,
    string? EntityName,
    string? Message);

/// <summary>
/// The <c>inputs</c> SSE frame (and the <c>inputs</c> member of the non-streaming body): one request for user input that
/// suspended a tool call, sent right before <c>done</c>.
/// </summary>
/// <param name="RequestId">The request's identity.</param>
/// <param name="ToolName">The tool whose call is suspended.</param>
/// <param name="ServerName">The MCP server that asked.</param>
/// <param name="Message">What the server asks the user.</param>
/// <param name="RequestedSchema">The flat schema of the fields the server asked for.</param>
internal sealed record PendingToolInputAnnouncement(
    string RequestId,
    string ToolName,
    string ServerName,
    string Message,
    JsonElement RequestedSchema)
{
    /// <summary>Converts the pending requests of a run.</summary>
    /// <param name="pending">The requests.</param>
    /// <returns>The announcements, in order.</returns>
    public static PendingToolInputAnnouncement[] From(IReadOnlyList<PendingToolInput> pending)
        => [.. pending.Select(static input => new PendingToolInputAnnouncement(
            input.RequestId,
            input.ToolName,
            input.ServerName,
            input.Message,
            input.RequestedSchema))];
}

/// <summary>
/// A run request whose agent is resolved and whose answers are matched: everything needed to open the session, build the
/// messages and start the run.
/// </summary>
/// <param name="agent">The resolved agent.</param>
/// <param name="agentName">The agent name.</param>
/// <param name="request">The run request.</param>
/// <param name="attachments">The request's attachments, ownership checked.</param>
/// <param name="prefix">The path prefix attachment references are built with.</param>
/// <param name="runId">The identity the run is recorded under.</param>
/// <param name="assignment">The experiment arm the run was assigned to, if any.</param>
/// <param name="parameterValues">The agent parameter values the run records, defaults included.</param>
/// <param name="surface">The surface the request came in on, when it is not the management API's run endpoint.</param>
/// <param name="parameterSource">Who supplied the parameter values; a tool of the run reads it with them.</param>
internal sealed class PreparedTurn(
    Microsoft.Agents.AI.AIAgent agent,
    string agentName,
    AgentRunRequest request,
    IReadOnlyList<AttachmentDescriptor> attachments,
    string prefix,
    Guid runId,
    ExperimentAssignment? assignment,
    IReadOnlyDictionary<string, string>? parameterValues,
    string? surface,
    ParameterValueSource parameterSource)
{
    /// <summary>Gets the resolved agent.</summary>
    public Microsoft.Agents.AI.AIAgent Agent => agent;

    /// <summary>Gets the agent name.</summary>
    public string AgentName => agentName;

    /// <summary>Gets the run request.</summary>
    public AgentRunRequest Request => request;

    /// <summary>Gets the identity the run is recorded under.</summary>
    public Guid RunId => runId;

    /// <summary>Gets whether a document can reach this agent's model for one turn without becoming an input message.</summary>
    public bool CarriesTurnDocuments => agent.GetService<RunRecordingAgent>() is { CarriesTurnDocuments: true };

    /// <summary>Gets whether every message a context provider adds to this agent's conversation is marked when stored.</summary>
    public bool MarksContextMessages => agent.GetService<RunRecordingAgent>() is { MarksContextMessages: true };

    /// <summary>Gets the model the agent's runs are recorded with; <see langword="null"/> when unknown.</summary>
    public string? RecordedModelId => agent.GetService<RunRecordingAgent>()?.ModelId;

    /// <summary>
    /// Opens the session the request names and builds the messages the run starts with.
    /// </summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The turn, ready to run.</returns>
    /// <exception cref="TraconSessionOwnerRequiredException">Session ownership is on and no identity could own a new session.</exception>
    /// <exception cref="TraconSessionConflictException">A concurrent request created the same new session first.</exception>
    /// <exception cref="TraconException">An audit row of an answer could not be written; no answer was applied.</exception>
    /// <remarks>
    /// A request without a <c>sessionId</c> opens no session: the run is sessionless and carries no history.
    /// </remarks>
    public async ValueTask<OpenedTurn> OpenAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        Microsoft.Agents.AI.AgentSession? session = null;

        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            session = await httpContext.RequestServices.GetRequiredService<AgentSessionManager>()
                .GetOrCreateSessionAsync(agent, request.SessionId, cancellationToken)
                .ConfigureAwait(false);
        }

        var (messages, inputAnswers) = await BuildMessagesAsync(httpContext, session, cancellationToken).ConfigureAwait(false);

        return new OpenedTurn(this, session, messages, inputAnswers);
    }

    /// <summary>
    /// Creates the options the run starts with: the run's identity, its experiment arm, its parameter values, and the
    /// hooks that publish what the run waits for.
    /// </summary>
    /// <param name="session">The open session; a run without one cannot be answered later, so it offers no tool input.</param>
    /// <param name="inputAnswers">The answers the replayed tool calls read, from <see cref="BuildMessagesAsync"/>.</param>
    /// <param name="onPendingApprovals">
    /// Called right before the run publishes the tool approvals it waits for; <see langword="null"/> when the surface does
    /// not announce them. A run without a session has nothing to announce: nobody can answer it.
    /// </param>
    /// <param name="onPendingInputs">Called right before the run publishes the tool inputs it waits for.</param>
    /// <param name="onLoopIteration">
    /// Called with each loop iteration event right after the run recorded it; <see langword="null"/> when the surface does
    /// not mirror them.
    /// </param>
    /// <param name="onClientCallWithheld">
    /// Called with each <see cref="RunEventCustomTypes.ClientCallWithheld"/> event right after the run recorded it;
    /// <see langword="null"/> when the surface does not mirror them.
    /// </param>
    /// <param name="onLiveSignal">
    /// Called with each live signal (<see cref="RunLiveSignals"/>) right after the run recorded it, one at a time and in
    /// record order; <see langword="null"/> when the surface does not send them.
    /// </param>
    /// <returns>The run options.</returns>
    internal TraconRunOptions CreateRunOptions(
        Microsoft.Agents.AI.AgentSession? session,
        IReadOnlyDictionary<string, IReadOnlyList<ToolInputAnswer>>? inputAnswers,
        Func<IReadOnlyList<PendingApprovalAnnouncement>, CancellationToken, ValueTask>? onPendingApprovals,
        Func<IReadOnlyList<PendingToolInputAnnouncement>, CancellationToken, ValueTask>? onPendingInputs,
        Func<RunEvent, CancellationToken, ValueTask>? onLoopIteration,
        Func<RunEvent, CancellationToken, ValueTask>? onClientCallWithheld,
        Func<RunEvent, CancellationToken, ValueTask>? onLiveSignal)
        => new()
        {
            RunId = runId,
            AgentVersion = assignment?.Version,
            ExperimentId = assignment?.ExperimentId,
            Variant = assignment?.Variant,
            ParameterValues = parameterValues,

            // Always said, whatever carried the values to the agent: an agent the catalog compiled for them keeps them in a
            // marker, and a marker alone reads as the embedding code's own call.
            ParameterSource = parameterSource,

            // The agent was resolved with this culture; the sub-agents it calls resolve with it too.
            Culture = request.Culture,

            // This is the ONLY delivery path for a synchronous run's tool-approval presentation - the queue
            // path's mailbox (GET /api/approvals/pending) does not exist for a run started without 'Prefer: respond-async',
            // and the updates carry MAF's own ToolApprovalRequestContent verbatim, which has no field to carry a
            // presentation. The hook runs right before the stream's own end, which is how the console's approval card
            // learns an entity's name.
            BeforePendingApprovalIsPublished = onPendingApprovals is null
                ? null
                : async (producedMessages, presentations, hookCancellation) =>
                {
                    var requests = ChildRunApproval.CollectRequests(producedMessages);

                    // Without a session nobody can answer the approval; the run ends with an error instead of an
                    // approval card.
                    if (requests.Count == 0 || session is null)
                    {
                        return;
                    }

                    var announcements = requests
                        .Select(approval =>
                        {
                            var presentation = presentations.GetValueOrDefault(approval.RequestId);

                            return new PendingApprovalAnnouncement(
                                approval.RequestId,
                                approval.ToolCall is FunctionCallContent call ? call.Name : approval.ToolCall.CallId,
                                presentation?.EntityType,
                                presentation?.EntityId,
                                presentation?.EntityName,
                                presentation?.Message);
                        })
                        .ToArray();

                    await onPendingApprovals(announcements, hookCancellation).ConfigureAwait(false);
                },

            // A tool's MCP server asked the user for input. Only a run with a session can be answered (the
            // answer is the next turn of that session), so only such a run offers it; every other run's request is declined.
            AcceptsToolInput = session is not null,
            ToolInputAnswers = inputAnswers,
            BeforePendingToolInputIsPublished = onPendingInputs is null
                ? null
                : async (pendingInputs, hookCancellation) =>
                {
                    await onPendingInputs(PendingToolInputAnnouncement.From(pendingInputs), hookCancellation)
                        .ConfigureAwait(false);
                },

            // The loop's iteration events go to the surface that streams the run, between two iterations.
            AfterLoopIterationRecorded = onLoopIteration,

            // A client call the model's answer lost goes to the surface that streams the run, as the model call ends.
            AfterClientCallWithheldRecorded = onClientCallWithheld,

            // Citations, hosted content, context and tool progress go to the stream while the run goes on.
            AfterLiveSignalRecorded = onLiveSignal,
        };
    /// <summary>
    /// Writes the identities of the answers just built (<see cref="AnsweredInterrupts"/>) into the session and saves it, so that a
    /// request that repeats an answer a cancelled run had applied is refused instead of running the tool again.
    /// </summary>
    /// <remarks>
    /// The marker leaves the set when the stored history holds the answer, so the history is read once here to find those.
    /// A conflict (another request wrote the session after the claim) is the same <c>409</c> the claim reports.
    /// </remarks>
    private static async ValueTask MarkAnswersAsync(
        IServiceProvider services,
        Microsoft.Agents.AI.AIAgent agent,
        Microsoft.Agents.AI.AgentSession session,
        List<ChatMessage> messages,
        CancellationToken cancellationToken)
    {
        var applied = messages
            .SelectMany(static message => message.Contents)
            .OfType<ToolApprovalResponseContent>()
            .Select(static response => response.RequestId)
            .ToList();

        if (applied.Count == 0)
        {
            return;
        }

        var history = await ChatHistoryReader
            .ReadAsync(agent, session, services.GetRequiredService<Microsoft.Agents.AI.ChatHistoryProvider>(), cancellationToken)
            .ConfigureAwait(false);

        var answeredInHistory = history
            .SelectMany(static message => message.Contents)
            .OfType<ToolApprovalResponseContent>()
            .Select(static response => response.RequestId)
            .ToHashSet(StringComparer.Ordinal);

        if (AnsweredInterrupts.Write(session, applied, answeredInHistory))
        {
            await services.GetRequiredService<AgentSessionManager>()
                .SaveSessionAsync(agent, session, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds the messages to send: approval responses, then client-side
    /// tool results, then the user message — whichever of these apply.
    /// </summary>
    /// <remarks>
    /// Both approval responses and tool results come BEFORE the user
    /// message. Microsoft Agent Framework cannot process a new user
    /// message without answering a pending call first; the reverse order
    /// would leave the model facing an unanswered call.
    /// </remarks>
    private async ValueTask<(List<ChatMessage> Messages, IReadOnlyDictionary<string, IReadOnlyList<ToolInputAnswer>>? InputAnswers)> BuildMessagesAsync(
        HttpContext httpContext,
        Microsoft.Agents.AI.AgentSession? session,
        CancellationToken cancellationToken)
    {
        var messages = new List<ChatMessage>(2);
        var services = httpContext.RequestServices;
        IReadOnlyDictionary<string, IReadOnlyList<ToolInputAnswer>>? inputAnswers = null;

        // 🚨 An answer to an interruption (an approval, a tool input, a client tool result) resumes a call that the session
        // history says is pending, and the session is written only when a run ends. Two requests that answer the same call
        // while both hold the same generation would both resume it: the tool runs twice and the later save reports a
        // conflict after the fact. The request that takes the generation first goes on; the other one is refused here,
        // before it applies a decision, writes an audit row or runs anything.
        if (session is not null && (request.Approvals.Count > 0 || request.ToolResults.Count > 0 || request.InputResponses.Count > 0))
        {
            await services.GetRequiredService<AgentSessionManager>()
                .ClaimSessionAsync(agent, session, cancellationToken)
                .ConfigureAwait(false);
        }

        if (request.Approvals.Count > 0 && session is not null)
        {
            var loggerFactory = services.GetRequiredService<ILoggerFactory>();

            var approvalMessage = await ToolApprovalResolver.BuildResponseMessageAsync(
                request.Approvals,
                agent,
                agentName,
                session,
                services.GetRequiredService<Microsoft.Agents.AI.ChatHistoryProvider>(),
                services.GetRequiredService<IToolApprovalRuleStore>(),
                services.GetRequiredService<ITenantContext>(),
                services.GetRequiredService<IToolRegistry>(),
                services.GetRequiredService<IAuditLog>(),
                services.GetRequiredService<IAuditActorResolver>(),
                loggerFactory.CreateLogger(typeof(ToolApprovalResolver).FullName!),
                services.GetRequiredService<TraconMetrics>(),
                services.GetService<TimeProvider>(),
                cancellationToken,
                surface).ConfigureAwait(false);

            if (approvalMessage is not null)
            {
                messages.Add(approvalMessage);
            }
        }

        // Re-matches results against pending calls (RunAsync already
        // validated this before the stream started — see the comment
        // there). A mismatch here means the pending call was answered or
        // removed between the two matches (a rare concurrent request);
        // the result is silently dropped rather than failing a run whose
        // headers may already be on the wire.
        if (request.ToolResults.Count > 0 && session is not null)
        {
            var loggerFactory = services.GetRequiredService<ILoggerFactory>();

            var match = await ClientToolResultResolver
                .MatchAsync(
                    request.ToolResults,
                    agent,
                    session,
                    services.GetRequiredService<Microsoft.Agents.AI.ChatHistoryProvider>(),
                    services.GetRequiredService<IToolRegistry>(),
                    cancellationToken)
                .ConfigureAwait(false);

            if (match.Kind == ClientToolResultMatchKind.Success)
            {
                var toolResultsMessage = await ClientToolResultResolver.BuildResponseMessageAsync(
                    match.Matched,
                    services.GetRequiredService<ITenantContext>(),
                    services.GetRequiredService<IAuditLog>(),
                    services.GetRequiredService<IAuditActorResolver>(),
                    loggerFactory.CreateLogger(typeof(ClientToolResultResolver).FullName!),
                    services.GetRequiredService<TraconMetrics>(),
                    cancellationToken).ConfigureAwait(false);

                if (toolResultsMessage is not null)
                {
                    messages.Add(toolResultsMessage);
                }
            }
        }

        // Answers to a tool's request for input run the suspended tool call again; like
        // the two blocks above they come BEFORE the user message. Matching again here, after the
        // endpoint did, is side-effect free; a request answered in between is dropped like a tool
        // result is, because the headers may already be on the wire.
        if (request.InputResponses.Count > 0 && session is not null)
        {
            var loggerFactory = services.GetRequiredService<ILoggerFactory>();

            var inputMatch = await ToolInputResolver
                .MatchAsync(
                    request.InputResponses,
                    agent,
                    session,
                    services.GetRequiredService<Microsoft.Agents.AI.ChatHistoryProvider>(),
                    cancellationToken)
                .ConfigureAwait(false);

            if (inputMatch.Kind == ToolInputMatchKind.Success)
            {
                var continuation = await ToolInputResolver.BuildContinuationAsync(
                    inputMatch.Matched,
                    services.GetRequiredService<ITenantContext>(),
                    services.GetRequiredService<IAuditLog>(),
                    services.GetRequiredService<IAuditActorResolver>(),
                    loggerFactory.CreateLogger(typeof(ToolInputResolver).FullName!),
                    services.GetRequiredService<TraconMetrics>(),
                    services.GetService<TimeProvider>(),
                    cancellationToken).ConfigureAwait(false);

                messages.AddRange(continuation.Messages);

                if (continuation.Answers.Count > 0)
                {
                    inputAnswers = continuation.Answers;
                }
            }
        }

        // 🚨 What this request answered is written into the session NOW, before the run starts, and not only when the run ends:
        // a run whose client leaves is cancelled and saves nothing, and the stored history would still say the call is pending,
        // so the same answer sent again would run the tool a second time. Approvals and tool inputs only: a client tool
        // result answers a call that ran in the browser, and there is nothing on the server to protect.
        if (session is not null && (request.Approvals.Count > 0 || request.InputResponses.Count > 0))
        {
            await MarkAnswersAsync(services, agent, session, messages, cancellationToken).ConfigureAwait(false);
        }

        // 🚨 Documents are their own messages, added BEFORE the user's
        // message: each is wrapped in a delimiter and marked through
        // AIContent.AdditionalProperties (DocumentChannelMessageBuilder)
        // so the model - and the run record - can tell reference text
        // apart from the instructions and from the actual request.
        foreach (var document in request.Documents)
        {
            messages.Add(DocumentChannelMessageBuilder.Build(document));
        }

        // The same channel, marked: an agent that runs on Tracon's model pipeline receives these at the model call and keeps
        // none of them in the conversation (TurnDocuments).
        foreach (var turnOnly in request.TurnOnlyDocuments)
        {
            messages.Add(TurnDocuments.Mark(DocumentChannelMessageBuilder.Build(turnOnly.Document), turnOnly.Recorded));
        }

        var contents = new List<AIContent>();

        if (!string.IsNullOrWhiteSpace(request.Message))
        {
            contents.Add(new TextContent(request.Message));
        }

        // Binary content is NOT carried here: only a small UriContent reference
        // is added. The actual bytes are resolved right before the model
        // call, BEFORE being sent to the provider (see AttachmentResolvingChatClient).
        foreach (var attachment in attachments)
        {
            // The file's name travels with the reference; resolution hands it
            // to the model as DataContent.Name.
            contents.Add(new UriContent(AttachmentUriReference.Create(prefix, attachment.Id), attachment.MediaType)
            {
                AdditionalProperties = new() { [AttachmentUriReference.NameProperty] = attachment.FileName },
            });
        }

        if (contents.Count > 0)
        {
            messages.Add(new ChatMessage(ChatRole.User, contents));
        }

        return (messages, inputAnswers);
    }
}

/// <summary>
/// A <see cref="PreparedTurn"/> whose session is open and whose messages are built: what is left is to run it.
/// </summary>
internal sealed class OpenedTurn
{
    private readonly PreparedTurn _turn;
    private readonly Microsoft.Agents.AI.AgentSession? _session;
    private readonly List<ChatMessage> _messages;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<ToolInputAnswer>>? _inputAnswers;

    internal OpenedTurn(
        PreparedTurn turn,
        Microsoft.Agents.AI.AgentSession? session,
        List<ChatMessage> messages,
        IReadOnlyDictionary<string, IReadOnlyList<ToolInputAnswer>>? inputAnswers)
    {
        _turn = turn;
        _session = session;
        _messages = messages;
        _inputAnswers = inputAnswers;
    }

    /// <summary>Gets whether the run has a session. A run without one can never be answered later.</summary>
    public bool HasSession => _session is not null;

    /// <summary>Runs the turn and streams the agent's updates.</summary>
    /// <param name="onPendingApprovals">Called right before the run publishes the tool approvals it waits for; <see langword="null"/> when the surface does not announce them.</param>
    /// <param name="onPendingInputs">Called right before the run publishes the tool inputs it waits for.</param>
    /// <param name="onLoopIteration">Called with each loop iteration event right after the run recorded it; <see langword="null"/> when the surface does not mirror them.</param>
    /// <param name="onClientCallWithheld">Called with each event that records a client call the model's answer lost; <see langword="null"/> when the surface does not mirror them.</param>
    /// <param name="onLiveSignal">Called with each live signal right after the run recorded it; <see langword="null"/> when the surface does not send them.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updates.</returns>
    public IAsyncEnumerable<Microsoft.Agents.AI.AgentResponseUpdate> RunStreamingAsync(
        Func<IReadOnlyList<PendingApprovalAnnouncement>, CancellationToken, ValueTask>? onPendingApprovals,
        Func<IReadOnlyList<PendingToolInputAnnouncement>, CancellationToken, ValueTask>? onPendingInputs,
        Func<RunEvent, CancellationToken, ValueTask>? onLoopIteration,
        Func<RunEvent, CancellationToken, ValueTask>? onClientCallWithheld,
        Func<RunEvent, CancellationToken, ValueTask>? onLiveSignal,
        CancellationToken cancellationToken)
        => _turn.Agent.RunStreamingAsync(
            _messages,
            _session,
            _turn.CreateRunOptions(_session, _inputAnswers, onPendingApprovals, onPendingInputs, onLoopIteration, onClientCallWithheld, onLiveSignal),
            cancellationToken);

    /// <summary>Runs the turn to its end.</summary>
    /// <param name="onPendingInputs">Called right before the run publishes the tool inputs it waits for.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The agent's response.</returns>
    public Task<Microsoft.Agents.AI.AgentResponse> RunAsync(
        Func<IReadOnlyList<PendingToolInputAnnouncement>, CancellationToken, ValueTask>? onPendingInputs,
        CancellationToken cancellationToken)
        => _turn.Agent.RunAsync(
            _messages,
            _session,
            _turn.CreateRunOptions(_session, _inputAnswers, onPendingApprovals: null, onPendingInputs, onLoopIteration: null, onClientCallWithheld: null, onLiveSignal: null),
            cancellationToken);

    /// <summary>
    /// Keeps a turn the client canceled after the model began to answer, when the host asked for it
    /// (<c>Tracon:Sessions:KeepCanceledTurns</c>): the user's message and the text that had streamed.
    /// </summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="partialAnswer">The text that had streamed when the client went away.</param>
    /// <returns>The completion task. A failure to write is logged, never thrown: the turn is already over.</returns>
    public async ValueTask RecordCanceledTurnAsync(HttpContext httpContext, string? partialAnswer)
    {
        if (_session is null)
        {
            return;
        }

#pragma warning disable MAAI001 // PersistPartialMessagesOnCancellation is marked experimental in MAF 1.29.
        var frameworkPersistsPartial = _turn.Agent.GetService<Microsoft.Agents.AI.ChatClientAgentOptions>()
            ?.PersistPartialMessagesOnCancellation == true;
#pragma warning restore MAAI001

        if (frameworkPersistsPartial)
        {
            // The framework already notified the chat history provider with the partial reply on cancellation;
            // only save the session state so the history is not written twice even when KeepCanceledTurns is on.
            try
            {
                await httpContext.RequestServices.GetRequiredService<AgentSessionManager>()
                    .SaveSessionAsync(_turn.Agent, _session, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                AuthorizationGateDiagnostics.CreateLogger(httpContext, "Tracon.Sessions").LogWarning(
                    exception,
                    "The session state of cancelled run '{RunId}' could not be saved.",
                    _turn.RunId);
            }

            return;
        }

        if (httpContext.RequestServices.GetService<Microsoft.Extensions.Options.IOptionsMonitor<TraconSessionOptions>>()
                is not { CurrentValue.KeepCanceledTurns: true })
        {
            return;
        }

        // Only what the user typed. An approval answer, a tool input answer and a tool result are sent as user messages too,
        // but they answer a call of an earlier turn: written alone they would hand the next turn an answer without the call
        // and result it belongs to.
        var carriesTurnDocuments = _turn.CarriesTurnDocuments;
        var asked = _messages
            .Where(message => message.Role == ChatRole.User
                && message.Contents.Count > 0
                && message.Contents.All(static content => content is TextContent or DataContent or UriContent)
                && !(carriesTurnDocuments && TurnDocuments.IsTurnDocument(message)))
            .ToList();

        if (asked.Count == 0)
        {
            return;
        }

        try
        {
            await httpContext.RequestServices.GetRequiredService<AgentSessionManager>()
                .RecordCanceledTurnAsync(_turn.Agent, _session, asked, partialAnswer, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Every exception: no token governs this write (it runs after the request's own token was canceled, with
            // CancellationToken.None), so a timeout inside the store is a failure like any other, and a store that
            // fails (a database error is not one of Tracon's own exceptions) must not turn the end of a disconnected
            // request into a fault. Observability does not break functionality.
            AuthorizationGateDiagnostics.CreateLogger(httpContext, "Tracon.Sessions").LogWarning(
                exception,
                "The canceled turn of run '{RunId}' could not be written to the session history.",
                _turn.RunId);
        }
    }

    /// <summary>Saves the session after the run, recording a lost write race on the run before the exception goes on.</summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the session is saved; nothing happens for a run without a session.</returns>
    /// <exception cref="TraconSessionConflictException">The write lost a race.</exception>
    public ValueTask SaveSessionAsync(HttpContext httpContext, CancellationToken cancellationToken)
        => _session is null
            ? ValueTask.CompletedTask
            : AgentTurnService.SaveSessionRecordingConflictAsync(
                httpContext,
                httpContext.RequestServices.GetRequiredService<AgentSessionManager>(),
                _turn.Agent,
                _session,
                _turn.RunId,
                cancellationToken);
}

/// <summary>A document for one turn (<see cref="TurnDocuments"/>).</summary>
/// <param name="Document">The document.</param>
/// <param name="Recorded">Whether the run's recorded input keeps its content.</param>
internal readonly record struct TurnOnlyDocument(AgentRunDocument Document, bool Recorded);
