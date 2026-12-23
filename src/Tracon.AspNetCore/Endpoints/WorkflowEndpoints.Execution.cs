using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// WorkflowEndpoints: run, resume, checkpoint, and response handlers.
internal static partial class WorkflowEndpoints
{
    private static async Task<IResult> RunAsync(
        string name,
        [FromServices] IWorkflowRunner? runner,
        [FromServices] QuotaEnforcer? quotaEnforcer,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        [FromServices] ISessionStore sessionStore,
        [FromServices] IRunStore runStore,
        [FromServices] IOptionsMonitor<TraconSessionOwnershipOptions>? sessionOwnershipOptions,
        [FromServices] IOptionsMonitor<TraconOptions> traconOptions,
        [FromServices] ITenantContext tenantContext,
        ITraconDrainState drainState,
        string prefix,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        // 🚨 Checked BEFORE anything else, like the agent run endpoint: a
        // request refused here opens no 'runs' row and queues no job.
        if (DrainGate.Check(drainState) is { } drainProblem)
        {
            return drainProblem;
        }

        if (runner is null)
        {
            return NotRegistered();
        }

        var (request, bindError) = await RequestBodyBinding
            .ReadOptionalAsync<WorkflowRunHttpRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        // Attribution is checked BEFORE the run starts, the same order
        // as the agent run endpoint (attribution → authorization → quota):
        // an oversized label set is refused, never trimmed.
        if (RunAttributionGate.Check(attributionContext) is { } attributionProblem)
        {
            return attributionProblem;
        }

        if (await runner.GetAsync(name, cancellationToken).ConfigureAwait(false) is not { } descriptor)
        {
            return NotFound(name);
        }

        // 🚨 Checked BEFORE the quota gate: an unauthorized call must not
        // consume the tenant's quota, same ordering as
        // the agent run endpoint (AgentEndpoints.cs).
        if (await RunAuthorizationGate
                .CheckRunAsync(runAuthorizationHandler, tenantContext, RunChannel.HttpApi, name, request?.SessionId, attributionContext, httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        // 🚨 Ownership guards the run surface too; see
        // AgentEndpoints for why the session endpoints alone are not enough.
        if (await SessionOwnershipGate
                .CheckRunSessionAsync(sessionOwnershipOptions, attributionContext, sessionStore, runStore, request?.SessionId, httpContext, cancellationToken)
                .ConfigureAwait(false) is { } ownershipProblem)
        {
            return ownershipProblem;
        }

        // Workflow runs pass through the SAME quota gate as
        // agents (see AgentEndpoints.cs, same pattern) — this check did not
        // exist before, and any defined quota (run count, tokens, cost)
        // could be bypassed via workflows.
        if (await QuotaGate
                .CheckAsync(quotaEnforcer, tenantContext, name, httpContext, cancellationToken)
                .ConfigureAwait(false) is { } quotaProblem)
        {
            return quotaProblem;
        }

        // The values are checked against the workflow's schema BEFORE the
        // stream opens, so the answer is a proper 400 with the SAME body an
        // agent run gives (missingParameters / unknownParameters /
        // tooLongParameters) - impossible once the SSE headers are sent. Last in
        // the order, like the agent run endpoint: attribution, authorization,
        // quota, parameters. The runner checks again: it is the authority, this
        // gate only answers early.
        var parameterCheck = AgentParameterValidator.ValidateValues(
            descriptor.Parameters,
            request?.Parameters,
            traconOptions.CurrentValue.MaxParameterValueLength);

        if (!parameterCheck.IsValid)
        {
            return AgentParameterGate.Problem(parameterCheck);
        }

        // A bad session id is refused before the 202 and before the
        // stream opens; the streamed path used to answer 200 and an SSE error frame.
        if (request?.SessionId is { Length: > 0 } requested && WorkflowSessionId.Problem(requested) is { } sessionProblem)
        {
            return TypedResults.Problem(
                title: "Session id invalid",
                detail: sessionProblem,
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (RespondAsyncPreference.IsRequested(httpContext))
        {
            // The queued decision is the service's: the same one a host's own code calls. What is HTTP's stays here: the
            // gates above, the 202 and its Location, the Idempotency-Key filter. The attribution is read once, through the
            // reader that survives a throwing identity pipeline, so the queued row and the job payload carry the same values.
            var (userId, labels) = ReadAttribution(attributionContext, httpContext);

            try
            {
                var queued = await httpContext.RequestServices.GetRequiredService<IWorkflowRunQueue>()
                    .EnqueueRunAsync(
                        new WorkflowEnqueueRunRequest
                        {
                            WorkflowName = name,
                            Message = request?.Message,
                            SessionId = request?.SessionId,
                            Parameters = request?.Parameters,
                            UserId = userId,
                            Labels = labels,
                        },
                        cancellationToken)
                    .ConfigureAwait(false);

                return Accepted(queued.RunId, queued.JobId, prefix, httpContext);
            }
            catch (TraconWorkflowQueueException refusal)
            {
                return refusal.ToProblem();
            }
        }

        var runId = TraconId.NewId();

        return new WorkflowEventStream(
            runner.RunStreamingAsync(
                new WorkflowRunRequest
                {
                    WorkflowName = name,
                    Message = request?.Message,
                    SessionId = request?.SessionId,
                    RunId = runId,
                    Parameters = request?.Parameters,
                },
                cancellationToken),
            runId);
    }

    private static async Task<Results<Ok<IReadOnlyList<WorkflowCheckpointSummary>>, ProblemHttpResult>>
        ListCheckpointsAsync(
            Guid runId,
            [FromServices] IWorkflowCheckpointStore checkpoints,
            [FromServices] IRunStore runs,
            [FromServices] ITenantContext tenants,
            [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
            [FromServices] IRunAttributionContext? attributionContext,
            HttpContext httpContext,
            CancellationToken cancellationToken)
    {
        var record = await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        // If the tenant does not match, "not found" is returned; the
        // existence of another tenant's run is not leaked.
        if (record is null || !string.Equals(record.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return RunNotFound(runId);
        }

        // A checkpoint is a point of the run's own execution, so reading the list is
        // reading the run.
        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler, tenants, runId, record.AgentName, record.SessionId,
                    attributionContext, RunAccess.Read, RunNotFound(runId), httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        var list = await checkpoints
            .ListByRunAsync(tenants.TenantId, runId, cancellationToken)
            .ConfigureAwait(false);

        return TypedResults.Ok<IReadOnlyList<WorkflowCheckpointSummary>>(
            [.. list.Select(WorkflowCheckpointSummary.From)]);
    }

    private static async Task<IResult> ResumeAsync(
        Guid runId,
        HttpContext httpContext,
        IWorkflowRunner? runner,
        IRunStore runs,
        ITenantContext tenants,
        IRunAuthorizationHandler? runAuthorizationHandler,
        IRunAttributionContext? attributionContext,
        ITraconDrainState drainState,
        string prefix,
        CancellationToken cancellationToken)
    {
        // 🚨 Checked BEFORE anything else, like the agent run endpoint: a
        // request refused here opens no 'runs' row and queues no job.
        if (DrainGate.Check(drainState) is { } drainProblem)
        {
            return drainProblem;
        }

        if (runner is null)
        {
            return NotRegistered();
        }

        var (request, bindError) = await RequestBodyBinding
            .ReadOptionalAsync<WorkflowResumeHttpRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        // Attribution is checked BEFORE the run starts, the same order
        // as the agent run endpoint (attribution → authorization → quota):
        // an oversized label set is refused, never trimmed.
        if (RunAttributionGate.Check(attributionContext) is { } attributionProblem)
        {
            return attributionProblem;
        }

        // 🚨 Resume opens a NEW run row from somebody's checkpoint, so it is a
        // run-STARTING surface and its denial is a 403 like every other one.
        // The request carries the SOURCE run's id, the same shape replay uses.
        if (await AuthorizeWorkflowRunAsync(
                runId, runs, tenants, runAuthorizationHandler, attributionContext,
                RunAccess.Start, NotAuthorized(), httpContext, cancellationToken)
            .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        // The source run, its chain and its checkpoint are checked before the 202 and before the stream opens, by the same
        // checks the queue runs. The streamed path used to answer 200 with an SSE error frame, and a checkpoint id that does
        // not exist opened a Failed run row. No quota gate: a resume is not a new run for quota
        if (RespondAsyncPreference.IsRequested(httpContext))
        {
            try
            {
                var queued = await httpContext.RequestServices.GetRequiredService<IWorkflowRunQueue>()
                    .EnqueueResumeAsync(
                        new WorkflowEnqueueResumeRequest
                        {
                            RunId = runId,
                            CheckpointId = request?.CheckpointId,
                            DefinitionVersion = request?.DefinitionVersion,
                        },
                        cancellationToken)
                    .ConfigureAwait(false);

                return Accepted(queued.RunId, queued.JobId, prefix, httpContext);
            }
            catch (TraconWorkflowQueueException refusal)
            {
                return refusal.ToProblem();
            }
        }

        try
        {
            await httpContext.RequestServices.GetRequiredService<WorkflowContinuationChecks>()
                .CheckResumeAsync(runId, request?.CheckpointId, request?.DefinitionVersion, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TraconWorkflowQueueException refusal)
        {
            return refusal.ToProblem();
        }

        var newRunId = TraconId.NewId();

        return new WorkflowEventStream(
            runner.ResumeStreamingAsync(
                new WorkflowResumeRequest
                {
                    RunId = runId,
                    CheckpointId = request?.CheckpointId,
                    NewRunId = newRunId,
                    DefinitionVersion = request?.DefinitionVersion,
                },
                cancellationToken),
            newRunId);
    }

    private static async Task<Results<Ok<IReadOnlyList<WorkflowPendingRequest>>, ProblemHttpResult>>
        ListInboxAsync(
            [FromServices] IWorkflowRunner? runner,
            [FromServices] ITenantContext tenants,
            [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
            [FromServices] IRunAttributionContext? attributionContext,
            HttpContext httpContext,
            CancellationToken cancellationToken,
            [FromQuery] string? state = null,
            [FromQuery] string? workflowName = null,
            [FromQuery] int? skip = null,
            [FromQuery] int? take = null)
    {
        if (runner is null)
        {
            return NotRegistered();
        }

        // 🚨 A denied list is REJECTED (403), never silently filtered: there is no single run
        // identity to hide, and filtering rows out server-side would break the skip/take paging
        // contract - the same rule the run list and the approval list follow.
        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler,
                    tenants,
                    runId: null,
                    agentName: null,
                    sessionId: null,
                    attributionContext,
                    RunAccess.Read,
                    NotAuthorized(),
                    httpContext,
                    cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        // Read as text so 'pending', 'answered' and 'all' are accepted in any letter case: the model
        // binder of an enum is case-sensitive, and the other list filters of this API are names too.
        // Only a name is a state: Enum.TryParse would also take '1' and 'pending,answered'.
        var requestedState = WorkflowRequestState.Pending;

        if (!string.IsNullOrWhiteSpace(state) && !TryParseRequestState(state, out requestedState))
        {
            return TypedResults.Problem(
                title: "Unknown state",
                detail: $"'{state}' is not a state of a workflow request. Use 'pending', 'answered' or 'all'.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var requests = await runner.ListRequestsAsync(
            new WorkflowRequestQuery
            {
                State = requestedState,
                WorkflowName = string.IsNullOrWhiteSpace(workflowName) ? null : workflowName,
                Skip = Math.Max(skip ?? 0, 0),
                Take = Math.Clamp(take ?? 50, 1, WorkflowRequestQuery.MaxTake),
            },
            cancellationToken).ConfigureAwait(false);

        return TypedResults.Ok(requests);
    }

    private static bool TryParseRequestState(string value, out WorkflowRequestState state)
    {
        foreach (var name in Enum.GetNames<WorkflowRequestState>())
        {
            if (string.Equals(name, value, StringComparison.OrdinalIgnoreCase))
            {
                state = Enum.Parse<WorkflowRequestState>(name);

                return true;
            }
        }

        state = default;

        return false;
    }

    private static async Task<Results<Ok<IReadOnlyList<WorkflowPendingRequest>>, ProblemHttpResult>>
        ListRequestsAsync(
            Guid runId,
            [FromServices] IWorkflowRunner? runner,
            [FromServices] IRunStore runs,
            [FromServices] ITenantContext tenants,
            [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
            [FromServices] IRunAttributionContext? attributionContext,
            HttpContext httpContext,
            CancellationToken cancellationToken)
    {
        if (runner is null)
        {
            return NotRegistered();
        }

        if (await AuthorizeWorkflowRunAsync(
                runId, runs, tenants, runAuthorizationHandler, attributionContext,
                RunAccess.Read, RunNotFound(runId), httpContext, cancellationToken)
            .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        try
        {
            var requests = await runner.ListPendingRequestsAsync(runId, cancellationToken).ConfigureAwait(false);

            return TypedResults.Ok(requests);
        }
        catch (TraconException exception)
        {
            // A tenant mismatch also falls into this catch and is answered
            // as "not found"; the existence of another tenant's run is not
            // leaked.
            return TypedResults.Problem(
                title: "Run not found",
                detail: exception.Message,
                statusCode: StatusCodes.Status404NotFound);
        }
    }

    private static async Task<IResult> RespondAsync(
        Guid runId,
        HttpContext httpContext,
        IWorkflowRunner? runner,
        IRunStore runs,
        ITenantContext tenants,
        IRunAuthorizationHandler? runAuthorizationHandler,
        IRunAttributionContext? attributionContext,
        ITraconDrainState drainState,
        string prefix,
        TimeSpan runEventPollInterval,
        CancellationToken cancellationToken)
    {
        // 🚨 Checked BEFORE anything else, like the agent run endpoint: a
        // request refused here opens no 'runs' row and queues no job.
        if (DrainGate.Check(drainState) is { } drainProblem)
        {
            return drainProblem;
        }

        if (runner is null)
        {
            return NotRegistered();
        }

        var (request, bindError) = await RequestBodyBinding
            .ReadOptionalAsync<WorkflowRespondHttpRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        if (request is null || string.IsNullOrWhiteSpace(request.RequestId))
        {
            return TypedResults.Problem(
                title: "Response invalid",
                detail: "'requestId' is required.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        // Attribution is checked BEFORE the run starts, the same order
        // as the agent run endpoint (attribution → authorization → quota):
        // an oversized label set is refused, never trimmed.
        if (RunAttributionGate.Check(attributionContext) is { } attributionProblem)
        {
            return attributionProblem;
        }

        // Answering a human-in-the-loop request continues the workflow on a NEW
        // run row, so this is a run-starting surface too.
        if (await AuthorizeWorkflowRunAsync(
                runId, runs, tenants, runAuthorizationHandler, attributionContext,
                RunAccess.Start, NotAuthorized(), httpContext, cancellationToken)
            .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        // Read ONCE, here, through the reader that survives a throwing identity pipeline: the
        // run row the gate opens, the job payload and the record all carry these values. A getter
        // read after the claim threw there and left a claim with no run behind it (audit 🔴1).
        var (userId, labels) = ReadAttribution(attributionContext, httpContext);

        // A queued answer is the service's whole decision, the one a host's own code calls. A streamed one runs the same
        // checks and the same claim (the gate) and then opens the stream. Every check - the answer's shape, the run, its
        // status, the version, the pending request, the tool approval, the queue - comes first, so a refusal is a status
        // code and no run row is opened for it.
        if (RespondAsyncPreference.IsRequested(httpContext))
        {
            try
            {
                var queued = await httpContext.RequestServices.GetRequiredService<IWorkflowRunQueue>()
                    .EnqueueRespondAsync(
                        new WorkflowEnqueueRespondRequest
                        {
                            RunId = runId,
                            RequestId = request.RequestId,
                            Approved = request.Approved,
                            Text = request.Text,
                            Data = request.Data,
                            Remember = request.Remember,
                            CheckpointId = request.CheckpointId,
                            DefinitionVersion = request.DefinitionVersion,
                        },
                        cancellationToken)
                    .ConfigureAwait(false);

                // The job of a queued answer carries the run's id, so the 202 its first answer got is rebuilt from the
                // run id alone.
                return Accepted(queued.RunId, queued.JobId, prefix, httpContext);
            }
            catch (TraconWorkflowQueueException refusal)
            {
                return refusal.ToProblem();
            }
        }

        WorkflowAnswerDecision decision;

        try
        {
            decision = await httpContext.RequestServices.GetRequiredService<WorkflowResponseGate>()
                .DecideAsync(
                    new WorkflowAnswerInput
                    {
                        RunId = runId,
                        RequestId = request.RequestId,
                        Approved = request.Approved,
                        Text = request.Text,

                        // The raw JSON text is carried: the response type is resolved by
                        // the workflow engine, according to the type the port reports.
                        Json = request.Data?.GetRawText(),
                        Remember = request.Remember,
                        CheckpointId = request.CheckpointId,
                        DefinitionVersion = request.DefinitionVersion,
                        NewRunId = TraconId.NewId(),
                        UserId = userId,
                        Labels = labels,
                    },
                    queued: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TraconWorkflowQueueException refusal)
        {
            return refusal.ToProblem();
        }

        // A repeat of the same answer follows the run the first one started.
        if (decision.Follows)
        {
            return new WorkflowFollowStream(
                decision.FollowRunId,
                decision.RunId,
                tenants.TenantId,
                runs,
                httpContext.RequestServices.GetRequiredService<IJobStore>(),
                runEventPollInterval);
        }

        // The engine upserts the row the gate opened when it starts; WorkflowEventStream closes it
        // if the engine never does (it failed before its first event, or the caller went away).
        return new WorkflowEventStream(
            runner.RespondStreamingAsync(decision.Request, cancellationToken),
            decision.RunId,
            preOpened: httpContext.RequestServices.GetRequiredService<RunClosure>(),
            tenants.TenantId);
    }

    /// <summary>
    /// Reads the caller's attribution once, through <c>RunAttributionReader</c>: a throwing or
    /// invalid value is logged and the run is recorded with no attribution, never failed for it.
    /// </summary>
    /// <param name="attributionContext">The attribution context, or <see langword="null"/>.</param>
    /// <param name="httpContext">The request's context, for its logger.</param>
    /// <returns>The user and the frozen labels, or <c>(null, null)</c>.</returns>
    private static (string? UserId, IReadOnlyDictionary<string, string>? Labels) ReadAttribution(
        IRunAttributionContext? attributionContext,
        HttpContext httpContext)
        => RunAttributionReader.Read(
            attributionContext,
            (message, exception) => httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Tracon.WorkflowEndpoints")
                .LogWarning(exception, "{Message} The workflow run is recorded with no user and no labels.", message));

    /// <summary>Lists the answers given to a run's requests.</summary>
    /// <param name="runId">The source run.</param>
    /// <param name="runs">The run store.</param>
    /// <param name="responses">The answer records.</param>
    /// <param name="tenants">The tenant context.</param>
    /// <param name="runAuthorizationHandler">The optional run authorization gate.</param>
    /// <param name="attributionContext">The caller's attribution.</param>
    /// <param name="httpContext">The request's context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The records; <c>404</c> for a run this tenant does not have or may not read.</returns>
    private static async Task<Results<Ok<IReadOnlyList<WorkflowResponseRecord>>, ProblemHttpResult>> ListResponsesAsync(
        Guid runId,
        [FromServices] IRunStore runs,
        [FromServices] IWorkflowResponseStore responses,
        [FromServices] ITenantContext tenants,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        // Another tenant's run and a missing one answer alike: the existence is not leaked.
        if (await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false) is not { } source ||
            !string.Equals(source.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return RunNotFound(runId);
        }

        // The same gate and the same answer as the request list: read access, and a denial is
        // the 404 of a run that does not exist.
        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler, tenants, runId, source.AgentName, source.SessionId,
                    attributionContext, RunAccess.Read, RunNotFound(runId), httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        return TypedResults.Ok(await responses.ListBySourceRunAsync(runId, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Releases an answer whose work is over, so its request takes a new answer.</summary>
    /// <param name="runId">The source run.</param>
    /// <param name="responseRunId">The run of the answer to release.</param>
    /// <param name="runs">The run store.</param>
    /// <param name="tenants">The tenant context.</param>
    /// <param name="runAuthorizationHandler">The optional run authorization gate.</param>
    /// <param name="attributionContext">The caller's attribution.</param>
    /// <param name="httpContext">The request's context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The released record.</returns>
    private static async Task<IResult> AbandonResponseAsync(
        Guid runId,
        Guid responseRunId,
        [FromServices] IRunStore runs,
        [FromServices] ITenantContext tenants,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var (request, bindError) = await RequestBodyBinding
            .ReadOptionalAsync<WorkflowResponseAbandonHttpRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var reason = string.IsNullOrWhiteSpace(request?.Reason) ? null : request.Reason.Trim();

        if (reason is { Length: > WorkflowResponseRelease.MaxReasonLength })
        {
            return TypedResults.Problem(
                title: "Reason too long",
                detail: $"'reason' is at most {WorkflowResponseRelease.MaxReasonLength} characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        // Another tenant's run, a missing one and a denial answer alike: the existence is not leaked.
        if (await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false) is not { } source ||
            !string.Equals(source.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return RunNotFound(runId);
        }

        // A release starts no run: it voids an answer the waiting run holds, so the access asked for is the one that ends
        // work on a run. The answer that follows asks for RunAccess.Start of its own.
        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler, tenants, runId, source.AgentName, source.SessionId,
                    attributionContext, RunAccess.Cancel, RunNotFound(runId), httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        try
        {
            return TypedResults.Ok(await httpContext.RequestServices.GetRequiredService<WorkflowResponseRelease>()
                .ReleaseAsync(source, responseRunId, reason, cancellationToken)
                .ConfigureAwait(false));
        }
        catch (TraconWorkflowQueueException refusal)
        {
            return refusal.ToProblem();
        }
    }
}
