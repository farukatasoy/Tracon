using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// AgentEndpoints: SSE run stream and helper methods.
internal static partial class AgentEndpoints
{
    /// <summary>
    /// Writes the response for a trial run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// By default <paramref name="streaming"/> is on and the response is SSE; it
    /// is written as a separate <see cref="IResult"/> because the status code
    /// cannot be changed once the stream has started, so an <c>event: error</c>
    /// frame is sent on failure instead.
    /// </para>
    /// <para>
    /// The first frame is <c>run</c> and carries the run id. The id is
    /// generated <em>by the caller</em>, using <see cref="TraconRunOptions"/>;
    /// otherwise the wrapper that writes the run record would generate its own
    /// id, and the streaming response could never be correlated with the
    /// <c>/api/runs/{id}</c> record.
    /// </para>
    /// <para>
    /// When <paramref name="streaming"/> is off (<c>Idempotency-Key</c>),
    /// the response is a single JSON body: since headers/status code have not
    /// been sent yet, an error can be returned with a real HTTP status code
    /// (502) — unlike the SSE branch, an <c>event: error</c> frame is not needed here.
    /// </para>
    /// </remarks>
    private sealed class AgentRunStream(
        PreparedTurn turn,
        bool streaming) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);

            if (streaming)
            {
                await ExecuteStreamingAsync(httpContext).ConfigureAwait(false);
            }
            else
            {
                await ExecuteBufferedAsync(httpContext).ConfigureAwait(false);
            }
        }

        private async Task ExecuteStreamingAsync(HttpContext httpContext)
        {
            var cancellationToken = httpContext.RequestAborted;
            var writer = await SseWriter.StartAsync(httpContext.Response, cancellationToken).ConfigureAwait(false);
            // Stops the writer's keep-alive loop before the response ends.
            await using var writerScope = writer.ConfigureAwait(false);

            // A live signal is written from inside the run, and a tool's progress from a task of its own, while this
            // method writes the updates: the frame id is taken under the same gate as the frame, so the ids follow
            // the order on the wire.
            var frames = new FrameSequence((id, name, data, token) => writer.WriteEventAsync(id, name, data, token));
            await using var framesScope = frames.ConfigureAwait(false);

            // What a canceled turn keeps (Tracon:Sessions:KeepCanceledTurns): the model must have started to answer, and the text
            // that streamed so far is the partial answer.
            OpenedTurn? opened = null;
            var sawUpdate = false;
            var streamEnded = false;
            var partialAnswer = new System.Text.StringBuilder();

            try
            {
                opened = await turn.OpenAsync(httpContext, cancellationToken).ConfigureAwait(false);

                await frames.WriteAsync(
                    "run",
                    JsonSerializer.Serialize(new AgentRunAccepted(turn.RunId, turn.Request.SessionId), JsonOptions),
                    cancellationToken).ConfigureAwait(false);

                var updates = opened.RunStreamingAsync(
                    // A separate 'approvals' frame, sent right before the stream's own 'done' frame, is how the
                    // console's approval card learns an entity's name (see PreparedTurn.CreateRunOptions).
                    onPendingApprovals: async (announcements, hookCancellation) =>
                        await frames.WriteAsync(
                            "approvals",
                            JsonSerializer.Serialize(announcements, JsonOptions),
                            hookCancellation).ConfigureAwait(false),

                    // The same slot as the 'approvals' frame: right before 'done'.
                    onPendingInputs: async (announcements, hookCancellation) =>
                        await frames.WriteAsync(
                            "inputs",
                            JsonSerializer.Serialize(announcements, JsonOptions),
                            hookCancellation).ConfigureAwait(false),

                    // The loop evaluator hands over each iteration event between two iterations, so this frame
                    // lands after the last update of the iteration and before the first of the next. The data is the
                    // event GET /api/runs/{id}/events serves, byte for byte.
                    onLoopIteration: async (iteration, hookCancellation) =>
                        await frames.WriteAsync(
                            "loop.iteration-completed",
                            RunNoticeMirror.Serialize(iteration),
                            hookCancellation).ConfigureAwait(false),
                    onClientCallWithheld: null,

                    // Citations, hosted content, context and tool progress, as the run records them: the event GET
                    // /api/runs/{id}/events serves, byte for byte. Written with the request's token, not the run's
                    // call: a tool that gives up must not cut a frame in the middle.
                    onLiveSignal: async (signal, _) =>
                        await frames.WriteAsync(
                            RunNoticeMirror.FrameName,
                            RunNoticeMirror.Serialize(signal),
                            cancellationToken).ConfigureAwait(false),
                    cancellationToken);

                List<string>? pending = null;

                // ANY update, not the last one. A tool turn cut at the limit
                // raises it too; the notice scan then finds no event, which costs one
                // read. Missing the final turn's reason would lose the notice. A content-filter reason
                // may leave a notice as well.
                var sawIncomplete = false;

                await foreach (var update in updates.ConfigureAwait(false))
                {
                    if (!opened.HasSession && ChildRunApproval.Describe(update.Contents) is { } names)
                    {
                        (pending ??= []).Add(names);
                    }

                    sawIncomplete |= FinishReasonDetectingChatClient.IsIncomplete(update.FinishReason);

                    sawUpdate = true;
                    partialAnswer.Append(update.Text);

                    var payload = JsonSerializer.Serialize(update, AIJsonUtilities.DefaultOptions);
                    await frames.WriteAsync("update", payload, cancellationToken).ConfigureAwait(false);
                }

                // The model finished: a disconnect from here on is not a canceled turn, and the history already holds it.
                streamEnded = true;

                if (pending is not null)
                {
                    await CloseUnanswerableRunAsync(httpContext).ConfigureAwait(false);

                    await frames.WriteAsync(
                        "error",
                        JsonSerializer.Serialize(
                            new AgentRunFailed(
                                SessionlessApprovalRun.ErrorType,
                                ApprovalNeedsSession(string.Join(", ", pending.Distinct(StringComparer.Ordinal)))),
                            JsonOptions),
                        cancellationToken).ConfigureAwait(false);

                    return;
                }

                await opened.SaveSessionAsync(httpContext, cancellationToken).ConfigureAwait(false);

                await RunNoticeMirror
                    .WriteAsync(httpContext, turn.RunId, frames, sawIncomplete, cancellationToken)
                    .ConfigureAwait(false);

                await frames.WriteAsync(
                    "done",
                    JsonSerializer.Serialize(new AgentRunCompleted(turn.Request.SessionId), JsonOptions),
                    cancellationToken).ConfigureAwait(false);
            }
            // 🚨 `when (httpContext.RequestAborted.IsCancellationRequested)`,
            // not a bare catch. HttpClient reports its own request timeout as a
            // TaskCanceledException, so a provider that never answers raises one
            // while the client is still connected and waiting; a bare catch
            // ended the response as if the CLIENT had gone away, and the caller
            // saw a clean, empty success.
            catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
            {
                // The client disconnected. No one is left to write to; the turn itself is kept only when the host asked for it.
                if (opened is not null && sawUpdate && !streamEnded)
                {
                    await opened.RecordCanceledTurnAsync(httpContext, partialAnswer.ToString()).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // The SSE headers (200, text/event-stream) have ALREADY been
                // sent. A narrow 'when' filter (only TraconException/InvalidOperationException/
                // HttpRequestException) would miss real provider SDK exceptions uncaught
                // (e.g. Anthropic's AnthropicApiException derives DIRECTLY from Exception,
                // NOT from HttpRequestException) — the connection would close WITHOUT
                // producing an 'error' frame, and the client would mistake this for
                // silent success. Nothing goes uncaught here: the client ALWAYS
                // receives an 'error' frame.
                var (failureType, failureMessage) = AgentTurnService.DescribeStreamFailure(ex, turn.RunId, httpContext);

                await frames.WriteAsync(
                    "error",
                    JsonSerializer.Serialize(new AgentRunFailed(failureType, failureMessage), JsonOptions),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }

        /// <summary>The text a caller gets when a run without a session stopped at a tool approval.</summary>
        /// <param name="pending">The names of the tools that wait for approval.</param>
        /// <returns>The error message.</returns>
        private string ApprovalNeedsSession(string pending)
            => $"Agent '{turn.AgentName}' asked for approval to call '{pending}'. An approval is answered in the next turn " +
               "of a session, and this run has no 'sessionId', so it can never be answered; the run was closed as " +
               "failed. Run the agent with a 'sessionId' to answer approvals.";

        /// <summary>Closes the run, which stopped at an approval nobody can answer, as failed.</summary>
        /// <param name="httpContext">The request, for the run store, the tenant and the logger.</param>
        /// <returns>A task that completes when the row is written or the failure is logged.</returns>
        /// <remarks>Not the request's token: a caller that went away must not leave the run waiting forever.</remarks>
        private ValueTask CloseUnanswerableRunAsync(HttpContext httpContext)
            => SessionlessApprovalRun.CloseAsFailedAsync(
                httpContext.RequestServices.GetService<RunClosure>(),
                turn.RunId,
                httpContext.RequestServices.GetRequiredService<ITenantContext>().TenantId,
                httpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Tracon.AgentEndpoints"),
                CancellationToken.None);

        private async Task ExecuteBufferedAsync(HttpContext httpContext)
        {
            var cancellationToken = httpContext.RequestAborted;

            try
            {
                var opened = await turn.OpenAsync(httpContext, cancellationToken).ConfigureAwait(false);

                IReadOnlyList<PendingToolInputAnnouncement>? inputs = null;

                var response = await opened.RunAsync(
                    // The non-streaming body carries the requests as 'inputs' instead of an SSE frame.
                    onPendingInputs: (announcements, _) =>
                    {
                        inputs = announcements;

                        return ValueTask.CompletedTask;
                    },
                    cancellationToken).ConfigureAwait(false);

                // Without a session nobody can ever answer the approval this run
                // stopped at; a 200 left it waiting forever.
                if (!opened.HasSession && ChildRunApproval.Describe(response.Messages) is { } pending)
                {
                    await CloseUnanswerableRunAsync(httpContext).ConfigureAwait(false);

                    await Results.Problem(
                            title: "Approval requires a session",
                            detail: ApprovalNeedsSession(pending),
                            statusCode: StatusCodes.Status409Conflict,
                            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["errorType"] = SessionlessApprovalRun.ErrorType,
                            })
                        .ExecuteAsync(httpContext).ConfigureAwait(false);

                    return;
                }

                await opened.SaveSessionAsync(httpContext, cancellationToken).ConfigureAwait(false);

                await Results.Json(
                        new AgentRunResult(turn.RunId, turn.Request.SessionId, response, inputs),
                        AIJsonUtilities.DefaultOptions,
                        statusCode: StatusCodes.Status200OK)
                    .ExecuteAsync(httpContext).ConfigureAwait(false);
            }
            // 🚨 `when (httpContext.RequestAborted.IsCancellationRequested)`,
            // not a bare catch. HttpClient reports its own request timeout as a
            // TaskCanceledException, so a provider that never answers raises one
            // while the client is still connected and waiting; a bare catch
            // ended the response as if the CLIENT had gone away, and the caller
            // saw a clean, empty success.
            catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
            {
                // The client disconnected.
            }
            catch (Exception ex)
            {
                await AgentTurnService.DescribeFailure(ex, turn.RunId, httpContext)
                    .ExecuteAsync(httpContext).ConfigureAwait(false);
            }
        }

        private static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);

        private sealed record AgentRunAccepted(Guid RunId, string? SessionId);

        private sealed record AgentRunCompleted(string? SessionId);

        private sealed record AgentRunFailed(string Type, string Message);

        /// <summary>The JSON response for a non-streaming (Idempotency-Key) run.</summary>
        private sealed record AgentRunResult(
            Guid RunId,
            string? SessionId,
            Microsoft.Agents.AI.AgentResponse Response,
            IReadOnlyList<PendingToolInputAnnouncement>? Inputs);
    }

    internal static async ValueTask<AgentDescriptor?> FindDescriptorAsync(
        IAgentCatalog catalog,
        string name,
        CancellationToken cancellationToken)
    {
        foreach (var descriptor in await catalog.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(descriptor.Name, name, StringComparison.Ordinal))
            {
                return descriptor;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads one version of an agent's definition from the source that serves the agent, which is not always the definition
    /// store.
    /// </summary>
    /// <param name="services">The request's services.</param>
    /// <param name="agentName">The agent's name.</param>
    /// <param name="version">The version.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The definition; <see langword="null"/> when the agent has none of that version to read.</returns>
    /// <exception cref="TraconException">A source failed.</exception>
    internal static async ValueTask<AgentDefinition?> FindDefinitionVersionAsync(
        IServiceProvider services,
        string agentName,
        int version,
        CancellationToken cancellationToken)
    {
        var found = await services.GetRequiredService<AgentDefinitionLookup>()
            .FindAsync(agentName, version, cancellationToken)
            .ConfigureAwait(false);

        return found.Definition;
    }

    private static ProblemHttpResult NotFound(string name)
        => TypedResults.Problem(
            title: "Agent not found",
            detail: $"There is no agent named '{name}'.",
            statusCode: StatusCodes.Status404NotFound);

    /// <summary>
    /// The answer for a version-history read when <see cref="IAgentDefinitionStore"/>
    /// holds nothing under <paramref name="name"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// "The database store has no row" and "there is no such agent" are not the
    /// same statement. A code agent's definition lives in the
    /// <c>CodeAgentRegistration</c> singleton and an <c>IAgentSource</c> agent's
    /// lives in that source; neither is ever written to the store, so the plain
    /// "no such agent" answer contradicts <c>GET /api/agents/{name}</c>, which
    /// answers <c>200</c> for the same name at the same moment.
    /// </para>
    /// <para>
    /// The status stays <c>404</c> — the version-history resource really does not
    /// exist — but the reason is what the caller acts on, and the two reasons
    /// call for different actions: edit the application source, or edit whatever
    /// the named agent source reads.
    /// </para>
    /// </remarks>
    private static async ValueTask<ProblemHttpResult> NoVersionHistoryAsync(
        IAgentCatalog catalog,
        string name,
        CancellationToken cancellationToken)
    {
        var descriptor = await FindDescriptorAsync(catalog, name, cancellationToken).ConfigureAwait(false);

        return descriptor?.Origin switch
        {
            AgentDefinitionOrigin.Code => TypedResults.Problem(
                title: VersionHistoryMissingTitle,
                detail: $"'{name}' is defined in code. A code definition is not stored on the server, " +
                        "so it has no version history; its history is the application's source history.",
                statusCode: StatusCodes.Status404NotFound),
            AgentDefinitionOrigin.Custom => TypedResults.Problem(
                title: VersionHistoryMissingTitle,
                detail: $"'{name}' belongs to the '{descriptor.SourceName}' agent source. Its definition " +
                        "is not stored on the server, so it has no version history.",
                statusCode: StatusCodes.Status404NotFound),
            _ => NotFound(name),
        };
    }

    /// <summary>Shared by both version-history reads so they cannot drift apart.</summary>
    private const string VersionHistoryMissingTitle = "Agent has no version history";

    /// <summary>
    /// Reads the body by hand (instead of minimal API's automatic JSON
    /// binding): a parsing error (for example, an unrecognized enum value)
    /// thus falls under this endpoint's own <c>400</c> contract, rather than
    /// falling through to a generic <c>500</c> from a <see cref="JsonException"/>
    /// thrown and left uncaught during minimal API's binding stage.
    /// </summary>
    /// <remarks>
    /// <strong>This used to be a second, hand-rolled copy</strong> of
    /// <see cref="RequestBodyBinding.ReadAsync{T}"/> that called
    /// <c>ReadFromJsonAsync</c> with no options at all, so the three agent
    /// definition endpoints silently missed everything the shared reader adds:
    /// <c>RespectNullableAnnotations</c>, and the enum converter that names a
    /// refused value and its alternatives. Both readers already produced the
    /// same title and the same status, which is what let the copy sit here
    /// unnoticed. It now delegates.
    /// </remarks>
    private static async Task<(AgentDefinitionRequest? Request, ProblemHttpResult? Error)> BindAgentDefinitionRequestAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken)
        => await RequestBodyBinding
            .ReadAsync<AgentDefinitionRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);
}
