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

/// <summary>
/// Agent catalog and definition management endpoints.
/// </summary>
/// <remarks>
/// Agents defined in code are read-only. Code wins name conflicts;
/// a definition written to the database with the same name
/// would never resolve. This is why the write endpoints return
/// <c>409 Conflict</c> instead of silently accepting such a request.
/// </remarks>
internal static partial class AgentEndpoints
{
    /// <summary>Maps the agent endpoints.</summary>
    /// <param name="builder">The endpoint group.</param>
    /// <param name="roles">The resolved role policies.</param>
    /// <param name="prefix">
    /// The path prefix used when building attachment references (see <see cref="AttachmentUriReference"/>).
    /// </param>
    /// <param name="idempotencyFilter">
    /// The <c>Idempotency-Key</c> filter, added only to the
    /// <c>/api/agents/{name}/run</c> endpoint.
    /// </param>
    public static void Map(
        IEndpointRouteBuilder builder,
        TraconRolePolicies roles,
        string prefix,
        IdempotencyFilter idempotencyFilter)
    {
        builder.MapGet("/api/agents", async Task<Ok<IReadOnlyList<AgentDescriptor>>> (
                IAgentCatalog catalog,
                CancellationToken cancellationToken)
                => TypedResults.Ok(await catalog.ListAsync(cancellationToken).ConfigureAwait(false)))
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.AgentsRead)
            .WithName("TraconListAgents")
            .WithTags("Tracon", "Agents")
            .WithSummary("Lists all agents defined in code and in the database.")
            .WithDescription(
                "The list merges every registered agent source into a single view, ordered by " +
                "name. When two sources hold the same name, the source with the higher priority " +
                "wins and the other one is dropped from the list — code definitions win over " +
                "database definitions. The response is not paged; the number of agents is " +
                "bounded by the control plane, not by traffic. Each entry carries the origin, " +
                "so a client can tell an editable definition from a code-defined one.");

        builder.MapGet("/api/agents/{name}", GetAgentAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.AgentsRead)
            .WithName("TraconGetAgent")
            .WithTags("Tracon", "Agents")
            .WithSummary("Returns an agent's catalog summary and its persisted definition, if any.")
            .WithDescription(
                "A code-defined agent has no STORED definition, so 'isEditable' is always false for " +
                "it — code is changed by changing the application, not through this API. A code agent " +
                "declared declaratively (AddAgent(AgentDefinition)) still returns its full in-memory " +
                "definition in 'definition', including 'instructions'; only a code agent built from a " +
                "factory (AddAgent(name, factory) or AddAgent(name, model, factory)) has 'definition' as null, since there is no " +
                "AgentDefinition to return for one. For a factory agent whose concrete type exposes " +
                "instructions (currently only Microsoft.Agents.AI.ChatClientAgent), 'factoryInstructions' " +
                "carries a best-effort read of them instead; it is null when the type does not expose " +
                "them or reading them failed. 'isEditable' is the single field a client checks before " +
                "offering an edit form — it is true only when the agent's origin is the database.");

        builder.MapPost("/api/agents", CreateAgentAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .AddEndpointFilter(new RemovedFieldFilter("model.allowConcurrentToolCalls", "model.toolLoop.allowConcurrentToolCalls"))
            .AddEndpointFilter(new RemovedFieldFilter("callableAgentNames", "callableAgents: a list of { \"name\": ..., \"version\": ... } objects ('version' is optional)"))
            .WithName("TraconCreateAgent")
            .WithTags("Tracon", "Agents")
            .WithSummary("Creates a new agent definition.")
            .WithDescription(
                "The definition is fully validated before it is stored: the model binding, every " +
                "tool, skill, and callable agent must already exist, and the call graph must be " +
                "free of cycles. A failed check returns 400 and nothing is written; the problem carries the " +
                "stable 'code' of the rule, the 'path' of the field when one is known, and 'messages' (one " +
                "entry for each finding, each with its own 'code': the codes POST /api/agents/validate " +
                "and an import report use). A name that " +
                "another definition already uses returns 409; a name that a code-defined agent " +
                "already uses also returns 409, because code wins name conflicts and the stored " +
                "definition would never resolve. On success the response is 201 with the saved " +
                "definition and a Location header pointing at it. The version is 1 for a name " +
                "that was never saved; a name that was saved and deleted before continues its " +
                "numbering, so the new definition gets the next number and not 1.")
            .Accepts<AgentDefinitionRequest>("application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        builder.MapPost("/api/agents/validate", ValidateAgentAsync)
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .AddEndpointFilter(new RemovedFieldFilter("model.allowConcurrentToolCalls", "model.toolLoop.allowConcurrentToolCalls"))
            .AddEndpointFilter(new RemovedFieldFilter("callableAgentNames", "callableAgents: a list of { \"name\": ..., \"version\": ... } objects ('version' is optional)"))
            .WithName("TraconValidateAgent")
            .WithTags("Tracon", "Agents")
            .WithSummary("Compiles a definition without saving it and without calling any model.")
            .WithDescription(
                "A validation failure is NOT an HTTP error. When the body is well-formed the " +
                "response is always 200 and the outcome is carried in the report's 'valid' field, " +
                "with one message per finding. 400 is returned only when the body itself cannot " +
                "be read or the required name/model fields are missing — that is the single case " +
                "a pipeline needs in order to tell a transport error from a rejected definition. " +
                "No model provider is contacted and nothing is written.")
            .Accepts<AgentDefinitionRequest>("application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        builder.MapPut("/api/agents/{name}", UpdateAgentAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .AddEndpointFilter(new RemovedFieldFilter("model.allowConcurrentToolCalls", "model.toolLoop.allowConcurrentToolCalls"))
            .AddEndpointFilter(new RemovedFieldFilter("callableAgentNames", "callableAgents: a list of { \"name\": ..., \"version\": ... } objects ('version' is optional)"))
            .WithName("TraconUpdateAgent")
            .WithTags("Tracon", "Agents")
            .WithSummary("Updates an agent definition and produces a new version.")
            .WithDescription(
                "An agent's name is immutable: when the path name and the body name differ the " +
                "response is 400. A code-defined name returns 409 — code definitions are validated " +
                "at compile time and are changed by changing the application. The same existence " +
                "and call-graph checks as create apply, and a failed check writes nothing and answers " +
                "with the same 'code', 'path' and 'messages' as create. Every " +
                "successful save appends a version rather than overwriting; the previous content " +
                "stays readable through the version history.")
            .Accepts<AgentDefinitionRequest>("application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        builder.MapDelete("/api/agents/{name}", DeleteAgentAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .WithName("TraconDeleteAgent")
            .WithTags("Tracon", "Agents")
            .WithSummary("Deletes an agent definition and its version history.")
            .WithDescription(
                "The delete removes the current definition together with every stored version; it " +
                "is not a soft delete and there is no rollback afterwards. A code-defined name " +
                "returns 409. A name with no stored definition returns 404, so the call is not " +
                "idempotent across repeats. Runs already recorded for the agent are kept — the " +
                "run history does not depend on the definition still existing. The version numbering " +
                "is kept too: an agent created again under the name starts one above the highest " +
                "version the name ever had, so a pin to a deleted version finds no version. The name " +
                "is the agent's identity, and the delete removes nothing kept under it: conversation " +
                "memory, session workspace files, file memory and sessions stay, and an agent created " +
                "again under the name reads them, in the same tenant only. Conversation memory stays with " +
                "the user who said it; a plain agent's file memory is shared by every user of the name, and the files of a " +
                "session are seen by whoever may continue that session. Conversation memory " +
                "and workspace files go with their session (DELETE /api/sessions/{id}, DELETE " +
                "/api/data-subjects/{id}, or the retention of sessions). File memory goes only when " +
                "DELETE /api/agents/{name}/file-memory erases it, which also works after the agent is deleted.");

        builder.MapGet("/api/agents/{name}/versions", ListVersionsAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.AgentsRead)
            .WithName("TraconListAgentVersions")
            .WithTags("Tracon", "Agents")
            .WithSummary("Lists a definition's version history, newest first.")
            .WithDescription(
                "Every entry is a full definition snapshot, not a delta, so a single entry is " +
                "enough to inspect or restore a past state. The agent must have a current stored " +
                "definition; a deleted name returns 404. A code-defined or agent-source name also " +
                "returns 404, with a reason that says so — such a definition is not stored by " +
                "Tracon and has no version history at all.");

        builder.MapPost("/api/agents/{name}/rollback", RollbackAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .WithName("TraconRollbackAgent")
            .WithTags("Tracon", "Agents")
            .WithSummary("Writes a definition as a new version with the content of a previous version.")
            .WithDescription(
                "A rollback moves forward, not backward: the old content is appended as a NEW " +
                "version and the history is never rewritten, so the rollback itself stays " +
                "auditable and can be rolled back in turn. An unknown version number returns 404; " +
                "a code-defined name returns 409.")
            .Accepts<AgentRollbackRequest>("application/json");

        builder.MapGet("/api/agents/{name}/versions/{a:int}/diff/{b:int}", GetVersionDiffAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.AgentsRead)
            .WithName("TraconGetAgentVersionDiff")
            .WithTags("Tracon", "Agents")
            .WithSummary("Returns two definition versions as raw JSON; the diff is computed in the UI.")
            .WithDescription(
                "The server does no diffing and takes no position on how a change should be " +
                "displayed; it returns both snapshots verbatim as 'left' and 'right' so the client " +
                "chooses the presentation. The two version numbers may be given in any order. When " +
                "either version is missing the response is 404 and names the one that was not found; " +
                "a code-defined or agent-source name returns 404 saying it has no version history.");

        builder.MapPost("/api/agents/{name}/run", async (
                string name,
                IAgentCatalog catalog,
                IJobStore jobStore,
                IRunStore runStore,
                ITenantContext tenantContext,
                ExperimentAssignmentResolver experimentAssignment,
                IOptionsMonitor<TraconAsyncRunOptions> asyncRunOptions,
                IOptionsMonitor<TraconOptions> optionsMonitor,
                ITraconDrainState drainState,
                [FromServices] IRunAttributionContext? attributionContext,
                HttpContext httpContext,
                CancellationToken cancellationToken) =>
            {
                // 🚨 Checked BEFORE anything else: a run refused here never opens
                // a 'runs' row, so there is nothing to clean up. See
                // TraconDrainService.
                if (DrainGate.Check(drainState) is { } drainProblem)
                {
                    return drainProblem;
                }

                var (request, bindError) = await RequestBodyBinding
                    .ReadAsync<AgentRunRequest>(httpContext, cancellationToken)
                    .ConfigureAwait(false);

                if (bindError is not null)
                {
                    return bindError;
                }

                // The gates every run passes before it starts - attribution, authorization, session ownership, quota and
                // the context-window pre-flight, in that order - live in AgentTurnService, so the AG-UI endpoint passes
                // exactly the same ones.
                if (await AgentTurnService
                        .CheckRunGatesAsync(name, request!, RunChannel.HttpApi, httpContext, cancellationToken)
                        .ConfigureAwait(false) is { } gateProblem)
                {
                    return gateProblem;
                }

                if (RespondAsyncPreference.IsRequested(httpContext))
                {
                    return await RunQueuedAsync(
                        name,
                        request!,
                        catalog,
                        jobStore,
                        runStore,
                        tenantContext,
                        experimentAssignment,
                        attributionContext,
                        asyncRunOptions.CurrentValue,
                        optionsMonitor,
                        prefix,
                        httpContext,
                        cancellationToken).ConfigureAwait(false);
                }

                return await RunAsync(
                    name,
                    request!,
                    prefix,
                    httpContext,
                    cancellationToken).ConfigureAwait(false);
            })
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .AddEndpointFilter(idempotencyFilter)
            .WithName("TraconRunAgent")
            .WithTags("Tracon", "Agents")
            .WithSummary("Runs an agent for trial purposes and streams the response via SSE.")
            .Accepts<AgentRunRequest>("application/json")
            .WithDescription(
                "If the quota is exceeded, the run does not start and a 429 is returned; the " +
                "ProblemDetails carries which quota was exceeded and when the counter resets. When " +
                "the pre-flight context-window check is enabled (disabled by default) and the prompt " +
                "is estimated to exceed the model's window, the run does not start and a 400 is " +
                "returned with the estimated and allowed token counts; no call reaches the provider. A " +
                "request carrying the 'Idempotency-Key' header runs with a single JSON response " +
                "(non-streaming) instead of SSE, because a replayed response cannot be " +
                "reconstructed from a stream. A request carrying the 'Prefer: respond-async' " +
                "header queues the run and returns '202 Accepted' with a 'Location' header. If a " +
                "registered IContentGuard blocks the content, the non-streaming response returns " +
                "'422' and the run's error type becomes 'content_blocked'; in the STREAMING " +
                "response the status code has already been sent, so the block arrives as an SSE " +
                "'error' event instead. A run that ends at a stop of its own, a loop that " +
                "reached its ceiling with a criterion unsatisfied, an answer that is not the structured " +
                "response the agent asked for, an answer cut at the output token limit or an answer the " +
                "provider's filter left empty, also returns '422' (non-streaming), with 'errorType' set " +
                "to 'loop_unsatisfied', 'structured_response_invalid', 'output_truncated' or " +
                "'content_filtered' and the id of the failed run in 'runId'; sending the same request " +
                "again ends the same way. An attachment of the turn that the model's API cannot send " +
                "also returns '422' with 'errorType' 'attachment_unsupported'; no call reaches the provider. " +
                "A content guard that cannot inspect the content (its service fails or does not answer, or the " +
                "guard throws) returns '503' (non-streaming) with 'errorType' 'content_guard_failed' and the id " +
                "of the failed run in 'runId'; in the streaming response it arrives as an SSE 'error' event. " +
                "Any other failure of the run returns '502'. " +
                "If a registered IRunAuthorizationHandler denies the caller, " +
                "the run does not start and a 403 is returned; this check runs before the quota " +
                "check, so a denied run never consumes the tenant's quota. " +
                "When session ownership is turned on, naming another user's session in 'sessionId' " +
                "is also refused with 403, and opening a NEW session is refused the same way when no " +
                "authenticated identity can be resolved to own it ('errorType': 'session_owner_required'). " +
                "A run without a 'sessionId' that stops at a tool approval can never be answered: it closes " +
                "as Failed, the non-streaming response is 409 ('errorType': 'approval_unanswerable'), and the " +
                "stream ends with an 'error' event of that type instead of 'done'. Right before 'done', the " +
                "stream sends a 'custom' event for each notice the run recorded from a fixed list, with the same " +
                "data GET /api/runs/{id}/events serves: 'tracon.output.truncated' (a plain-text answer the " +
                "model cut off at its output token limit or its context window) and " +
                "'tracon.output.filtered' (an answer with text that the provider's content filter stopped; " +
                "an answer whose final turn has no content fails the run instead) always, and " +
                "'tracon.quota.threshold' when the quota options publish it to the run stream. " +
                "While the run goes on, the stream also sends a 'custom' event the moment the run records one of " +
                "these, with the same data GET /api/runs/{id}/events serves: 'tracon.citation' (a source the model " +
                "cited), 'tracon.content' (a hosted tool call or result, an error, attached data or a file " +
                "reference), 'tracon.context' (how many messages of the first model request came from each source) " +
                "and 'tracon.tool.progress' (an MCP server's report about a tool call that is still running). Such " +
                "an event can come between two 'update' events. With 'RunRecording:RecordToolPayloads' off, the " +
                "payload of 'tracon.citation' and 'tracon.content' is null and 'tracon.tool.progress' carries " +
                "no message. A sub-agent's events stay in its own run. A run that does not record its events sends " +
                "none of them. " +
                "An agent with a harness loop streams every iteration, so the 'update' events carry the drafts and " +
                "the feedback as well as the answer. After each iteration the loop evaluated, the stream sends a " +
                "'loop.iteration-completed' event, between that iteration's last 'update' and the first 'update' of the " +
                "next. Its data is the event GET /api/runs/{id}/events serves; its 'payload' holds 'iteration', " +
                "'continued', 'continuedBy', 'hasFeedback', 'failedCriterion', 'ceilingReached', 'failsRun' and " +
                "'criteria' (every criterion evaluated in the iteration, each with its 'kind' and its 'decision'), " +
                "and is kept when " +
                "'RunRecording:RecordToolPayloads' is off. The answer is the iteration the last " +
                "event closes, when that event has 'continued' false. When the last event has 'ceilingReached' true, the " +
                "answer is the iteration after it, because the turn at the ceiling is not evaluated and has no event of " +
                "its own. With 'OnExhausted' set to 'FailRun' no turn follows, and the stream ends with an 'error' event. " +
                "After an event with 'continued' true, the next 'update' carries the feedback the loop gives the " +
                "model (role 'user'), not the model's answer. " +
                "A run that does not record its events, or whose store could not take the event, sends no " +
                "'loop.iteration-completed' event. " +
                "When an MCP server asks the user for input in the middle of a tool call (elicitation), " +
                "the run ends as 'AwaitingInput' and the stream sends an 'inputs' event right before " +
                "'done' (the non-streaming response carries the same list as 'inputs'): one entry per " +
                "request with 'requestId', 'toolName', 'serverName', 'message' and 'requestedSchema' " +
                "(a flat JSON schema of the fields to fill in). The answer is the input of the next run of " +
                "the same session ('inputResponses'); the tool call then runs again from its start with " +
                "the answer. Only this endpoint and the AG-UI endpoint ('Tracon.AGUI', where the answer is a " +
                "'resume' entry of the thread) can carry the answer, and only in a run with a 'sessionId': " +
                "on every other surface and in an agent called by another agent, the server's request is " +
                "answered with 'decline'. An answer for an unknown request or with values that do not fit " +
                "the requested fields is refused with 400, one for a request already answered with 409.")
            // The success response is SSE by default (see AgentRunStream); but a
            // request carrying the 'Idempotency-Key' header gets a JSON body, and
            // one carrying 'Prefer: respond-async' gets a 202 body.
            .Produces<string>(StatusCodes.Status200OK, contentType: "text/event-stream")
            .Produces<AcceptedRunResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        builder.MapPost("/api/agents/{name}/estimate", EstimateAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconEstimateContextWindow")
            .WithTags("Tracon", "Agents")
            .WithSummary("Estimates a prompt's token count against the agent's model, without calling the provider.")
            .WithDescription(
                "The diagnostic surface of the pre-flight context-window check: it " +
                "returns the same numbers the check on 'POST /api/agents/{name}/run' would use, " +
                "regardless of whether that check is enabled. No model provider is ever contacted. " +
                "The estimate is approximate — it uses a fixed reference tokenizer, not the bound " +
                "provider's own count. 'contextWindowTokens' and 'allowedPromptTokens' are null when " +
                "the agent's model is not found in the catalog; in that case 'wouldBeRejected' is " +
                "always false, since an unknown window can never be exceeded.")
            .Accepts<AgentRunRequest>("application/json")
            .Produces<ContextWindowEstimate>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        MapFileMemory(builder, roles);
    }

}
