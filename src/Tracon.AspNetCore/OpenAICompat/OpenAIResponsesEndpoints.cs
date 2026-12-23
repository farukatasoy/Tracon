using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hosting.OpenAI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// MAAI001: since Microsoft Agent Framework 1.22, AgentSessionStore and
// AgentSessionStoreKey are marked "evaluation purposes only" (same rationale
// as TraconAgentSessionStore).
#pragma warning disable MAAI001

/// <summary>
/// Run endpoint compatible with the OpenAI Responses API.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why isn't MAF's <c>MapOpenAIResponses()</c> endpoint used?</strong>
/// That endpoint does its storage through the <c>IConversationStorage</c>,
/// <c>IResponsesService</c>, and <c>IAgentConversationIndex</c> abstractions;
/// those interfaces are also <strong>internal</strong> inside
/// <c>Microsoft.Agents.AI.Hosting.OpenAI</c> (measured, 1.29.0-alpha.261207.1).
/// A consumer assembly cannot name these types, so no matter the registration
/// order it cannot replace MAF's in-memory implementations. Using that path
/// would silently lose all of the persistence, tenant isolation, audit trail,
/// and replay guarantees.
/// </para>
/// <para>
/// The package's <em>public</em> helper <see cref="OpenAIResponses"/> is used
/// instead: body parsing and OpenAI-shaped response generation belong to MAF,
/// agent resolution and persistence belong to Tracon. Because the wire
/// format comes from MAF, compatibility with stock OpenAI SDKs is preserved.
/// </para>
/// </remarks>
internal static class OpenAIResponsesEndpoints
{
    /// <summary>Connects the Responses endpoint.</summary>
    /// <param name="builder">Endpoint group.</param>
    /// <param name="sessionStore">Store to use for session persistence.</param>
    /// <param name="roles">Resolved role policies.</param>
    /// <param name="prefix">Path prefix to use for attachment references.</param>
    /// <param name="idempotencyFilter">The filter that adds <c>Idempotency-Key</c> support.</param>
    public static void Map(
        IEndpointRouteBuilder builder,
        AgentSessionStore sessionStore,
        TraconRolePolicies roles,
        string prefix,
        IdempotencyFilter idempotencyFilter)
    {
        builder.MapPost("/v1/responses", (
                HttpContext httpContext,
                IAgentCatalog catalog,
                ISessionStore sessions,
                IRunStore runs,
                ITenantContext tenantContext,
                IAttachmentStore attachmentStore,
                AttachmentTypeGuard attachmentGuard,
                IAuditActorResolver actorResolver,
                [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
                [FromServices] IRunAttributionContext? attributionContext,
                [FromServices] IOptionsMonitor<TraconSessionOwnershipOptions>? sessionOwnershipOptions,
                [FromServices] ITraconDrainState drainState,
                CancellationToken cancellationToken)
                => HandleAsync(
                    httpContext,
                    catalog,
                    sessionStore,
                    sessions,
                    runs,
                    tenantContext,
                    attachmentStore,
                    attachmentGuard,
                    actorResolver,
                    runAuthorizationHandler,
                    attributionContext,
                    sessionOwnershipOptions,
                    drainState,
                    prefix,
                    cancellationToken))
            .RequireRole(roles.Operator)
            .WithMetadata(OpenAIDenialShapeMarker.Instance)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .AddEndpointFilter(idempotencyFilter)
            .WithName("TraconOpenAIResponses")
            .WithTags("Tracon", "OpenAI")
            .WithSummary("Run endpoint compatible with the OpenAI Responses API.")
            // 🚨 JsonElement, not object (MEASURED): an `object` body
            // generates `object body` on the typed client, and the client
            // serializes through a source-generated JsonSerializerContext - so
            // any natural caller input (an anonymous type, a POCO) throws
            // NotSupportedException at run time, because only the registered
            // root types resolve. JsonElement IS one of them, and it is what a
            // caller of an OpenAI-shaped endpoint holds anyway. The document is
            // unchanged in meaning: JsonElement's own schema component is the
            // same empty "any JSON" shape an `object` body produced inline.
            .Accepts<JsonElement>("application/json")
            .WithDescription(
                "The agent is selected from the 'model' field; if not found, 'metadata.entity_id' is tried. " +
                "If 'conversation' is given the session is stored under that identifier; if not, under the " +
                "generated response identifier, so chaining with 'previous_response_id' works. An agent that keeps " +
                "files for its session (a session workspace) refuses a call that chains with 'previous_response_id' " +
                "with 400, because every turn would get a session of its own: send 'conversation' instead. If a " +
                "registered IRunAuthorizationHandler denies the caller, the response is 403. When " +
                "session ownership is turned on, a 'conversation' or 'previous_response_id' that " +
                "belongs to another user is refused the same way, and so is opening a NEW " +
                "conversation when no authenticated identity can be resolved to own it. An answer " +
                "the model cut off at its output token limit or its context window is incomplete: " +
                "'status' is 'incomplete', 'incomplete_details.reason' is 'max_output_tokens' and the " +
                "message item that was cut is 'incomplete' too. An answer with text that the provider's " +
                "content filter stopped is incomplete with the reason 'content_filter'; an answer with no " +
                "content at all fails the request instead. On a stream the last event is " +
                "'response.incomplete' in place of 'response.completed' and its 'response' is the truth: a " +
                "message item that was already closed before the stream ended keeps 'completed' in its own " +
                "'response.output_item.done' event. Only the final model call of the " +
                "answer decides: a tool turn that hit the limit before the answer does not count. A content " +
                "guard that cannot inspect the content answers 503 with the error type 'content_guard_failed', or, " +
                "on a stream, an 'error' event of that type.")
            // One of two shapes, depending on the 'stream' flag in the body:
            // a JSON body (raw JsonElement, the schema comes from MAF's
            // OpenAIResponses.WriteResponse and is not typed at compile time)
            // or SSE. For the same status code, a SECOND .Produces call
            // OVERWRITES the FIRST (measured); the two must be written in a
            // single call using additionalContentTypes.
            .Produces<JsonElement>(
                StatusCodes.Status200OK,
                contentType: "application/json",
                additionalContentTypes: ["text/event-stream"])
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status400BadRequest)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status403Forbidden)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status404NotFound)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status409Conflict)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status422UnprocessableEntity)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status501NotImplemented)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status502BadGateway)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IAgentCatalog catalog,
        AgentSessionStore sessionStore,
        ISessionStore sessions,
        IRunStore runs,
        ITenantContext tenantContext,
        IAttachmentStore attachmentStore,
        AttachmentTypeGuard attachmentGuard,
        IAuditActorResolver actorResolver,
        IRunAuthorizationHandler? runAuthorizationHandler,
        IRunAttributionContext? attributionContext,
        IOptionsMonitor<TraconSessionOwnershipOptions>? sessionOwnershipOptions,
        ITraconDrainState drainState,
        string prefix,
        CancellationToken cancellationToken)
    {
        // 🚨 Checked BEFORE anything else, like the agent run endpoint.
        if (OpenAICompatSupport.DrainRefusal(drainState) is { } drainRefusal)
        {
            return drainRefusal;
        }

        // The read below throws on a request without a JSON content type, and nothing above it catches that.
        if (!httpContext.Request.HasJsonContentType())
        {
            return OpenAICompatSupport.Error(
                StatusCodes.Status415UnsupportedMediaType,
                "The body must be JSON ('Content-Type: application/json').");
        }

        JsonElement body;

        try
        {
            body = await httpContext.Request
                .ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            return OpenAICompatSupport.Error(StatusCodes.Status400BadRequest, $"Body could not be parsed: {ex.Message}");
        }

        var agentName = OpenAICompatSupport.ReadAgentName(body);

        if (string.IsNullOrEmpty(agentName))
        {
            return OpenAICompatSupport.Error(
                StatusCodes.Status400BadRequest,
                "No agent selected. Put the agent name in the 'model' field, or use " +
                $"'metadata.{OpenAICompatSupport.EntityIdKey}'. " +
                await KnownAgentsAsync(catalog, cancellationToken).ConfigureAwait(false));
        }

        AIAgent? agent;

        try
        {
            agent = await catalog.ResolveAsync(agentName, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (TraconException ex)
        {
            return OpenAICompatSupport.Error(StatusCodes.Status400BadRequest, ex.Message);
        }

        if (agent is null)
        {
            return OpenAICompatSupport.Error(
                StatusCodes.Status404NotFound,
                $"There is no agent named '{agentName}'. " +
                await KnownAgentsAsync(catalog, cancellationToken).ConfigureAwait(false),
                type: TraconErrorTypes.ModelNotFound);
        }

        // This protocol carries no parameter values; an agent whose
        // required parameter has no default would fail on its first step.
        if (agent.GetService<UnboundParameterGuard>() is { RequiresValues: true } unbound)
        {
            return OpenAICompatSupport.Error(StatusCodes.Status400BadRequest, unbound.Failure().Message);
        }

        OpenAIResponsesRunRequest runRequest;

        try
        {
            runRequest = OpenAIResponses.ToAgentRunRequest(body);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return OpenAICompatSupport.Error(StatusCodes.Status400BadRequest, $"Request could not be parsed: {ex.Message}");
        }

        // A file identifier would reach the provider with the server's own key, so a caller who knew the identifier of
        // another caller's file could have the model read it. Refused for every tenant, as Chat Completions refuses it.
        if (runRequest.Messages.Any(static message => message.Contents.OfType<HostedFileContent>().Any()))
        {
            return OpenAICompatSupport.Error(
                StatusCodes.Status400BadRequest,
                "An 'input' part names a 'file_id'. The server keeps no file store; send a file inline as 'file_data', " +
                "or an image as a 'data:' URL in 'image_url'.");
        }

        var responseId = OpenAIResponses.CreateResponseId();

        // If a conversation identifier is given, the session is stored under
        // that identifier and stays fixed across turns. If not given, it is
        // stored under the new response identifier; the client chains the next
        // call with 'previous_response_id'.
        var saveId = runRequest.ConversationId ?? responseId;
        var loadId = OpenAIResponses.GetSessionStoreId(runRequest) ?? saveId;

        if (saveId.Length > SessionIdLimits.MaxLength || loadId.Length > SessionIdLimits.MaxLength)
        {
            return OpenAICompatSupport.Error(
                StatusCodes.Status400BadRequest,
                $"'conversation' and 'previous_response_id' cannot exceed {SessionIdLimits.MaxLength} characters.");
        }

        if (SessionIdLimits.HasEdgeWhitespace(saveId) || SessionIdLimits.HasEdgeWhitespace(loadId))
        {
            return OpenAICompatSupport.Error(
                StatusCodes.Status400BadRequest,
                "'conversation' and 'previous_response_id' cannot start or end with whitespace.");
        }

        // 🚨 A call that chains with 'previous_response_id' runs in the session the earlier response saved but saves its own under
        // the new response id. The files of a session workspace sit under the id the run loaded, so every turn would start in the
        // directory of the turn before it and the files of the turns earlier still would stay behind an old response. The call is
        // refused before anything is stored: a client that wants the files across turns names the conversation, which keeps one id.
        if (!string.Equals(loadId, saveId, StringComparison.Ordinal) && agent.GetService<SessionWorkspaceProvider>() is not null)
        {
            return OpenAICompatSupport.Error(
                StatusCodes.Status400BadRequest,
                $"The '{agentName}' agent keeps files for its session, and a call that chains with 'previous_response_id' gets a new " +
                "session on every turn, so its files would be left behind. Send 'conversation' set to the id of the first response, " +
                "and no 'previous_response_id', to keep the files across turns.");
        }

        // The attribution is checked before the run starts, as on the
        // agent run endpoint; this protocol's own error shape carries it.
        if (RunAttributionGate.Validate(attributionContext) is { } attributionError)
        {
            return OpenAICompatSupport.Error(StatusCodes.Status400BadRequest, attributionError, type: TraconErrorTypes.InvalidRunAttribution);
        }

        // 🚨 Checked BEFORE the tenant-ownership check below, same ordering
        // as every other run-starting endpoint: an
        // unauthorized call must not learn whether 'loadId' exists.
        if (await RunAuthorizationGate
                .CheckRunAsync(runAuthorizationHandler, tenantContext, RunChannel.OpenAIResponses, agentName, loadId, attributionContext, httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return OpenAICompatSupport.Error(
                StatusCodes.Status403Forbidden,
                authorizationProblem.ProblemDetails.Detail ?? "This run is not authorized.",
                type: TraconErrorTypes.RunNotAuthorized);
        }

        // 🚨 Ownership guards this run surface too: a Responses
        // call that names another user's conversation would otherwise replay
        // its whole history into the model. Inert while ownership is off.
        if (await SessionOwnershipGate
                .CheckRunSessionAsync(sessionOwnershipOptions, attributionContext, sessions, runs, loadId, httpContext, cancellationToken)
                .ConfigureAwait(false) is { } ownershipProblem)
        {
            return OpenAICompatSupport.Error(
                StatusCodes.Status403Forbidden,
                ownershipProblem.ProblemDetails.Detail ?? "This session is not available to the calling user.",
                type: TraconSessionOwnerRequiredException.SessionOwnerRequiredErrorType);
        }

        // 'conversation' and 'previous_response_id' are untrusted input. An id
        // that only another tenant holds is an unused id here: the first turn
        // opens a session under it in the caller's own tenant. The gate refuses
        // only a store that hands back another tenant's record.
        if (!await SessionTenantGate
                .MayUseAsync(sessions, loadId, tenantContext.TenantId, cancellationToken)
                .ConfigureAwait(false))
        {
            return OpenAICompatSupport.Error(
                StatusCodes.Status404NotFound,
                $"'{loadId}' was not found.",
                type: TraconErrorTypes.NotFoundError);
        }

        // 'data:' URIs embedded in the body (image_url, input_file) have
        // already been converted to DataContent by MAF; before being sent to
        // the agent they are each converted into an attachment so the chat
        // history stays small.
        if (await AttachmentIngestion.ReplaceEmbeddedDataAsync(
                runRequest.Messages,
                prefix,
                tenantContext.TenantId,
                saveId,
                actorResolver.Resolve(),
                attachmentStore,
                attachmentGuard,
                cancellationToken).ConfigureAwait(false) is { } ingestionError)
        {
            return OpenAICompatSupport.Error(StatusCodes.Status400BadRequest, ingestionError);
        }

        var session = await sessionStore
            .GetOrCreateSessionAsync(agent, new AgentSessionStoreKey(loadId), cancellationToken).ConfigureAwait(false);

        if (OpenAICompatSupport.ReadStreamFlag(body))
        {
            return new ResponsesStream(agent, sessionStore, runRequest, session, responseId, saveId, agentName);
        }

        try
        {
            var response = await agent
                .RunAsync(runRequest.Messages, session, runRequest.Options, cancellationToken)
                .ConfigureAwait(false);

            await sessionStore.SaveSessionAsync(agent, new AgentSessionStoreKey(saveId), session, cancellationToken).ConfigureAwait(false);

            // 🚨 Written from a copy that carries no tool exception: the framework writes a failed tool's
            // exception type and message into function_call_output (ResponsesToolFailureText).
            var answer = ResponsesToolFailureText.Redact(response);
            var responseJson = OpenAIResponses.WriteResponse(answer, responseId, runRequest.ConversationId);

            return Results.Json(
                PatchResponse(responseJson, answer.Messages, answer.FinishReason, agentName),
                statusCode: StatusCodes.Status200OK);
        }
        // 🚨 A provider timeout arrives as an OperationCanceledException while
        // nobody cancelled anything (HttpClient's own deadline). Without this
        // filter it skipped the 502 mapping below and the caller got a bare,
        // empty success. Same class as AgentEndpoints.
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (TraconSessionOwnerRequiredException ex)
        {
            // The sibling of AgentEndpoints' own 403 branch, for the same
            // reason: an ownership refusal the deployment configured is a
            // policy answer, not an upstream failure.
            return OpenAICompatSupport.Error(
                StatusCodes.Status403Forbidden,
                ex.Message,
                type: TraconSessionOwnerRequiredException.SessionOwnerRequiredErrorType);
        }
        catch (TraconSessionConflictException ex)
        {
            // 🚨 The sibling of AgentEndpoints' own 409 branch. Two concurrent
            // turns on the same conversation are a CLIENT-side race; a 502
            // would say "upstream is broken" and send the caller looking at
            // the model provider. The same reasoning written down for
            // the /api/agents path applies here unchanged, and this path had
            // been missed — exactly the sibling-path class the comment below
            // records for a different fix.
            return OpenAICompatSupport.Error(
                StatusCodes.Status409Conflict,
                ex.Message,
                type: TraconSessionConflictException.SessionConflictErrorType);
        }
        catch (TraconRunBudgetExceededException ex)
        {
            // Tracon's own policy, not an upstream failure: a 502 would send the caller to the provider. The
            // message names the setting to raise.
            return OpenAICompatSupport.Error(
                StatusCodes.Status422UnprocessableEntity,
                ex.Message,
                type: ex.ErrorType);
        }
        catch (TraconContentGuardException ex)
        {
            // The content could not be inspected. The guard's service is the broken part, not the model provider, so
            // not a 502; the same request can succeed once the guard answers again.
            return OpenAICompatSupport.Error(
                StatusCodes.Status503ServiceUnavailable,
                ex.Message,
                type: ex.ErrorType);
        }
        catch (TraconException ex) when (RunStopRefusal.Matches(ex))
        {
            // The run ended at a stop of its own (a loop criterion, a structured answer, the output limit, the provider's
            // filter): the provider answered, so a 502 would send the caller to the wrong system. The message is written
            // for the caller.
            return OpenAICompatSupport.Error(
                StatusCodes.Status422UnprocessableEntity,
                ex.Message,
                type: ex.ErrorType);
        }
        catch (Exception ex)
        {
            // the fix covered only the streaming
            // variant (ResponsesStream below); it MISSED this non-streaming
            // sibling path. A narrow 'when' filter (only TraconException/
            // InvalidOperationException/HttpRequestException) would let real
            // provider SDK exceptions (e.g. Anthropic's AnthropicApiException
            // derives DIRECTLY from Exception, NOT from HttpRequestException)
            // slip through uncaught and leak into ASP.NET Core's generic
            // handler, producing a bare 500. Nothing goes uncaught here.
            var correlationId = SafeErrorText.NewCorrelationId();

            httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Tracon.OpenAICompat")
                .LogError(ex, "Responses run for agent '{AgentName}' failed. (ref: {CorrelationId})", agentName, correlationId);

            return OpenAICompatSupport.Error(
                StatusCodes.Status502BadGateway,
                SafeErrorText.ForPersistence(ex, correlationId),
                type: TraconErrorTypes.UpstreamError);
        }
    }

    private static async ValueTask<string> KnownAgentsAsync(IAgentCatalog catalog, CancellationToken cancellationToken)
    {
        var descriptors = await catalog.ListAsync(cancellationToken).ConfigureAwait(false);

        return descriptors.Count == 0
            ? "The catalog has no agents."
            : $"Registered agents: {string.Join(", ", descriptors.Select(static descriptor => descriptor.Name))}.";
    }

    /// <summary>
    /// Patches the JSON MAF wrote: appends the tool calls pending approval and marks a cut-off or filtered
    /// answer <c>incomplete</c>, with ONE parse for both.
    /// </summary>
    /// <param name="responseJson">The body <c>OpenAIResponses.WriteResponse</c> wrote.</param>
    /// <param name="messages">The messages of the run's response.</param>
    /// <param name="finishReason">The finish reason of the answer's final model call.</param>
    /// <param name="model">The model name the answer carries: the agent the request selected.</param>
    /// <returns>The same body when there is nothing to patch; the patched body otherwise.</returns>
    /// <remarks>
    /// The status follows <see cref="OpenAICompatSupport.ToResponsesIncompleteReason"/> (see
    /// <see cref="ResponsesIncompleteness"/>). A response pending approval ended on its tool call, whose finish
    /// reason is never a cut-off, so it keeps <c>completed</c>.
    /// </remarks>
    private static JsonElement PatchResponse(JsonElement responseJson, IEnumerable<ChatMessage> messages, ChatFinishReason? finishReason, string model)
    {
        var pending = PendingApprovalCalls(messages);
        var incompleteReason = OpenAICompatSupport.ToResponsesIncompleteReason(finishReason);

        var root = JsonNode.Parse(responseJson.GetRawText())!.AsObject();
        var modelAdded = ResponsesIncompleteness.AddModel(root, model);

        if (pending is null && incompleteReason is null && !modelAdded)
        {
            return responseJson;
        }

        if (pending is not null)
        {
            AppendPendingApprovalOutputItems(root, pending);
        }

        if (incompleteReason is not null)
        {
            ResponsesIncompleteness.Mark(root, incompleteReason);
        }

        return JsonSerializer.SerializeToElement(root);
    }

    private static List<FunctionCallContent>? PendingApprovalCalls(IEnumerable<ChatMessage> messages)
    {
        List<FunctionCallContent>? pending = null;

        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                if (content is ToolApprovalRequestContent { ToolCall: FunctionCallContent call })
                {
                    (pending ??= []).Add(call);
                }
            }
        }

        return pending;
    }

    /// <summary>
    /// Appends tool calls pending approval to the <c>output</c> array as
    /// <c>function_call</c> items.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>OpenAIResponses.WriteResponse</c> (MAF,
    /// alpha package) does NOT recognize a <c>ToolApprovalRequestContent</c> —
    /// its conversion table only handles <c>FunctionCallContent</c>/
    /// <c>FunctionResultContent</c>/known text-like content (verified by
    /// decompiling <c>AgentResponseExtensions.ToItemContent</c>). A call
    /// pending approval was therefore SILENTLY dropped from <c>output</c>; all
    /// the caller saw was an empty array and <c>status: "completed"</c> — it
    /// had NO idea the call even existed. <c>Response</c>/
    /// <c>FunctionToolCallItemResource</c> are <c>internal</c> inside MAF, so
    /// a strongly-typed fix cannot be written; instead the already-produced
    /// JSON is patched to be BYTE-FOR-BYTE identical to the real OpenAI
    /// Responses API's documented <c>function_call</c> item schema
    /// (id/type/status/call_id/name/arguments). This is also the exact shape
    /// MAF produces for a NORMAL (non-approval) tool call — indistinguishable
    /// from the SDK's point of view from an ordinary pending function call,
    /// which is the correct behavior: the caller learns that the call exists.
    /// </para>
    /// <para>
    /// <strong>The caller cannot answer that call over this endpoint.</strong>
    /// Re-measured on 2026-12-21 (a probe that calls the helper), and read again on 2026-12-21 (decompiled: the helper
    /// did not change) against <c>Microsoft.Agents.AI.Hosting.OpenAI</c> 1.29.0-alpha.261207.1:
    /// <see cref="OpenAIResponses.ToAgentRunRequest"/>
    /// deserializes <em>every</em> item of the <c>input</c> array into its
    /// internal <c>Responses.Models.InputMessage</c>, which declares <c>role</c>
    /// and <c>content</c> as required. There is no polymorphic dispatch on the
    /// item's <c>type</c>, so a <c>function_call_output</c> (and a
    /// <c>function_call</c>) item still fails — the 1.18.0-alpha line began wrapping the
    /// parse error, so the type is now
    /// <c>ArgumentException: The request body could not be parsed as an OpenAI
    /// Responses request. (Parameter 'body')</c> where 1.16.0-alpha threw
    /// <c>JsonException</c>. The endpoint answers <c>400</c> either way, because
    /// the catch filter below lists both types. The tool-call
    /// round trip therefore exists on the <em>output</em> side only. To answer a
    /// pending call, use the management approval API
    /// (<c>POST /api/approvals/{id}/decide</c>).
    /// </para>
    /// <para>
    /// The <c>status</c> field is <em>not changed</em> by this step (still
    /// <c>"completed"</c>) — this is consistent with the value MAF uses for
    /// EVERY function_call item (whether the tool ACTUALLY ran or not), and
    /// the real OpenAI Responses API represents a pending function call this
    /// way too, not as "requires_action". Only the <c>output</c> array becomes
    /// complete.
    /// </para>
    /// </remarks>
    private static void AppendPendingApprovalOutputItems(JsonObject root, List<FunctionCallContent> pending)
    {
        var output = root["output"]?.AsArray() ?? [];
        root["output"] = output;

        foreach (var call in pending)
        {
            output.Add(new JsonObject
            {
                ["id"] = $"fc_{Guid.NewGuid():N}",
                ["type"] = "function_call",
                ["status"] = "completed",
                ["call_id"] = call.CallId,
                ["name"] = call.Name,
                ["arguments"] = JsonSerializer.Serialize(call.Arguments, OpenAICompatSupport.JsonOptions),
            });
        }
    }

    /// <summary>
    /// Writes the streaming response.
    /// </summary>
    /// <remarks>
    /// Frames are already produced in the full SSE format by
    /// <see cref="OpenAIResponses.WriteResponseStreamAsync"/> (<c>event:</c> +
    /// <c>data:</c> + a blank line); re-framing them would cause corruption,
    /// so they are written as is. The one exception is the closing frames of an
    /// answer the run says is incomplete (<see cref="ResponsesStreamRewriter"/>).
    /// </remarks>
    private sealed class ResponsesStream(
        AIAgent agent,
        AgentSessionStore sessionStore,
        OpenAIResponsesRunRequest request,
        AgentSession session,
        string responseId,
        string saveId,
        string model) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);

            var cancellationToken = httpContext.RequestAborted;
            var writer = await SseWriter.StartAsync(httpContext.Response, cancellationToken).ConfigureAwait(false);
            // Stops the writer's keep-alive loop before the response ends.
            await using var writerScope = writer.ConfigureAwait(false);

            try
            {
                // A harness loop hands over its final iteration only: the
                // client reads this stream as the answer, not as a draft forming.
                var updates = AgentAnswerStream.RunAsync(
                    agent,
                    request.Messages,
                    session,
                    request.Options,
                    cancellationToken);

                // MAF never reads the finish reason; the rewriter marks the closing frames of an incomplete
                // answer and passes every other frame through as the same string.
                var rewriter = new ResponsesStreamRewriter(model);

                // The rewriter sees the run's own updates; only what is written has the tool exceptions taken out.
                var frames = OpenAIResponses.WriteResponseStreamAsync(
                    ResponsesToolFailureText.Redact(rewriter.Observe(updates, cancellationToken), cancellationToken),
                    responseId,
                    request.ConversationId,
                    cancellationToken);

                await foreach (var frame in frames.ConfigureAwait(false))
                {
                    await writer.WriteRawAsync(rewriter.Patch(frame), cancellationToken).ConfigureAwait(false);
                }

                if (rewriter.MissedTerminalFrame)
                {
                    httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger("Tracon.OpenAICompat")
                        .LogWarning(
                            "Streaming Responses run {ResponseId} ended incomplete, but no response.completed frame was found to mark it; " +
                            "the stream says it completed. The framework's closing frames may have changed.",
                            responseId);
                }

                await sessionStore.SaveSessionAsync(agent, new AgentSessionStoreKey(saveId), session, cancellationToken).ConfigureAwait(false);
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
                // A narrow
                // exception filter would let real provider SDK exceptions slip
                // through and close the connection WITHOUT producing an 'error'
                // frame. Here EVERY exception turns into a frame.
                var correlationId = SafeErrorText.NewCorrelationId();

                httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("Tracon.OpenAICompat")
                    .LogError(ex, "Streaming Responses run {ResponseId} failed. (ref: {CorrelationId})", responseId, correlationId);

                var payload = JsonSerializer.Serialize(
                    new ResponsesStreamError("error", RunStopRefusal.StreamErrorType(ex), SafeErrorText.ForPersistence(ex, correlationId)),
                    OpenAICompatSupport.JsonOptions);

                await writer.WriteRawAsync($"event: error\ndata: {payload}\n\n", CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        // OpenAI's stream error event: 'code' is what a client switches on.
        private sealed record ResponsesStreamError(string Type, string Code, string Message);
    }
}
#pragma warning restore MAAI001
