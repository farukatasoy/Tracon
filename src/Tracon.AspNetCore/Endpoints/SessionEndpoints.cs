using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Session listing, reading, and deletion endpoints.
/// </summary>
internal static partial class SessionEndpoints
{
    /// <summary>Maps the session endpoints.</summary>
    /// <param name="builder">The endpoint group.</param>
    /// <param name="roles">The resolved role policies.</param>
    public static void Map(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapGet("/api/sessions", async Task<Results<Ok<IReadOnlyList<SessionRecord>>, ProblemHttpResult>> (
                HttpContext httpContext,
                AgentSessionManager sessions,
                ITenantContext tenants,
                [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
                [FromServices] IRunAttributionContext? attributionContext,
                [FromServices] IOptionsMonitor<TraconSessionOwnershipOptions>? ownershipOptions,
                string? agentName,
                int? skip,
                int? take,
                CancellationToken cancellationToken) =>
            {
                // 🚨 A handler that DENIES the list still rejects it outright
                // (403) rather than quietly returning fewer rows: the handler
                // answered a yes/no question and silently downgrading a "no"
                // to a short list would hide the refusal from the caller.
                if (await RunAuthorizationGate
                        .CheckSessionAsync(runAuthorizationHandler, tenants, sessionId: null, attributionContext, SessionAccess.List, httpContext, cancellationToken)
                        .ConfigureAwait(false) is { } authorizationProblem)
                {
                    return authorizationProblem;
                }

                // 🚨 Ownership narrowing is a DIFFERENT thing and it DOES
                // filter. Until then Tracon knew of no owner
                // narrower than the tenant, so the only honest answer to "show
                // this user their own sessions" was to reject the whole list;
                // filtering after the fact would also have broken the
                // skip/take contract by cutting rows out of an already-built
                // page. Neither objection survives now: the owner lives in the
                // row, the filter is a WHERE clause, and paging runs over the
                // already-narrowed set. Off by default, in which case this
                // resolves to null and nothing about the query changes.
                var ownerFilter = await SessionOwnershipGate
                    .ResolveListOwnerFilterAsync(ownershipOptions, attributionContext, httpContext, cancellationToken)
                    .ConfigureAwait(false);

                var records = await sessions.QuerySessionsAsync(
                    new SessionQuery
                    {
                        AgentName = agentName,
                        OwnerId = ownerFilter,
                        Skip = Math.Max(skip ?? 0, 0),
                        Take = Math.Clamp(take ?? 50, 1, 200),
                    },
                    cancellationToken).ConfigureAwait(false);

                return TypedResults.Ok(records);
            })
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconListSessions")
            .WithTags("Tracon", "Sessions")
            .WithSummary("Lists sessions from most recently updated to oldest.")
            .WithDescription(
                "Paging is offset based: 'skip' defaults to 0 and 'take' to 50, and 'take' is " +
                "clamped to the 1..200 range rather than rejected, so an out-of-range value never " +
                "fails the request. 'agentName' narrows the list to one agent. Because the order " +
                "is by last update, a session that changes while a client pages can move between " +
                "pages; use the session id, not the position, as the identity. If a registered " +
                "IRunAuthorizationHandler denies the caller, the response is 403 — a denied list is " +
                "REJECTED, never quietly shortened. When session ownership is turned on, the list is " +
                "additionally narrowed to the calling user's own sessions before paging is applied, " +
                "unless the caller satisfies the configured management policy (on another tenant, " +
                "evaluated in the caller's own tenant); sessions written " +
                "before ownership was turned on carry no owner and appear only in that management " +
                "listing.")
            .ProducesProblem(StatusCodes.Status403Forbidden);

        builder.MapGet("/api/sessions/{sessionId}", GetSessionAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconGetSession")
            .WithTags("Tracon", "Sessions")
            .WithSummary("Returns a session's metadata and chat history.")
            .WithDescription(
                "'messages' is the readable chat history, read through the registered chat history " +
                "provider with in-memory storage and with a SQL provider alike. It is null only when " +
                "the history could not be read: the agent no longer exists or can no longer restore " +
                "the stored state. 'state' always carries the raw session state. Messages come " +
                "back in sequence order, so the index of a message is the sequence number the " +
                "branch endpoint expects. If a registered IRunAuthorizationHandler denies the " +
                "caller, the response is 404 — identical to a session that does not exist, so a " +
                "denial never confirms the session's existence. With session ownership turned on, " +
                "another user's session answers the same 404.")
            .ProducesProblem(StatusCodes.Status404NotFound);

        builder.MapDelete("/api/sessions/{sessionId}", DeleteSessionAsync)
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .WithName("TraconDeleteSession")
            .WithTags("Tracon", "Sessions")
            .WithSummary("Deletes a session.")
            .WithDescription(
                "Attachments linked to the session are deleted with it, and this call is the only " +
                "way they are cleaned up: an attachment may be uploaded before any session exists, " +
                "so the link is deliberately not a database foreign key. The attachments are " +
                "removed only after the session itself is found, so a 404 leaves no side effect. " +
                "On SQL storage the session's chat history (its conversation and items) is deleted " +
                "with it, before the session record. " +
                "Runs recorded under the session are kept — run history does not depend on the " +
                "session still existing. If a registered IRunAuthorizationHandler denies the " +
                "caller, the response is also 404, identical to a session that does not exist; with " +
                "session ownership turned on, another user's session answers that same 404 and is " +
                "left untouched. An id no session record carries may be a workflow's session: the " +
                "root workflow runs of this tenant that carry it anchor what the workflow's agent steps " +
                "kept under it (conversation memory, session workspace files, attachments). Deleting it " +
                "deletes those and keeps the runs, which go on anchoring the id, so a repeat call " +
                "answers 204 again. While any of those runs is still Running, Queued, AwaitingInput or " +
                "AwaitingApproval the answer is 409, naming them in 'activeRunIds', and nothing is " +
                "deleted. A workflow run that was answered stays AwaitingInput (it can be answered " +
                "again), so it counts too: cancel it with POST /api/runs/{runId}/cancel. With session ownership " +
                "turned on, every one of those runs must belong to the caller, or the answer is the " +
                "same 404; a run with no user is refused only when unowned sessions are refused, and a " +
                "caller who satisfies the management policy is exempt from that refusal.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        builder.MapPost("/api/sessions/{sessionId}/branch", BranchSessionAsync)
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .WithName("TraconBranchSession")
            .WithTags("Tracon", "Sessions")
            .WithSummary("Branches a conversation from a specific point and opens a new session.")
            .Accepts<SessionBranchRequest>("application/json")
            .WithDescription(
                "Items up to and including 'upToSequence' are COPIED into a NEW conversation; " +
                "the pointer is only provenance information. Writing to the branch does not " +
                "change the parent conversation. Branching only works while a persistent SQL " +
                "provider is enabled; in an in-memory setup, chat history lives in an opaque " +
                "blob of session state and this returns 501. If a registered " +
                "IRunAuthorizationHandler denies the caller, the response is 404, identical to a " +
                "session that does not exist; with session ownership turned on, another user's " +
                "session answers that same 404. The new session inherits the SOURCE session's " +
                "owner, not the caller's — a branch is a copy, not a handover. Only the conversation is " +
                "copied. The new session starts with an empty workspace, and the source keeps its files. " +
                "Attachments are not copied either: a copied message refers to the attachment of the " +
                "source session, so deleting the source deletes the attachment and the branch can no " +
                "longer download it.")
            .Produces<SessionBranchResult>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        MapWorkspace(builder, roles);
    }

    /// <summary>
    /// The one "session not found" response every endpoint here returns.
    /// </summary>
    /// <remarks>
    /// A single factory on purpose. Three endpoints answer this for two
    /// different reasons — the session genuinely does not exist, or the caller
    /// may not reach it — and the two have to be indistinguishable byte for
    /// byte. Two hand-written copies of the same strings drift; one factory
    /// cannot. <c>RunAuthorizationGate</c> writes the identical pair for its
    /// own denials.
    /// </remarks>
    /// <param name="sessionId">The session the caller asked for.</param>
    /// <returns>The 404 problem response.</returns>
    private static ProblemHttpResult SessionNotFound(string sessionId)
        => TypedResults.Problem(
            title: "Session not found",
            detail: $"There is no session with id '{sessionId}'.",
            statusCode: StatusCodes.Status404NotFound);

    /// <summary>
    /// Branches a session's conversation and opens a new session that carries the branch.
    /// </summary>
    /// <remarks>
    /// The endpoint operates on the session, not the conversation: the conversation id
    /// lives in the session state, and the only way to use the branched conversation is
    /// through a new session that carries that id.
    /// </remarks>
    private static async Task<Results<Created<SessionBranchResult>, ProblemHttpResult>> BranchSessionAsync(
        string sessionId,
        HttpContext httpContext,
        ConversationBranchService branches,
        ISessionStore store,
        IAuditLog auditLog,
        IAuditActorResolver actorResolver,
        ITenantContext tenants,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        [FromServices] IOptionsMonitor<TraconSessionOwnershipOptions>? ownershipOptions,
        ILoggerFactory loggerFactory,
        [FromServices] TraconMetrics metrics,
        CancellationToken cancellationToken)
    {
        // The route value keeps an encoded slash encoded: everything below, the access checks first, acts on the id the caller sent.
        sessionId = SentRouteValue.Of(httpContext, sessionId, segmentsAfter: 1);

        var (bound, bindError) = await RequestBodyBinding
            .ReadAsync<SessionBranchRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        // The id the branch is opened under is the client's choice, like the session id of a run: it goes into the
        // same column, so it has the same limits (the narrowest column, and no edge whitespace that SQL Server ignores).
        if (bound!.NewSessionId is { } newSessionId)
        {
            if (newSessionId.Length > SessionIdLimits.MaxLength)
            {
                return TypedResults.Problem(
                    title: "Session id too long",
                    detail: $"'newSessionId' cannot exceed {SessionIdLimits.MaxLength} characters.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (SessionIdLimits.HasEdgeWhitespace(newSessionId))
            {
                return TypedResults.Problem(
                    title: "Session id has surrounding whitespace",
                    detail: "'newSessionId' cannot start or end with whitespace.",
                    statusCode: StatusCodes.Status400BadRequest);
            }
        }

        // 🚨 Checked BEFORE branching: a denial produces the SAME 404 title
        // and detail ConversationBranchService's own SessionNotFound outcome
        // does a few lines below, so a caller cannot tell "denied" from
        // "does not exist".
        if (await RunAuthorizationGate
                .CheckSessionAsync(runAuthorizationHandler, tenants, sessionId, attributionContext, SessionAccess.Branch, httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        // Same 404 as above, for the same reason. The branch that DOES get
        // made keeps the SOURCE session's owner rather than the caller's:
        // branching is a copy, not a handover, and the caller only got here by
        // already being that owner.
        if (await SessionOwnershipGate
                .DeniesAsync(ownershipOptions, attributionContext, store, sessionId, httpContext, cancellationToken)
                .ConfigureAwait(false))
        {
            return SessionNotFound(sessionId);
        }

        var request = bound!;

        SessionBranchOutcome outcome;

        try
        {
            outcome = await branches.BranchAsync(sessionId, request, cancellationToken).ConfigureAwait(false);
        }
        catch (TraconException ex)
        {
            // Restoring the session resolves its agent, and a refused compile (a tenant provider binding whose key has
            // no value, a provider the egress policy no longer allows) is the same 400 a run of that agent gets.
            return TypedResults.Problem(
                title: "Agent compilation failed",
                detail: ex.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (outcome.Status != SessionBranchStatus.Branched)
        {
            return outcome.Status switch
            {
                SessionBranchStatus.NotSupported => TypedResults.Problem(
                    title: "Branching not supported",
                    detail: outcome.Detail,
                    statusCode: StatusCodes.Status501NotImplemented),
                SessionBranchStatus.SessionNotFound or SessionBranchStatus.AgentNotFound => TypedResults.Problem(
                    title: "Session not found",
                    detail: outcome.Detail,
                    statusCode: StatusCodes.Status404NotFound),
                SessionBranchStatus.SessionExists => TypedResults.Problem(
                    title: "Session id in use",
                    detail: outcome.Detail,
                    statusCode: StatusCodes.Status409Conflict),
                _ => TypedResults.Problem(
                    title: "Could not branch",
                    detail: outcome.Detail,
                    statusCode: StatusCodes.Status400BadRequest),
            };
        }

        var result = outcome.Result!;

        await AuditRecorder.WriteAsync(
            auditLog,
            actorResolver,
            loggerFactory.CreateLogger("Tracon.SessionEndpoints"),
            metrics,
            tenants.TenantId,
            action: "session.branch",
            entity: $"session:{result.SessionId}",
            before: null,
            after: AuditPayload.Write(writer =>
            {
                writer.WriteString("parentSessionId", result.ParentSessionId);
                writer.WriteNumber("branchFromSequence", result.BranchFromSequence);
                writer.WriteNumber("copiedItemCount", result.CopiedItemCount);
            }),
            cancellationToken).ConfigureAwait(false);

        return TypedResults.Created($"/api/sessions/{Uri.EscapeDataString(result.SessionId)}", result);
    }

    private static async Task<Results<Ok<SessionDetailResponse>, ProblemHttpResult>> GetSessionAsync(
        string sessionId,
        HttpContext httpContext,
        ISessionStore store,
        IAgentCatalog catalog,
        ChatHistoryProvider chatHistory,
        ITenantContext tenants,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        [FromServices] IOptionsMonitor<TraconSessionOwnershipOptions>? ownershipOptions,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        // The route value keeps an encoded slash encoded: everything below, the access checks first, acts on the id the caller sent.
        sessionId = SentRouteValue.Of(httpContext, sessionId);

        if (await RunAuthorizationGate
                .CheckSessionAsync(runAuthorizationHandler, tenants, sessionId, attributionContext, SessionAccess.Read, httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        // 🚨 The SAME body a missing session gets, written a few lines below
        // from the same two strings: a denial that read differently would
        // confirm the session exists through a side channel.
        var (denied, record) = await SessionOwnershipGate
            .TryLoadAsync(ownershipOptions, attributionContext, store, sessionId, httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (denied || record is null)
        {
            return SessionNotFound(sessionId);
        }

        var read = await ChatHistoryReader
            .ReadWithSessionAsync(record, catalog, chatHistory, loggerFactory, cancellationToken)
            .ConfigureAwait(false);

        // The request a run applied before its caller left is in the history without its answer; the session knows it was answered.
        var pending = read is var (history, session) ? PendingInterruptReader.From(history, session) : null;

        return TypedResults.Ok(new SessionDetailResponse
        {
            Id = record.Id,
            AgentName = record.AgentName,
            TenantId = record.TenantId,
            CreatedAt = record.CreatedAt,
            UpdatedAt = record.UpdatedAt,
            Messages = read is null
                ? null
                : JsonSerializer.SerializeToElement(read.Value.History, AIJsonUtilities.DefaultOptions),
            PendingRequestIds = pending is null
                ? null
                : [.. pending.ApprovalRequestIds.Concat(pending.InputRequestIds).Order(StringComparer.Ordinal)],
            State = record.State,
        });
    }

    /// <summary>
    /// Deletes a session and all attachments linked to it.
    /// </summary>
    /// <remarks>
    /// The gates are asked here; the deletion itself is <see cref="SessionDeletion"/>, the path
    /// <c>DELETE /v1/conversations/{id}</c> and the Microsoft Agent Framework session store bridge
    /// share. It deletes the attachments BEFORE the record and only for a session that exists: this
    /// call is the ONLY way to clean up attachments in both the persistent (PostgreSQL) and in-memory
    /// stores — <c>attachments.session_id</c> is DELIBERATELY not a foreign key (see the migration
    /// 0006 comment: an attachment can be uploaded before a session is ever opened).
    /// </remarks>
    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteSessionAsync(
        string sessionId,
        HttpContext httpContext,
        SessionDeletion deletion,
        ISessionStore store,
        IRunStore runs,
        ITenantContext tenantContext,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        [FromServices] IOptionsMonitor<TraconSessionOwnershipOptions>? ownershipOptions,
        CancellationToken cancellationToken)
    {
        // The route value keeps an encoded slash encoded: everything below, the access checks first, acts on the id the caller sent.
        sessionId = SentRouteValue.Of(httpContext, sessionId);

        if (await RunAuthorizationGate
                .CheckSessionAsync(runAuthorizationHandler, tenantContext, sessionId, attributionContext, SessionAccess.Delete, httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        // Load once for both the workflow-session fallback and the ownership gate.
        var (denied, record) = await SessionOwnershipGate
            .TryLoadAsync(ownershipOptions, attributionContext, store, sessionId, httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (denied)
        {
            return SessionNotFound(sessionId);
        }

        // An id no record carries may be a workflow's session, anchored by the root workflow runs that carry it.
        if (record is null)
        {
            var workflowRuns = await WorkflowSessionRuns
                .ReadAsync(runs, tenantContext.TenantId, sessionId, cancellationToken)
                .ConfigureAwait(false);

            if (workflowRuns.Count > 0)
            {
                return await DeleteWorkflowSessionAsync(
                        sessionId, workflowRuns, httpContext, deletion, attributionContext, ownershipOptions, cancellationToken)
                    .ConfigureAwait(false);
            }

            return SessionNotFound(sessionId);
        }

        if (!await deletion.DeleteAsync(sessionId, cancellationToken).ConfigureAwait(false))
        {
            return SessionNotFound(sessionId);
        }

        return TypedResults.NoContent();
    }

    /// <summary>Deletes what a workflow's steps kept under its session, once the gates pass.</summary>
    /// <remarks>
    /// <para>
    /// Ownership is asked first, so another user's workflow session answers the same <c>404</c> whether or not its runs are
    /// still going: a <c>409</c> would tell that user the session exists.
    /// </para>
    /// <para>
    /// A run still going is read from its status, never from its completion time: a run that waits for input already has
    /// one. A run that is still going writes memory and files again after the delete, so nothing is deleted until none is.
    /// </para>
    /// </remarks>
    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteWorkflowSessionAsync(
        string sessionId,
        IReadOnlyList<RunRecord> workflowRuns,
        HttpContext httpContext,
        SessionDeletion deletion,
        IRunAttributionContext? attributionContext,
        IOptionsMonitor<TraconSessionOwnershipOptions>? ownershipOptions,
        CancellationToken cancellationToken)
    {
        if (await SessionOwnershipGate
                .DeniesWorkflowSessionAsync(ownershipOptions, attributionContext, workflowRuns, httpContext)
                .ConfigureAwait(false))
        {
            return SessionNotFound(sessionId);
        }

        var live = workflowRuns
            .Where(static run => WorkflowSessionRuns.IsLive(run.Status))
            .Select(static run => run.Id)
            .Order()
            .ToArray();

        if (live.Length > 0)
        {
            return TypedResults.Problem(
                title: "Workflow session has runs in progress",
                detail: $"{live.Length} workflow run(s) of session '{sessionId}' are still Running, Queued, AwaitingInput " +
                        "or AwaitingApproval, and a run in progress writes the session's memory and files again after a " +
                        "delete. A workflow run that was answered still waits for input, because it can be answered again. " +
                        "Cancel the runs (POST /api/runs/{runId}/cancel) or wait for them to end, then delete.",
                statusCode: StatusCodes.Status409Conflict,
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["activeRunIds"] = live });
        }

        await deletion.DeleteWorkflowSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);

        return TypedResults.NoContent();
    }
}
