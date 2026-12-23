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

/// <summary>
/// Workflow catalog, definition management, execution, and checkpoint endpoints.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="IWorkflowRunner"/> and <c>IWorkflowCheckpointStore</c>
/// parameters are <strong>explicitly</strong> marked with <c>[FromServices]</c>.
/// Minimal API, seeing a type that may not be registered, falls back to body
/// inference, and this mistake on a single endpoint breaks <em>all</em>
/// endpoints - (112 of 119 tests failed at once, and the
/// error message was disconnected from the cause).
/// </para>
/// <para>
/// If the execution engine is not registered, the run endpoints return
/// <c>501</c>; definition management continues to work. The same pattern was
/// established for the MCP refresh endpoint.
/// </para>
/// </remarks>
internal static partial class WorkflowEndpoints
{
    private static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);

    /// <summary>Maps the workflow endpoints.</summary>
    /// <param name="builder">The endpoint group.</param>
    /// <param name="roles">The resolved role policies.</param>
    /// <param name="prefix">The path prefix a queued run's <c>Location</c> starts with.</param>
    /// <param name="idempotencyFilter">
    /// The <c>Idempotency-Key</c> filter of the three run-starting endpoints. It accepts a
    /// key only together with <c>Prefer: respond-async</c>: their synchronous answer is a
    /// stream, which cannot be stored and replayed.
    /// </param>
    /// <param name="runEventPollInterval">
    /// How often a repeated answer that follows a run reads that run's new events from the store.
    /// </param>
    public static void Map(
        IEndpointRouteBuilder builder,
        TraconRolePolicies roles,
        string prefix,
        IdempotencyFilter idempotencyFilter,
        TimeSpan runEventPollInterval)
    {
        builder.MapGet("/api/workflows", ListAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.WorkflowsRead)
            .WithName("TraconListWorkflows")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Lists workflows defined in code and stored in the database.")
            .WithDescription(
                "What the list contains depends on whether the workflow engine is registered. " +
                "With the engine, both code-defined and stored workflows appear, because only " +
                "the engine can see the ones built in code. Without it, only stored definitions " +
                "are listed — managing definitions does not require the engine, but running them " +
                "does.");

        builder.MapGet("/api/workflows/functions", ListFunctionsAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.WorkflowsRead)
            .WithName("TraconListWorkflowFunctions")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Lists function nodes registered in code.")
            .WithDescription(
                "Function nodes are defined only in code, with AddWorkflowFunction() - " +
                "the same code-only boundary AddTool draws for tools. This endpoint does not offer a write " +
                "path; the console picks from this list when an operator builds a Sequential workflow's " +
                "node list. A function that takes settings carries settingsSchema, a JSON schema of " +
                "the object a node of it may carry in 'settings'; a function that takes none has " +
                "settingsSchema null and its nodes must carry no settings. 'timeout' is the time limit " +
                "the function was registered with, which a node's own 'timeout' replaces; null means " +
                "none. The schema is for display: " +
                "saving the workflow does the checking. An empty list means no function was registered, " +
                "or the workflow engine was never turned on with UseWorkflows() - either way, existing " +
                "agent-only workflows are unaffected.");

        builder.MapGet("/api/workflows/{name}", GetAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.WorkflowsRead)
            .WithName("TraconGetWorkflow")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Returns a single workflow definition.")
            .WithDescription(
                "Only stored definitions are editable and only they are returned here. A " +
                "code-defined workflow is listed and can be run but has no stored definition, so " +
                "it answers 404 with a distinct 'No editable definition' title — different from " +
                "the plain not-found title used for a name that does not exist at all. Read the " +
                "structure of a code-defined workflow from the graph endpoint instead.");

        builder.MapGet("/api/workflows/{name}/graph", GetGraphAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.WorkflowsRead)
            .WithName("TraconGetWorkflowGraph")
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .WithTags("Tracon", "Workflows")
            .WithSummary("Returns the compiled graph of the workflow.")
            .WithDescription(
                "Node IDs are identical to the executor IDs in run events; this is how the UI " +
                "colors nodes live. The response also carries the Mermaid text generated by " +
                "Microsoft Agent Framework.");

        builder.MapPut("/api/workflows/{name}", SaveAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.WorkflowsAdmin)
            .WithName("TraconSaveWorkflow")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Creates or updates a workflow definition.")
            .WithDescription(
                "The definition is validated at save time with the same rules the compiler " +
                "applies, so a shape that could not run is rejected with 400 instead of failing " +
                "on the first run; the problem carries the stable 'code' of the rule and 'messages'. Which fields are required depends on the kind — a manager " +
                "driven workflow needs its manager agent, for example. A function node's " +
                "'settings' must be a JSON object that fits the settings type its function " +
                "declares (see settingsSchema on GET /api/workflows/functions): an unknown field, " +
                "a missing required member and a value of the wrong type are all refused with a " +
                "message that names the node and the member, and so is any settings on an agent " +
                "node or on a function that declares none. Settings are stored in the definition: " +
                "never put a secret in them, name its configuration key instead. A node's " +
                "'timeout' (function or agent node, hh:mm:ss) must be from 1 ms to about 49.7 days, " +
                "30 seconds less on an agent node; it is not checked against the run's timeout. " +
                "An agent node's 'agentVersion' pins the step to that version of the agent; it must be " +
                "1 or more, only an agent node may carry one, and the agent must have that version (an " +
                "agent defined in code keeps no versions): anything else is refused with 400. " +
                "'runTimeout' bounds one run of this workflow: it may only shorten " +
                "Tracon:Workflows:RunTimeout unless the host sets Tracon:Workflows:MaxRunTimeout, " +
                "and a value above that ceiling is refused with 400. A Handoff workflow's 'handoffs' " +
                "say who may hand off to whom: each edge names a 'from' and a 'to' agent from " +
                "'agentNames' and may carry a 'reason' the model reads. An empty list keeps the star " +
                "(the first agent hands off to every other agent and none hands off back); a list " +
                "replaces it, so only the listed edges exist. A pair may appear once, an agent may " +
                "not hand off to itself, the first agent needs an edge out of it, and every agent must " +
                "be reachable from the first one by the edges: anything else is refused with 400. " +
                "Edges that let two agents hand off to one another can loop, so 'maxHandoffs' bounds " +
                "the handoffs of one run (10 when left out): the handoff that would exceed it ends " +
                "the run as failed with the error type 'handoff_limit_exceeded'. A Magentic " +
                "workflow's 'maxStalls' and 'maxResets' bound how long its manager keeps trying: " +
                "rounds without progress before a replan (the framework's 3 when left out), and the " +
                "replans before the task ends as completed with a final message that says it stopped " +
                "at the reset limit (no limit when left out). The call " +
                "replaces the whole definition: omitted fields are cleared, not merged. The name " +
                "comes from the path and is not taken from the body. The name 'functions' is " +
                "reserved (400): GET /api/workflows/functions uses it. Every save appends a " +
                "version rather than overwriting; the previous content stays readable through " +
                "GET /api/workflows/{name}/versions.")
            .Accepts<WorkflowSaveRequest>("application/json");

        builder.MapGet("/api/workflows/{name}/versions", ListVersionsAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.WorkflowsRead)
            .WithName("TraconListWorkflowVersions")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Lists a workflow definition's version history, newest first.")
            .WithDescription(
                "Every entry is a full definition snapshot, not a delta, so a single entry is " +
                "enough to inspect or restore a past state. The workflow must have a current " +
                "stored definition; a deleted name returns 404 even though its versions are kept " +
                "(a version number is never reused). A workflow defined in code also returns 404, " +
                "with a reason that says so: it is not stored by Tracon and has no version history. " +
                "The 'agentVersion' of a run's row is the workflow version it was compiled from.")
            .ProducesProblem(StatusCodes.Status404NotFound);

        builder.MapPost("/api/workflows/{name}/rollback", RollbackAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.WorkflowsAdmin)
            .WithName("TraconRollbackWorkflow")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Writes a workflow definition as a new version with the content of a previous version.")
            .WithDescription(
                "A rollback moves forward, not backward: the old content is appended as a NEW " +
                "version and the history is never rewritten, so the rollback itself stays " +
                "auditable ('workflow.rollback') and can be rolled back in turn. The content is " +
                "checked the way a save is: a version that names a function that is no longer " +
                "registered, or an agent version that no longer exists, is refused with 400 and " +
                "nothing is written. An unknown version number returns 404; a workflow defined " +
                "in code returns 409. A run that is waiting keeps the version it recorded, so a " +
                "rollback does not change what it resumes with.")
            .Accepts<WorkflowRollbackRequest>("application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        builder.MapGet("/api/workflows/{name}/versions/{a:int}/diff/{b:int}", GetVersionDiffAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.WorkflowsRead)
            .WithName("TraconGetWorkflowVersionDiff")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Returns two definition versions as raw JSON; the diff is computed in the UI.")
            .WithDescription(
                "The server does no diffing and takes no position on how a change should be " +
                "displayed; it returns both snapshots verbatim as 'left' and 'right' so the client " +
                "chooses the presentation. The two version numbers may be given in any order. When " +
                "either version is missing the response is 404 and names the one that was not found; " +
                "a workflow defined in code returns 404 saying it has no version history.")
            .ProducesProblem(StatusCodes.Status404NotFound);

        builder.MapDelete("/api/workflows/{name}", DeleteAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.WorkflowsAdmin)
            .WithName("TraconDeleteWorkflow")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Deletes a workflow definition.")
            .WithDescription(
                "Only a stored definition can be deleted; a code-defined workflow is removed by " +
                "changing the application, and asking for one here returns 404. Runs and " +
                "checkpoints already recorded are kept, so past executions stay readable, but a " +
                "checkpoint cannot be resumed once the definition it needs is gone. The version " +
                "history is kept too, so a version number is never given to a second content: " +
                "saving the name again continues the numbering.");

        builder.MapPost("/api/workflows/{name}/run", (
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
                    [FromServices] ITraconDrainState drainState,
                    HttpContext httpContext,
                    CancellationToken cancellationToken)
                => RunAsync(
                    name, runner, quotaEnforcer, runAuthorizationHandler, attributionContext, sessionStore, runStore,
                    sessionOwnershipOptions, traconOptions, tenantContext, drainState, prefix, httpContext, cancellationToken))
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .AddEndpointFilter(idempotencyFilter)
            .WithName("TraconRunWorkflow")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Runs the workflow and streams its events over SSE, or queues it with 'Prefer: respond-async'.")
            .Accepts<WorkflowRunHttpRequest>(true, "application/json")
            .WithDescription(
                "Each frame carries a RunEvent. The first frame reports the run ID; every " +
                "agent invoked within the workflow opens its own runs row, viewable as a tree " +
                "via GET /api/runs/{runId}/tree. If a registered IRunAuthorizationHandler denies " +
                "the caller, the run does not start and a 403 is returned, before the quota check. " +
                "When session ownership is turned on, naming another user's session in 'sessionId' " +
                "is refused the same way, and so is opening a NEW session when no authenticated " +
                "identity can be resolved to own it. A 'sessionId' no session record carries but another " +
                "user's workflow runs do is that user's workflow session, and is refused the same way. " +
                "The values in 'parameters' are checked against the " +
                "parameter schema the workflow declares before the stream opens or the run is queued: a " +
                "required parameter that has no default and was not supplied, a name the workflow does " +
                "not declare, and a value longer than Tracon:MaxParameterValueLength (4096 bytes of " +
                "UTF-8 by default) are all refused with 400 titled 'Invalid run parameters', and the run " +
                "does not start. The problem lists the names in 'missingParameters', 'unknownParameters' " +
                "and 'tooLongParameters', the same body an agent run gives. " +
                "A streamed run belongs to the connection: if the " +
                "client stops reading, the run closes as Canceled. A request carrying " +
                "'Prefer: respond-async' is checked the same way and then queued: the answer is " +
                "'202 Accepted' with a 'Location' header and the run id, the run executes in the " +
                "background worker, and its events are read from GET /api/runs/{runId}/events. A queued " +
                "run does not depend on any connection, and with ResumeInterruptedRuns on it is resumed " +
                "from its latest checkpoint after a restart. 'Idempotency-Key' is accepted only together " +
                "with 'Prefer: respond-async' (400 otherwise); a repeated request returns the same 202 " +
                "and queues nothing. With queuing disabled (Tracon:AsyncRun:Enabled = false) the " +
                "preference is answered with 501.")
            // The success response is SSE by default, a 202 body with 'Prefer: respond-async';
            // if the engine is not registered, it returns 501.
            .Produces<string>(StatusCodes.Status200OK, contentType: "text/event-stream")
            .Produces<AcceptedRunResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        builder.MapGet("/api/workflows/runs/{runId:guid}/checkpoints", ListCheckpointsAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconListWorkflowCheckpoints")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Lists the checkpoints of a workflow run.")
            .WithDescription(
                "Checkpoints are the points a run can be resumed from, oldest first; an entry's " +
                "'checkpointId' is what the resume endpoint takes. The workflow's saved state is not " +
                "returned: it is the workflow engine's own opaque payload. " +
                "A run belonging to another tenant is reported as " +
                "404 rather than 403, so the API does not confirm that it exists. An empty list " +
                "means the run wrote no checkpoint — checkpointing is a property of how the " +
                "workflow was built, not something this endpoint can turn on. Checkpoints are " +
                "subject to retention, so an old run may have none left. A denial by a " +
                "registered IRunAuthorizationHandler produces the same 404.");

        builder.MapPost("/api/workflows/runs/{runId:guid}/resume", (
                    Guid runId,
                    HttpContext httpContext,
                    [FromServices] IWorkflowRunner? runner,
                    [FromServices] IRunStore runs,
                    [FromServices] ITenantContext tenants,
                    [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
                    [FromServices] IRunAttributionContext? attributionContext,
                    [FromServices] ITraconDrainState drainState,
                    CancellationToken cancellationToken)
                => ResumeAsync(
                    runId, httpContext, runner, runs, tenants, runAuthorizationHandler, attributionContext,
                    drainState, prefix, cancellationToken))
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .AddEndpointFilter(idempotencyFilter)
            .WithName("TraconResumeWorkflow")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Resumes from a checkpoint and streams events over SSE, or queues it with 'Prefer: respond-async'.")
            .WithDescription(
                "Resuming opens a NEW run rather than continuing the old one: the original run " +
                "row is never rewritten, and the first streamed frame reports the new run id. " +
                "The body is optional — without a checkpoint id the run resumes from its latest " +
                "checkpoint. The run resumes with the version of the workflow's definition that " +
                "it recorded ('agentVersion' of its row), so an edit made while it waited changes " +
                "nothing; 'definitionVersion' names another stored version, and a version the " +
                "workflow does not have is 400, never a silent fall-back to the current one. A " +
                "version whose graph differs from the checkpoint's fails the run with 'the graph's " +
                "structure differs'. A run that recorded no version resumes with the current " +
                "definition. The engine must be registered; otherwise the response is 501. The " +
                "source run and its checkpoint are checked before the stream opens: an unknown run " +
                "is 404, and a run that is not a workflow run or has no such checkpoint is 400. A run that " +
                "is still running or queued, or whose chain of continuations ends in one, is 409: a " +
                "resume started while the run's job is still working on it would join that work. A " +
                "failure after the stream opens arrives as an SSE error frame. Resuming STARTS " +
                "a run, so a registered IRunAuthorizationHandler is asked with the SOURCE run's " +
                "id; a denial returns 403 before any run row is opened. With 'Prefer: respond-async' the " +
                "resume is queued and answered with '202 Accepted', like a queued run, after the same " +
                "checks. A queued resume is not counted against the quota, the same as a " +
                "streamed one. 'Idempotency-Key' is accepted only together with 'Prefer: respond-async'.")
            .Accepts<WorkflowResumeHttpRequest>(true, "application/json")
            .Produces<string>(StatusCodes.Status200OK, contentType: "text/event-stream")
            .Produces<AcceptedRunResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        builder.MapGet("/api/workflows/requests", ListInboxAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconListWorkflowInbox")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Lists the human input requests the tenant's workflow runs are waiting on.")
            .WithDescription(
                "One item per request, oldest first. The same request id in the same session is ONE " +
                "request even when several runs hold it (an answered run stays 'AwaitingInput' and the " +
                "continuation republishes the requests that are still open); the item names the newest " +
                "run that waits on it, which is the run to answer. 'state' is 'pending' (the default: " +
                "nobody has answered), 'answered' (answered, but the run still waits) or 'all'; " +
                "'workflowName' narrows the list to one workflow. The filter runs before the page, so " +
                "'skip' and 'take' (1-200, default 50) page over the filtered list. Each item carries " +
                "'expiresAt' (when the workflow sets a request timeout), 'answered' and " +
                "'lastResponseRunId'. A run whose request expired is closed and leaves the list. The " +
                "list is the tenant's: a registered IRunAuthorizationHandler that denies reading runs " +
                "rejects it with 403 and never filters it, so a page is never shorter than the " +
                "caller is allowed to see. An installation that has not registered the workflow " +
                "engine answers 501. Runs that started waiting before this list existed are not in " +
                "it; read them with GET /api/workflows/runs/{runId}/requests.")
            .Produces<IReadOnlyList<WorkflowPendingRequest>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        builder.MapGet("/api/workflows/runs/{runId:guid}/requests", ListRequestsAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconListWorkflowRequests")
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .WithTags("Tracon", "Workflows")
            .WithSummary("Lists a run's pending human input requests.")
            .WithDescription(
                "Only a run in the 'AwaitingInput' state returns requests. The prompt and the form " +
                "are read from the run's event stream; 'expiresAt', 'answered' and 'lastResponseRunId' " +
                "come from the inbox row the run wrote when it started waiting (see GET " +
                "/api/workflows/requests). A run belonging to another tenant, and a denial by a " +
                "registered IRunAuthorizationHandler, both return the same 404.")
            .ProducesProblem(StatusCodes.Status404NotFound);

        builder.MapPost("/api/workflows/runs/{runId:guid}/respond", (
                    Guid runId,
                    HttpContext httpContext,
                    [FromServices] IWorkflowRunner? runner,
                    [FromServices] IRunStore runs,
                    [FromServices] ITenantContext tenants,
                    [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
                    [FromServices] IRunAttributionContext? attributionContext,
                    [FromServices] ITraconDrainState drainState,
                    CancellationToken cancellationToken)
                => RespondAsync(
                    runId, httpContext, runner, runs, tenants, runAuthorizationHandler, attributionContext,
                    drainState, prefix, runEventPollInterval, cancellationToken))
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .AddEndpointFilter(idempotencyFilter)
            .WithName("TraconRespondWorkflowRequest")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Responds to a pending request and resumes the run, streamed or queued with 'Prefer: respond-async'.")
            .Accepts<WorkflowRespondHttpRequest>(true, "application/json")
            .WithDescription(
                "The response is matched to the request re-published with the same ID in the " +
                "execution resumed from the checkpoint. Resuming opens a NEW runs row; events " +
                "stream over SSE — so this STARTS a run, and a registered " +
                "IRunAuthorizationHandler is asked with the source run's id; a denial returns " +
                "403 before any run row is opened. The answer is checked before the stream opens: a " +
                "response of the wrong shape, a run that is not waiting and an unknown request id are " +
                "all 400; an unknown run is 404. The run continues with the version of the workflow's " +
                "definition it recorded, or with the stored version 'definitionVersion' names (a " +
                "version the workflow does not have is 400). With 'Prefer: respond-async' it is then queued: the reply " +
                "is '202 Accepted' and the run continues in the background worker, so a machine " +
                "that answers a request does not have to keep a connection open. The queued answer " +
                "is stored with the job until the job is removed; do not put a secret in it. " +
                "'Idempotency-Key' is accepted only together with 'Prefer: respond-async'. Every answer that " +
                "starts a run is written to the audit trail as 'workflow.respond' before the run starts, with a " +
                "SHA-256 of the answer and never the answer itself; when that entry cannot be written the answer " +
                "is refused with 500 and nothing is started. A workflow whose responseMode is 'SingleAnswer' takes " +
                "one answer per request: repeating the same answer (approved, text and data; the checkpoint and " +
                "version do not count) starts nothing and follows the run the first one started - the same SSE " +
                "frames read from the stored run, or the same 202 with 'Prefer: respond-async' - and a different " +
                "answer is 409, which names neither the run nor the other answer. An answer whose run failed or " +
                "was cancelled before the workflow received it can be given again and starts a new run; so can one " +
                "whose run was removed by a data erasure, when nothing shows that the workflow received it, and " +
                "otherwise it is 409 and an administrator can release it (POST .../responses/{responseRunId}/abandon). " +
                "A tool approval is started again only when it was queued and its job ended before any worker took " +
                "it, so that a repeated answer never starts the call a second time; otherwise the repeat follows the " +
                "stopped run, or is 409 when there is no run to follow, or no job for a queued repeat to be accepted " +
                "for. A queued tool approval whose job cannot be written and reads back as missing is given up at " +
                "once, so the same answer can be given again. The recovery of an interrupted run is separate: it runs " +
                "the step in progress again. " +
                "The record of a delivery is best-effort: when it could not be written, " +
                "an answer that is no tool approval can be applied a second time. A request whose time limit passed " +
                "starts no run (400), even while the run waits on another one; the repeat of an answer given in time " +
                "still follows its run. With " +
                "'Branch', the default, every answer opens a new run. A request whose 'form' is 'ToolApproval' is " +
                "an agent's tool call that waits for approval: answer it with 'approved', a reason in 'text' that " +
                "the model reads, and 'remember' to also save the approval as a rule for that agent and tool. " +
                "It takes no 'data': the tool call comes from the request the workflow recorded, so an answer " +
                "cannot approve a different one. The decision is audited as 'approval.decision' before it is " +
                "applied, and 'remember' with 'approved' false, or on any other form, is 400.")
            .Produces<string>(StatusCodes.Status200OK, contentType: "text/event-stream")
            .Produces<AcceptedRunResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        builder.MapGet("/api/workflows/runs/{runId:guid}/responses", ListResponsesAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconListWorkflowResponses")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Lists the answers given to a run's human input requests.")
            .WithDescription(
                "One entry per answer that started a run, oldest first: the request it answered, the run it " +
                "started (responseRunId), who answered and when, and a SHA-256 of the answer (answerHash) - " +
                "never the answer itself. The hash tells two answers apart; it does not hide an answer with " +
                "few possible values, such as a yes or no. 'claimScope' is set when the workflow takes one " +
                "answer per request; 'status' is Accepted until the workflow received the answer (Delivered), " +
                "and Abandoned for an answer whose run stopped and was started again, or that was released. A run belonging to " +
                "another tenant, and a denial by a registered IRunAuthorizationHandler, both return the same 404.")
            .Produces<IReadOnlyList<WorkflowResponseRecord>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        builder.MapPost("/api/workflows/runs/{runId:guid}/responses/{responseRunId:guid}/abandon", AbandonResponseAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .WithName("TraconAbandonWorkflowResponse")
            .WithTags("Tracon", "Workflows")
            .WithSummary("Releases a locked answer, so its request can be answered again.")
            .Accepts<WorkflowResponseAbandonHttpRequest>(true, "application/json")
            .WithDescription(
                "A workflow with responseMode 'SingleAnswer', and every tool approval, takes one answer per " +
                "request. An answer whose run failed, was cancelled or was removed can keep the request closed: the " +
                "same answer only follows it or cannot start it again, and a different answer is 409. This releases " +
                "that answer: it becomes 'Abandoned', the request is listed as unanswered again and takes a new " +
                "answer. 'runId' is the run the answer was given to, or another run of the same session that holds " +
                "the same request (a resume publishes it again). The release is written to the audit trail as " +
                "'workflow.response.abandoned' before anything changes, with the optional 'reason'; when that entry " +
                "cannot be written nothing changes (500). The entry records a release that passed its checks: one that " +
                "loses the answer to another call at the same moment keeps its entry and gets 409. " +
                "A new answer starts the workflow from the waiting run's checkpoint: side effects the stopped run " +
                "already had are not undone and can happen again. 409: the answer's run, or a run that continues it, " +
                "waits for another request, is running or queued, completed, or still has a job; no run can take a new " +
                "answer to the request (one takes it when it waits for input, wrote a checkpoint of its own and the " +
                "request has not expired; a run a resume started has no checkpoint until it makes progress); the answer " +
                "is already abandoned; the workflow opens a branch for every answer; or the answer decided a tool call " +
                "and nothing shows that it did not run: only a queued answer whose job ended before any worker took it " +
                "is released. " +
                "A run belonging to another tenant, an answer the run does not hold, and a denial by " +
                "a registered IRunAuthorizationHandler return 404.")
            .Produces<WorkflowResponseRecord>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

}
