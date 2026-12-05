using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// RunEndpoints: feedback, cancellation, and SSE stream.
internal static partial class RunEndpoints
{
    private static async Task<Results<Ok<RunScore>, ProblemHttpResult>> SaveFeedbackAsync(
        Guid runId,
        HttpContext httpContext,
        [FromServices] IRunStore runs,
        [FromServices] IRunScoreStore scores,
        [FromServices] ITenantContext tenants,
        [FromServices] IAuditLog auditLog,
        [FromServices] IAuditActorResolver actorResolver,
        [FromServices] ILoggerFactory loggerFactory,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        [FromServices] TimeProvider? timeProvider,
        [FromServices] TraconMetrics metrics,
        CancellationToken cancellationToken)
    {
        var (bound, bindError) = await RequestBodyBinding
            .ReadAsync<RunFeedbackRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        // A caller that sends no name keeps today's behavior: one score per
        // author per target, named 'overall' — the same name the migration
        // gave every row written before scores had names.
        var name = string.IsNullOrWhiteSpace(request.Name) ? RunScoreRules.DefaultName : request.Name;

        if (!RunScoreRules.IsValidName(name))
        {
            return InvalidFeedback(RunScoreRules.NameDescription);
        }

        if (request.Kind == RunScoreKind.Categorical)
        {
            if (string.IsNullOrWhiteSpace(request.TextValue))
            {
                return InvalidFeedback("A categorical score ('categorical') needs a 'textValue'.");
            }

            if (request.TextValue.Length > RunScoreRules.MaxTextValueLength)
            {
                return InvalidFeedback(
                    $"'textValue' can be at most {RunScoreRules.MaxTextValueLength} characters.");
            }

            if (request.Value is not null)
            {
                return InvalidFeedback("A categorical score ('categorical') carries no numeric 'value'.");
            }
        }
        else
        {
            if (request.TextValue is not null)
            {
                return InvalidFeedback("Only a categorical score ('categorical') carries a 'textValue'.");
            }

            if (request.Value is null)
            {
                return InvalidFeedback("A numeric score needs a 'value'.");
            }

            if (request.Kind == RunScoreKind.Binary && request.Value is not (0 or 1))
            {
                return InvalidFeedback("A binary score ('binary') can only be 0 or 1.");
            }

            if (request.Kind == RunScoreKind.Stars && request.Value is < 1 or > 5)
            {
                return InvalidFeedback("A star score ('stars') must be between 1 and 5.");
            }
        }

        var run = await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        // "Does not exist" and "belongs to another tenant" return the SAME
        // 404; a separate message would leak existence
        if (run is null || !string.Equals(run.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return NotFoundFeedback(runId);
        }

        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler, tenants, runId, run.AgentName, run.SessionId,
                    attributionContext, RunAccess.Feedback, NotFoundFeedback(runId), httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();

        var saved = await scores.UpsertAsync(
            new RunScore
            {
                TenantId = tenants.TenantId,
                RunId = runId,
                MessageId = string.IsNullOrWhiteSpace(request.MessageId) ? null : request.MessageId,
                Name = name,
                Kind = request.Kind,
                Value = request.Value,
                TextValue = request.TextValue,
                Comment = string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment,
                Source = "human",
                Author = actorResolver.Resolve(),
                CreatedAt = now,
            },
            cancellationToken).ConfigureAwait(false);

        await AuditRecorder.WriteAsync(
            auditLog,
            actorResolver,
            loggerFactory.CreateLogger("Tracon.RunEndpoints"),
            metrics,
            tenants.TenantId,
            action: "run.feedback.save",
            entity: $"run_score:{saved.Id}",
            before: null,
            after: AuditPayload.Write(writer =>
            {
                writer.WriteString("runId", runId.ToString());
                writer.WriteString("name", saved.Name);
                writer.WriteString("kind", saved.Kind.ToString());

                if (saved.Value is { } value)
                {
                    writer.WriteNumber("value", value);
                }
                else
                {
                    writer.WriteNull("value");
                }

                if (saved.TextValue is { } textValue)
                {
                    writer.WriteString("textValue", textValue);
                }
            }),
            cancellationToken).ConfigureAwait(false);

        return TypedResults.Ok(saved);
    }

    /// <summary>
    /// Requests cancellation of a run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The endpoint asks the authorization gate and hands the run to <see cref="IRunCancellationService"/>, which holds the
    /// order of the steps for this endpoint and for host code alike. Endpoint behavior:
    /// </para>
    /// <list type="bullet">
    /// <item>
    /// If the run does not exist or belongs to another tenant, <c>404</c> (both are the
    /// same, to avoid leaking existence).
    /// </item>
    /// <item>
    /// If the run has ended (<see cref="RunStatus.Completed"/>, <see cref="RunStatus.Failed"/> or
    /// <see cref="RunStatus.Canceled"/>), <c>409</c> is returned along with the current status.
    /// </item>
    /// <item>
    /// A run that waits for a person (<see cref="RunStatus.AwaitingInput"/>, <see cref="RunStatus.AwaitingApproval"/>) is
    /// closed <see cref="RunStatus.Canceled"/> by the call: what it waits on (the open requests of a workflow, the pending
    /// tool approvals of an agent) is closed first, so an answer that comes later is refused. <c>202</c> with the run
    /// already <see cref="RunStatus.Canceled"/>. The earlier behavior was <c>409</c>.
    /// </item>
    /// <item>
    /// An agent run whose tool approval was decided stays <see cref="RunStatus.AwaitingApproval"/>, and the decision queued
    /// a run of its own. The call cancels that run: the <c>202</c> body and its <c>Location</c> are that run's, and a run
    /// that has finished answers <c>409</c>.
    /// </item>
    /// <item>
    /// Otherwise the request tries two paths, in this order, and returns <c>202</c> when either
    /// reached the run. <strong>1.</strong> The run's job (a queued run and its job share one
    /// id) is canceled in the queue. <strong>2.</strong> The run is registered in this process's
    /// <see cref="IRunCancellationRegistry"/>, and its source is canceled. When neither did,
    /// <strong>3.</strong> the request is written onto the <c>runs</c> row
    /// (<see cref="IRunStore.RequestCancellationAsync"/>) and the instance that owns the run
    /// reads it on its next heartbeat; this path needs <c>Tracon:RunReconciliation:Enabled</c>, and
    /// without it the call returns <c>409</c>.
    /// </item>
    /// <item>
    /// The job is canceled BEFORE the local source. The other order makes the
    /// worker see its handler stop while the job still reads <c>Running</c>, so with
    /// <c>AsyncRun.MaxAttempts</c> above 1 the job is leased again and the run, closed
    /// <see cref="RunStatus.Canceled"/>, comes back to <see cref="RunStatus.Running"/>.
    /// </item>
    /// <item>
    /// A <see cref="RunStatus.Queued"/> run whose job was canceled and that is NOT registered
    /// in this process is not executing YET. The <c>runs</c> row is closed directly to
    /// <see cref="RunStatus.Canceled"/> right here: since the worker never picked up the job,
    /// <c>RunRecordingAgent</c> will never close this row. A <see cref="RunStatus.Queued"/> run
    /// that IS registered is a workflow run waiting in this process for a concurrency slot
    /// (<c>TraconWorkflowOptions.MaxConcurrentRuns</c>); its own runner closes the row.
    /// </item>
    /// </list>
    /// </remarks>
    private static async Task<Results<Accepted<RunRecord>, ProblemHttpResult>> CancelRunAsync(
        Guid runId,
        [FromServices] IRunStore runs,
        [FromServices] IRunCancellationService cancellation,
        [FromServices] ITenantContext tenants,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var run = await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        // "Does not exist" and "belongs to another tenant" return the SAME
        // 404; a separate message would leak existence (the same rationale
        // applies in SaveFeedbackAsync).
        if (run is null || !string.Equals(run.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return NotFound(runId);
        }

        // Checked before the status is read: a denied caller must not learn
        // whether the run is still executing.
        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler, tenants, runId, run.AgentName, run.SessionId,
                    attributionContext, RunAccess.Cancel, NotFound(runId), httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        var result = await cancellation.CancelAsync(runId, reason: null, cancellationToken).ConfigureAwait(false);

        switch (result.Outcome)
        {
            case RunCancellationOutcome.Canceled:
            case RunCancellationOutcome.Requested:
                // 202: cancellation was only REQUESTED for a run that is still stopping. cts.Cancel() is not a
                // guarantee; the agent sees the token at its next check point. The final status is read from
                // 'GET /api/runs/{id}'.
                return TypedResults.Accepted($"/api/runs/{(result.Run ?? run).Id}", result.Run ?? run);

            case RunCancellationOutcome.NotReachable:
                // Neither this process nor a queued job holds the run: it may be running on a different instance, or the
                // process may have restarted mid-run, and nothing would read a request left on its row.
                return TypedResults.Problem(
                    title: "Run is not executing on this instance",
                    detail: $"Run '{(result.Run ?? run).Id}' shows as '{(result.Run ?? run).Status}' but neither a queued job nor this process holds it. " +
                            "It may be running on a different instance, or the process may have restarted mid-run. " +
                            "Enable Tracon:RunReconciliation so the owning instance reads the cancellation on its heartbeat.",
                    statusCode: StatusCodes.Status409Conflict);

            case RunCancellationOutcome.NotFound:
                return NotFound(runId);

            default:
                return TypedResults.Problem(
                    title: "Run already ended",
                    detail: (result.Run ?? run).Id == runId
                        ? $"Run '{runId}' is already in status '{(result.Run ?? run).Status}'."
                        : $"Run '{runId}' waits for a tool approval that was decided; the run that carries the decision out, '{(result.Run ?? run).Id}', is already in status '{(result.Run ?? run).Status}'.",
                    statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<Results<Ok<IReadOnlyList<RunScore>>, ProblemHttpResult>> ListFeedbackAsync(
        Guid runId,
        [FromServices] IRunStore runs,
        [FromServices] IRunScoreStore scores,
        [FromServices] ITenantContext tenants,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var run = await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        if (run is null || !string.Equals(run.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return NotFoundFeedback(runId);
        }

        // Reading scores is Read, not Feedback: the scores belong to the run,
        // and a reader who may see the run may see what was scored on it.
        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler, tenants, runId, run.AgentName, run.SessionId,
                    attributionContext, RunAccess.Read, NotFoundFeedback(runId), httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        var list = await scores.ListAsync(tenants.TenantId, runId, cancellationToken).ConfigureAwait(false);

        return TypedResults.Ok(list);
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteFeedbackAsync(
        Guid runId,
        Guid scoreId,
        [FromServices] IRunStore runs,
        [FromServices] IRunScoreStore scores,
        [FromServices] ITenantContext tenants,
        [FromServices] IAuditLog auditLog,
        [FromServices] IAuditActorResolver actorResolver,
        [FromServices] ILoggerFactory loggerFactory,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        [FromServices] TraconMetrics metrics,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var run = await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        if (run is null || !string.Equals(run.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return NotFoundFeedback(runId);
        }

        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler, tenants, runId, run.AgentName, run.SessionId,
                    attributionContext, RunAccess.Feedback, NotFoundFeedback(runId), httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        // 🚨 The gate above was asked about `runId`, but the store deletes by
        // `scoreId` alone - IRunScoreStore.DeleteAsync takes no run id. Without
        // this check the two identities are never tied together, so a caller
        // allowed to score run A could delete a score belonging to run B by
        // naming A in the route: the gate would answer about A and the store
        // would delete B's row. The route's run must actually own the score.
        var runScores = await scores.ListAsync(tenants.TenantId, runId, cancellationToken).ConfigureAwait(false);

        if (!runScores.Any(score => score.Id == scoreId))
        {
            return ScoreNotFound(scoreId);
        }

        if (!await scores.DeleteAsync(tenants.TenantId, scoreId, cancellationToken).ConfigureAwait(false))
        {
            return ScoreNotFound(scoreId);
        }

        await AuditRecorder.WriteAsync(
            auditLog,
            actorResolver,
            loggerFactory.CreateLogger("Tracon.RunEndpoints"),
            metrics,
            tenants.TenantId,
            action: "run.feedback.delete",
            entity: $"run_score:{scoreId}",
            before: null,
            after: null,
            cancellationToken).ConfigureAwait(false);

        return TypedResults.NoContent();
    }

    private static ProblemHttpResult InvalidFeedback(string detail)
        => TypedResults.Problem(
            title: "Score invalid",
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest);

    private static ProblemHttpResult NotFoundFeedback(Guid runId) => NotFound(runId);

    private static ProblemHttpResult NotFound(Guid runId)
        => TypedResults.Problem(
            title: "Run not found",
            detail: $"There is no run with id '{runId}'.",
            statusCode: StatusCodes.Status404NotFound);

    private static ProblemHttpResult ScoreNotFound(Guid scoreId)
        => TypedResults.Problem(
            title: "Score not found",
            detail: $"There is no score with id '{scoreId}'.",
            statusCode: StatusCodes.Status404NotFound);

    /// <summary>The response a denied LIST gets: 403, with no run identity in it.</summary>
    private static ProblemHttpResult NotAuthorized()
        => TypedResults.Problem(
            title: "Run not authorized",
            detail: "The registered IRunAuthorizationHandler denied this request.",
            statusCode: StatusCodes.Status403Forbidden);

    /// <summary>
    /// Writes events as SSE; polls for new events while the run is in progress.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The event store does not offer a notification channel, so the live
    /// stream is served by polling. Order: <em>the status is read first</em>,
    /// then events are drained. The other way around, a run that completes
    /// between the two steps could have its final events left unwritten when
    /// the loop ends.
    /// </para>
    /// <para>
    /// Because events are append-only, replay and live
    /// streaming go through the same code path; the client sees no difference.
    /// </para>
    /// </remarks>
    private sealed class RunEventStream(Guid runId, IRunStore runs, TimeSpan pollInterval) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);

            var cancellationToken = httpContext.RequestAborted;
            var timeProvider = httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var next = SseWriter.ReadResumeSequence(httpContext.Request);
            var writer = await SseWriter.StartAsync(httpContext.Response, cancellationToken).ConfigureAwait(false);
            // Stops the writer's keep-alive loop before the response ends.
            await using var writerScope = writer.ConfigureAwait(false);

            try
            {
                // First block, before any event: this is the stream a client resumes with Last-Event-ID, and a
                // browser's EventSource reconnects to it on its own after a restart. A fixed delay does not spread
                // that wave out: it makes the wait the same, and known, for every client instead of leaving it to
                // the default of each browser. It is not an option; adding one later does not break anyone.
                await writer.WriteRetryAsync(ReconnectDelay, cancellationToken).ConfigureAwait(false);

                // 'Queued' is also an EXPECTED intermediate status — the
                // worker may not have picked up the job yet; the tail keeps reading it.
                // A run whose row is gone ends the stream: the existence check above
                // already passed.
                //
                // The idle comment goes out on EVERY empty poll (RunEventPollInterval), not after a silence: the
                // console and the client packages size their idle limits from this cadence, so it is part of the
                // contract. It also hides the writer's own silence-based keep-alive, because every write resets that
                // timer; it never fires on this stream. Do not "fix" the second by tying the first to it: a longer
                // gap would break the idle limits, and would leave a proxy that ignores the no-buffering header
                // holding the first event even longer.
                await foreach (var (runEvent, _) in RunEventTail
                                   .ReadAsync(
                                       runs,
                                       runId,
                                       next,
                                       pollInterval,
                                       timeProvider,
                                       token => new ValueTask(writer.WriteKeepAliveAsync("waiting", token)),
                                       cancellationToken)
                                   .ConfigureAwait(false))
                {
                    await writer.WriteEventAsync(
                        runEvent.Sequence,
                        EventName(runEvent.Type),
                        JsonSerializer.Serialize(runEvent, JsonOptions),
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The client disconnected; there is no one left to write to. Only
                // then: a store's own timeout must not end the stream as if the
                // run had finished.
            }
        }

        private static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);

        /// <summary>How long a client that reconnects on its own waits before it does.</summary>
        private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(3);

        /// <summary>
        /// Translates the event type to an SSE event name. These names are a
        /// <strong>stable</strong> contract; changing them breaks clients. The
        /// first ten are shipped and their strings are FIXED
        /// (<c>RunEventFrameNameContractTests</c> pins them); the rest complete
        /// the table using the names the console's <c>EVENT_STYLE</c>
        /// (<c>run-detail.tsx</c>) already carried.
        /// </summary>
        private static string EventName(RunEventType type) => type switch
        {
            RunEventType.RunStarted => "run.started",
            RunEventType.MessageDelta => "message.delta",
            RunEventType.MessageCompleted => "message.completed",
            RunEventType.ToolInvoking => "tool.invoking",
            RunEventType.ToolInvoked => "tool.invoked",
            RunEventType.ToolFailed => "tool.failed",
            RunEventType.RunCompleted => "run.completed",
            RunEventType.RunFailed => "run.failed",
            RunEventType.ChildRunStarted => "child.started",
            RunEventType.ChildRunCompleted => "child.completed",
            RunEventType.HistoryCompacted => "history.compacted",
            RunEventType.WorkflowStarted => "workflow.started",
            RunEventType.SuperStepStarted => "superstep.started",
            RunEventType.SuperStepCompleted => "superstep.completed",
            RunEventType.ExecutorInvoked => "executor.invoked",
            RunEventType.ExecutorCompleted => "executor.completed",
            RunEventType.ExecutorFailed => "executor.failed",
            RunEventType.WorkflowOutput => "workflow.output",
            RunEventType.WorkflowRequest => "workflow.request",
            RunEventType.RunAwaitingInput => "run.awaiting-input",
            RunEventType.ContentMasked => "content.masked",
            RunEventType.ContentBlocked => "content.blocked",
            RunEventType.ModelFallbackUsed => "model.fallback-used",
            RunEventType.ReasoningDelta => "reasoning.delta",
            RunEventType.DocumentAttached => "document.attached",
            RunEventType.ToolOutputTruncated => "tool.output-truncated",
            RunEventType.RunContinuationBlocked => "run.continuation-blocked",
            RunEventType.StructuredResponseRejected => "structured-response.rejected",
            RunEventType.StructuredResponseRepairAttempted => "structured-response.repair-attempted",
            RunEventType.Custom => "custom",
            RunEventType.ChildRunTimedOut => "child.timed-out",
            RunEventType.LoopIterationCompleted => "loop.iteration-completed",
            RunEventType.SessionWriteConflicted => "session.write-conflicted",
            RunEventType.WorkflowResponseApplied => "workflow.response-applied",
            _ => "unknown",
        };
    }
}

[Description("Request body for writing a run/message score.")]
internal sealed record RunFeedbackRequest
{
    /// <remarks>
    /// Must match <c>[A-Za-z0-9._-]{1,64}</c>, the rule
    /// <see cref="RunScoreRules"/> carries. The same author can write more than
    /// one name onto the same run; writing the same name twice updates the
    /// existing row.
    /// </remarks>
    [Description(
        "The score's stable, low-cardinality name. Left blank it becomes\n" +
        "`overall`.")]
    public string? Name { get; init; }

    [Description("The format of the score.")]
    public required RunScoreKind Kind { get; init; }

    [Description(
        "0/1 for RunScoreKind.Binary, 1 to 5 for\n" +
        "RunScoreKind.Stars, 0 to 100 for\n" +
        "RunScoreKind.Numeric. Left out for\n" +
        "RunScoreKind.Categorical, required otherwise.")]
    public double? Value { get; init; }

    [Description(
        "The categorical label. Required for RunScoreKind.Categorical\n" +
        "and rejected for every other kind.")]
    public string? TextValue { get; init; }

    [Description("The id of the scored message. If left blank, the score applies to the whole run.")]
    public string? MessageId { get; init; }

    [Description("Free-text comment.")]
    public string? Comment { get; init; }
}
