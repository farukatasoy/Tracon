using System.Text;
using System.Text.Json;
using AGUI.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Tracon;

/// <summary>
/// Maps what an AG-UI front end sends onto what a Tracon run takes: the new message, the answers to pending calls and
/// requests, the documents, and the tools the front end can run.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The server's history is the truth.</strong> An AG-UI front end sends the whole conversation with every request;
/// Tracon keeps the conversation itself, in the session. Only the messages after the LAST assistant message are new input:
/// the user's text and the results of the client-side tool calls that message made. Everything before it is already in the
/// session, and adding it again would show the model every earlier turn twice.
/// </para>
/// <para>
/// <strong>Nothing the request says reaches the model as a tool, an instruction or a schema.</strong> The tools a run can
/// call are the ones registered in code; <c>tools</c> only says which client-side tools this front end can run, and the schema is
/// the code's. System and developer messages are not read for the same reason: the agent's instructions are the agent's.
/// </para>
/// <para>
/// The one way a request reaches the instructions is the host's choice: with <c>AcceptForwardedParameters</c> on,
/// <c>forwardedProps.parameters</c> fills the placeholders the agent's own schema declares, and nothing else.
/// </para>
/// <para>
/// <c>context</c> and, with <c>AcceptState</c>, <c>state</c> are untrusted data: they reach the model as documents of that
/// turn alone, never as messages of the conversation (<see cref="TurnOnlyDocument"/>).
/// </para>
/// </remarks>
internal static class AGUIInputMapper
{
    /// <summary>The longest list of ignored tool names a run records.</summary>
    internal const int MaxIgnoredToolNames = 50;

    /// <summary>The longest ignored tool name a run records.</summary>
    internal const int MaxIgnoredToolNameLength = 128;

    /// <summary>The reason an approval carries when the user dismissed the interrupt without deciding.</summary>
    internal const string DismissedReason = "The user dismissed the approval request.";

    /// <summary>The property of <c>forwardedProps</c> that carries the run parameters.</summary>
    internal const string ForwardedParametersProperty = "parameters";

    /// <summary>The name of the document <c>state</c> becomes.</summary>
    internal const string StateDocumentName = "state";

    /// <summary>
    /// The most <c>context</c> items a request may carry: each becomes a document and a run event, so a byte limit alone
    /// would let a few bytes each make hundreds of thousands of them.
    /// </summary>
    internal const int MaxContextItems = 256;

    /// <summary>Refuses a request whose thread cannot be a session or whose lists carry a null element.</summary>
    /// <param name="input">The request body.</param>
    /// <returns>The refusal, or <see langword="null"/> when the request can be mapped.</returns>
    public static IResult? Validate(RunAgentInput input)
    {
        if (string.IsNullOrWhiteSpace(input.ThreadId))
        {
            return Results.Problem(
                title: "Thread required",
                detail: "'threadId' is required: the thread is the session the run belongs to.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        // The thread is the session, so its identity follows the one rule every surface that opens a session follows, and the
        // number is not written a second time here: a copy of it is a limit that drifts the day the first one moves.
        if (input.ThreadId.Length > SessionIdLimits.MaxLength)
        {
            return Results.Problem(
                title: "Thread identity too long",
                detail: $"'threadId' cannot exceed {SessionIdLimits.MaxLength} characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        // SQL Server ignores trailing spaces in a key, the other stores do not: a thread named with an edge space would be
        // one session on one store and another on the next (the same rule as the session id of the run endpoint).
        if (SessionIdLimits.HasEdgeWhitespace(input.ThreadId))
        {
            return Results.Problem(
                title: "Thread identity has surrounding whitespace",
                detail: "'threadId' cannot start or end with whitespace.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        // The protocol SDK's serializer does not reject a null list element, and the mapping below reads every element.
        // The management API refuses a null where its contract has none (RespectNullableAnnotations); so does this.
        foreach (var (name, hasNull) in new (string, bool)[]
                 {
                     ("messages", input.Messages?.Any(static message => message is null) == true),
                     ("tools", input.Tools?.Any(static tool => tool is null) == true),
                     ("context", input.Context?.Any(static context => context is null) == true),
                     ("resume", input.Resume?.Any(static entry => entry is null) == true),
                 })
        {
            if (hasNull)
            {
                return Results.Problem(
                    title: RequestBodyBinding.ProblemTitle,
                    detail: $"'{name}' cannot contain a null element.",
                    statusCode: StatusCodes.Status400BadRequest);
            }
        }

        return null;
    }

    /// <summary>Refuses a <c>context</c> or a <c>state</c> the endpoint does not take.</summary>
    /// <param name="input">The request body, already past <see cref="Validate"/>.</param>
    /// <param name="settings">The endpoint's settings.</param>
    /// <returns>The refusal, or <see langword="null"/>. No refusal quotes a value.</returns>
    public static IResult? CheckLimits(RunAgentInput input, AGUIEndpointSettings settings)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(settings);

        if (input.Context?.Count > MaxContextItems)
        {
            return Results.Problem(
                title: "Too many context items",
                detail: $"'context' cannot carry more than {MaxContextItems} items.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        long contextBytes = 0;

        foreach (var item in input.Context ?? [])
        {
            // Both texts reach the model: the description is the document's name.
            contextBytes += Encoding.UTF8.GetByteCount(item.Description ?? string.Empty)
                + Encoding.UTF8.GetByteCount(item.Value ?? string.Empty);
        }

        if (contextBytes > settings.MaxContextBytes)
        {
            return Results.Problem(
                title: "Context too large",
                detail: $"The descriptions and values of 'context' cannot exceed {settings.MaxContextBytes} bytes together.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (!settings.AcceptState || !HasState(input, out var state))
        {
            return null;
        }

        if (Encoding.UTF8.GetByteCount(state.GetRawText()) > settings.MaxStateBytes)
        {
            return Results.Problem(
                title: "State too large",
                detail: $"'state' cannot exceed {settings.MaxStateBytes} bytes.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        return IsText(state)
            ? null
            : Results.Problem(
                title: "Invalid state",
                detail: "A name or a value in 'state' is not valid text.",
                statusCode: StatusCodes.Status400BadRequest);
    }

    /// <summary>Tells whether the request carries a <c>state</c> that is not <see langword="null"/>.</summary>
    /// <param name="input">The request body.</param>
    /// <param name="state">The state.</param>
    /// <returns><see langword="true"/> when it does.</returns>
    public static bool HasState(RunAgentInput input, out JsonElement state)
    {
        ArgumentNullException.ThrowIfNull(input);

        state = input.State ?? default;

        return state.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    }

    // A lone surrogate escape is legal JSON syntax but not text; a model must not be handed it. The depth of the walk is
    // bounded by the deserializer's own limit.
    private static bool IsText(JsonElement element)
    {
        try
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    _ = element.GetString();

                    return true;

                case JsonValueKind.Array:
                    return element.EnumerateArray().All(IsText);

                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        _ = property.Name;

                        if (!IsText(property.Value))
                        {
                            return false;
                        }
                    }

                    return true;

                default:
                    return true;
            }
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the run parameters the front end supplied in <c>forwardedProps.parameters</c>.
    /// </summary>
    /// <param name="input">The request body.</param>
    /// <returns>The values, or the refusal of a shape that cannot be parameters.</returns>
    /// <remarks>
    /// <para>
    /// Only the <c>parameters</c> property is read; the rest of <c>forwardedProps</c> is the front end's own and is ignored,
    /// so the tenant, the session and the agent cannot come from here. A value that is not a JSON string is refused rather
    /// than converted: the run parameters are text, and a number that became <c>"1"</c> or an object that became its JSON
    /// would put something into the instructions the front end did not write. The refusal names the parameter and never
    /// quotes a value. The names and the values are checked against the agent's schema afterwards, by the same check the
    /// management API's run endpoint makes.
    /// </para>
    /// </remarks>
    public static ParameterMapping ReadParameters(RunAgentInput input)
    {
        if (input.ForwardedProperties is not { ValueKind: JsonValueKind.Object } forwarded ||
            !forwarded.TryGetProperty(ForwardedParametersProperty, out var supplied) ||
            supplied.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return ParameterMapping.None;
        }

        if (supplied.ValueKind != JsonValueKind.Object)
        {
            return ParameterMapping.Refused(
                $"'forwardedProps.{ForwardedParametersProperty}' must be an object whose values are strings.");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var parameter in supplied.EnumerateObject())
        {
            string name;
            string? value;

            try
            {
                name = parameter.Name;
                value = parameter.Value.ValueKind == JsonValueKind.String ? parameter.Value.GetString() : null;
            }
            catch (InvalidOperationException)
            {
                // A lone surrogate escape is legal JSON syntax but not text: the name or the value cannot be read as a string.
                return ParameterMapping.Refused(
                    $"A name or a value in 'forwardedProps.{ForwardedParametersProperty}' is not valid text.");
            }

            if (value is null)
            {
                return ParameterMapping.Refused(
                    $"The value of the parameter '{name}' in 'forwardedProps.{ForwardedParametersProperty}' must be a string.");
            }

            values[name] = value;
        }

        return values.Count == 0 ? ParameterMapping.None : ParameterMapping.Mapped(values);
    }

    /// <summary>Tells whether the request carries a message of the person or a tool result after the last assistant message.</summary>
    /// <param name="input">The request body.</param>
    /// <returns>
    /// <see langword="true"/> when there is one, whatever it holds: a message of images alone is new input the run endpoint would
    /// answer, and an opening request is a request that has none.
    /// </returns>
    public static bool HasNewMessages(RunAgentInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var messages = input.Messages ?? [];

        for (var index = messages.Count - 1; index >= 0; index--)
        {
            switch (messages[index])
            {
                case AGUIAssistantMessage:
                    return false;

                case AGUIUserMessage or AGUIToolMessage:
                    return true;

                default:
                    break;
            }
        }

        return false;
    }

    /// <summary>Reads the new input of the request: the message, the client-side tool results and the documents.</summary>
    /// <param name="input">The request body.</param>
    /// <param name="settings">The endpoint's settings.</param>
    /// <returns>The run request without the answers to approvals and requests for input.</returns>
    public static AgentRunRequest MapQueue(RunAgentInput input, AGUIEndpointSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var messages = input.Messages ?? [];

        var tailStart = 0;

        for (var index = messages.Count - 1; index >= 0; index--)
        {
            if (messages[index] is AGUIAssistantMessage)
            {
                tailStart = index + 1;

                break;
            }
        }

        var texts = new List<string>();
        var results = new List<ClientToolResult>();

        for (var index = tailStart; index < messages.Count; index++)
        {
            switch (messages[index])
            {
                case AGUIUserMessage user when TextOf(user.Content) is { Length: > 0 } text:
                    texts.Add(text);

                    break;

                case AGUIToolMessage { ToolCallId: { Length: > 0 } callId } tool:
                    results.Add(new ClientToolResult
                    {
                        CallId = callId,
                        Result = string.IsNullOrEmpty(tool.Error) ? TextOf(tool.Content) ?? string.Empty : null,
                        ErrorMessage = string.IsNullOrEmpty(tool.Error) ? null : tool.Error,
                    });

                    break;

                default:
                    // System, developer, activity and reasoning messages are the front end's own. The agent's
                    // instructions are the agent's.
                    break;
            }
        }

        // The front end sends its context and state again with every request, so each is the model's for this turn alone.
        var documents = (input.Context ?? [])
            .Where(static context => !string.IsNullOrWhiteSpace(context.Value))
            .Select(static context => new TurnOnlyDocument(
                new AgentRunDocument
                {
                    Name = string.IsNullOrWhiteSpace(context.Description) ? "context" : context.Description,
                    Content = context.Value,
                },
                Recorded: true))
            .ToList();

        if (settings.AcceptState && HasState(input, out var state))
        {
            // The state is the front end's: it is not stored on the server, the run's recorded input included.
            documents.Add(new TurnOnlyDocument(
                new AgentRunDocument { Name = StateDocumentName, Content = state.GetRawText() },
                Recorded: false));
        }

        return new AgentRunRequest
        {
            SessionId = input.ThreadId,
            Message = texts.Count == 0 ? null : string.Join("\n\n", texts),
            ToolResults = results,
            TurnOnlyDocuments = documents,
        };
    }

    /// <summary>
    /// Checks the tools the front end declared against the client-side tools the agent carries.
    /// </summary>
    /// <param name="agentName">The agent.</param>
    /// <param name="input">The request body.</param>
    /// <param name="version">
    /// The version of the definition the run takes: the experiment arm's, or <see langword="null"/> for the current one.
    /// The tools of the run are the tools of that version, not of the latest.
    /// </param>
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The refusal when the front end does not declare a client-side tool the agent carries, otherwise the declared names the
    /// agent does not carry.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The model sees a client-side tool because the agent's definition names it and the code registered it
    /// (<c>AddClientTool</c>), not because a request declared it: an AG-UI request cannot add a tool or change a schema.
    /// What the request decides is only whether this front end can RUN the tool. A tool the agent carries and the front end
    /// did not declare would reach the model and then wait for a result nobody can produce, and a run cannot hide a tool of
    /// its definition from the model, so the request is refused instead and names the missing tools.
    /// </para>
    /// <para>
    /// A declared tool the agent does not carry is ignored: a front end sends all of its tools with every request, and
    /// refusing it would break the common case. The run records the names.
    /// </para>
    /// </remarks>
    public static async ValueTask<ToolBoundary> CheckToolsAsync(
        string agentName,
        RunAgentInput input,
        int? version,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var services = httpContext.RequestServices;

        var descriptor = await AgentEndpoints
            .FindDescriptorAsync(services.GetRequiredService<IAgentCatalog>(), agentName, cancellationToken)
            .ConfigureAwait(false);

        // An unknown agent is answered 404 by the turn preparation that follows.
        if (descriptor is null)
        {
            return ToolBoundary.None;
        }

        var toolNames = descriptor.ToolNames;

        // The version comes from the source that serves the agent, which is not always the definition store.
        if (version is { } assigned &&
            await AgentEndpoints
                .FindDefinitionVersionAsync(services, agentName, assigned, cancellationToken)
                .ConfigureAwait(false) is { } pinned)
        {
            toolNames = pinned.ToolNames;
        }

        var carried = services.GetRequiredService<IToolRegistry>().List()
            .Where(tool => tool.RunsOnClient && toolNames.Contains(tool.Name, StringComparer.Ordinal))
            .Select(static tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);

        var declared = (input.Tools ?? [])
            .Select(static tool => tool.Name)
            .Where(static name => !string.IsNullOrEmpty(name))
            .ToHashSet(StringComparer.Ordinal);

        var missing = carried.Where(name => !declared.Contains(name)).Order(StringComparer.Ordinal).ToArray();

        if (missing.Length > 0)
        {
            return ToolBoundary.Refused(Results.Problem(
                title: "Client tools not declared",
                detail: $"Agent '{agentName}' carries client-side tools that run on the front end: " +
                        $"{string.Join(", ", missing.Select(static name => $"'{name}'"))}. Declare them in 'tools', " +
                        "or the model would call a tool nobody can run.",
                statusCode: StatusCodes.Status400BadRequest));
        }

        var ignored = declared.Where(name => !carried.Contains(name)).Order(StringComparer.Ordinal).ToArray();

        return ToolBoundary.Allowed(ignored);
    }

    /// <summary>
    /// Maps the <c>resume</c> entries onto approval decisions and tool input answers.
    /// </summary>
    /// <param name="input">The request body.</param>
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The decisions and answers, or the refusal.</returns>
    /// <remarks>
    /// An interrupt is answered by its identity alone, so the session says which kind it was: the tool approvals and the tool
    /// input requests it waits for are read from its history. An identity that is neither is refused, which is also what a
    /// second answer to an interrupt that was answered already is.
    /// </remarks>
    public static async ValueTask<ResumeMapping> MapResumeAsync(
        RunAgentInput input,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var resume = input.Resume ?? [];

        if (resume.Count == 0)
        {
            return ResumeMapping.None;
        }

        var pending = await PendingInterruptReader
            .ReadAsync(httpContext, input.ThreadId, cancellationToken)
            .ConfigureAwait(false);

        var approvals = new List<ToolApprovalDecision>();
        var answers = new List<ToolInputResponse>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in resume)
        {
            if (string.IsNullOrEmpty(entry.InterruptId))
            {
                return ResumeMapping.Refused("Every 'resume' entry needs an 'interruptId'.");
            }

            if (!seen.Add(entry.InterruptId))
            {
                return ResumeMapping.Refused($"The interrupt '{entry.InterruptId}' is answered more than once in this request.");
            }

            var cancelled = string.Equals(entry.Status, ResumeStatus.Cancelled, StringComparison.Ordinal);

            if (!cancelled && !string.Equals(entry.Status, ResumeStatus.Resolved, StringComparison.Ordinal))
            {
                return ResumeMapping.Refused(
                    $"The 'status' of the interrupt '{entry.InterruptId}' must be '{ResumeStatus.Resolved}' or '{ResumeStatus.Cancelled}'.");
            }

            if (pending.ApprovalRequestIds.Contains(entry.InterruptId))
            {
                if (cancelled)
                {
                    approvals.Add(new ToolApprovalDecision { RequestId = entry.InterruptId, Approved = false, Reason = DismissedReason });

                    continue;
                }

                if (ReadApproval(entry) is not { } decision)
                {
                    return ResumeMapping.Refused(
                        $"The answer to the approval '{entry.InterruptId}' must be an object with a boolean 'approved'; " +
                        "'reason' must be a string, and 'remember' and 'rememberArgumentsOnly' must be booleans when given.");
                }

                approvals.Add(decision);
            }
            else if (pending.InputRequestIds.Contains(entry.InterruptId))
            {
                if (cancelled)
                {
                    answers.Add(new ToolInputResponse { RequestId = entry.InterruptId, Action = ToolInputAction.Cancel });

                    continue;
                }

                if (entry.Payload is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined) })
                {
                    return ResumeMapping.Refused(
                        $"The answer to the request '{entry.InterruptId}' must be an object of the requested fields.");
                }

                answers.Add(new ToolInputResponse
                {
                    RequestId = entry.InterruptId,
                    Action = ToolInputAction.Accept,
                    Content = ReadFields(entry.Payload),
                });
            }
            else
            {
                return ResumeMapping.Refused(
                    $"There is no pending interrupt with id '{entry.InterruptId}' in this thread, or it was answered already.");
            }
        }

        return ResumeMapping.Mapped(approvals, answers);
    }

    /// <summary>
    /// Reads the answer to an approval; <see langword="null"/> when a field has the wrong type.
    /// </summary>
    /// <remarks>
    /// A flag that is present and not a boolean is refused, never read as <see langword="false"/>: a
    /// <c>"rememberArgumentsOnly": "true"</c> that became <see langword="false"/> would save a standing rule that covers
    /// EVERY call of the tool, where the caller asked for one bound to these arguments.
    /// </remarks>
    private static ToolApprovalDecision? ReadApproval(AGUIResume entry)
    {
        if (entry.Payload is not { ValueKind: JsonValueKind.Object } payload ||
            !payload.TryGetProperty("approved", out var approved) ||
            approved.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !TryReadText(payload, "reason", out var reason) ||
            !TryReadFlag(payload, "remember", out var remember) ||
            !TryReadFlag(payload, "rememberArgumentsOnly", out var rememberArgumentsOnly))
        {
            return null;
        }

        return new ToolApprovalDecision
        {
            RequestId = entry.InterruptId,
            Approved = approved.GetBoolean(),
            Reason = reason,
            Remember = remember,
            RememberArgumentsOnly = rememberArgumentsOnly,
        };
    }

    private static Dictionary<string, JsonElement>? ReadFields(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } fields)
        {
            return null;
        }

        var content = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        foreach (var field in fields.EnumerateObject())
        {
            content[field.Name] = field.Value.Clone();
        }

        return content;
    }

    private static bool TryReadText(JsonElement payload, string name, out string? value)
    {
        value = null;

        if (!payload.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString();

        return true;
    }

    private static bool TryReadFlag(JsonElement payload, string name, out bool value)
    {
        value = false;

        if (!payload.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        value = element.GetBoolean();

        return true;
    }

    private static string? TextOf(AGUIContent content)
    {
        if (content.IsText)
        {
            return content.Value as string;
        }

        // Only the text parts are read; an image, audio, video or document part has no meaning for a text run here.
        StringBuilder? text = null;

        foreach (var part in content)
        {
            if (part is AGUITextInputContent { Text: { Length: > 0 } partText })
            {
                (text ??= new StringBuilder()).Append(partText);
            }
        }

        return text?.ToString();
    }
}

/// <summary>The outcome of <see cref="AGUIInputMapper.ReadParameters"/>.</summary>
internal readonly struct ParameterMapping
{
    private ParameterMapping(IResult? problem, IReadOnlyDictionary<string, string>? values)
    {
        Problem = problem;
        Values = values;
    }

    /// <summary>Gets the outcome of a request that supplies no parameter.</summary>
    public static ParameterMapping None { get; } = new(null, null);

    /// <summary>Gets the refusal; <see langword="null"/> when the values were read.</summary>
    public IResult? Problem { get; }

    /// <summary>Gets the values the front end supplied; <see langword="null"/> when it supplied none.</summary>
    public IReadOnlyDictionary<string, string>? Values { get; }

    /// <summary>Creates the outcome of values that were read.</summary>
    /// <param name="values">The values.</param>
    /// <returns>The outcome.</returns>
    public static ParameterMapping Mapped(IReadOnlyDictionary<string, string> values) => new(null, values);

    /// <summary>Creates the outcome of a shape that cannot be parameters.</summary>
    /// <param name="detail">What is wrong with it.</param>
    /// <returns>The outcome.</returns>
    public static ParameterMapping Refused(string detail)
        => new(
            Results.Problem(title: "Invalid run parameters", detail: detail, statusCode: StatusCodes.Status400BadRequest),
            null);
}

/// <summary>The outcome of <see cref="AGUIInputMapper.CheckToolsAsync"/>.</summary>
internal readonly struct ToolBoundary
{
    private ToolBoundary(IResult? problem, IReadOnlyList<string> ignored)
    {
        Problem = problem;
        Ignored = ignored;
    }

    /// <summary>Gets the outcome of a request that declares nothing worth recording.</summary>
    public static ToolBoundary None { get; } = new(null, []);

    /// <summary>Gets the refusal; <see langword="null"/> when the request may run.</summary>
    public IResult? Problem { get; }

    /// <summary>Gets the declared tool names the agent does not carry as client-side tools.</summary>
    public IReadOnlyList<string> Ignored { get; }

    /// <summary>Creates the outcome of a request that may run.</summary>
    /// <param name="ignored">The declared names the agent does not carry.</param>
    /// <returns>The outcome.</returns>
    public static ToolBoundary Allowed(IReadOnlyList<string> ignored) => new(null, ignored);

    /// <summary>Creates the outcome of a refused request.</summary>
    /// <param name="problem">The refusal.</param>
    /// <returns>The outcome.</returns>
    public static ToolBoundary Refused(IResult problem) => new(problem, []);
}

/// <summary>The outcome of <see cref="AGUIInputMapper.MapResumeAsync"/>.</summary>
internal readonly struct ResumeMapping
{
    private ResumeMapping(IResult? problem, IReadOnlyList<ToolApprovalDecision> approvals, IReadOnlyList<ToolInputResponse> inputs)
    {
        Problem = problem;
        Approvals = approvals;
        Inputs = inputs;
    }

    /// <summary>Gets the outcome of a request that answers nothing.</summary>
    public static ResumeMapping None { get; } = new(null, [], []);

    /// <summary>Gets the refusal; <see langword="null"/> when the answers were mapped.</summary>
    public IResult? Problem { get; }

    /// <summary>Gets the approval decisions.</summary>
    public IReadOnlyList<ToolApprovalDecision> Approvals { get; }

    /// <summary>Gets the answers to requests for user input.</summary>
    public IReadOnlyList<ToolInputResponse> Inputs { get; }

    /// <summary>Creates the outcome of answers that were mapped.</summary>
    /// <param name="approvals">The approval decisions.</param>
    /// <param name="inputs">The answers to requests for input.</param>
    /// <returns>The outcome.</returns>
    public static ResumeMapping Mapped(IReadOnlyList<ToolApprovalDecision> approvals, IReadOnlyList<ToolInputResponse> inputs)
        => new(null, approvals, inputs);

    /// <summary>Creates the outcome of an answer that cannot be applied.</summary>
    /// <param name="detail">What is wrong with it.</param>
    /// <returns>The outcome.</returns>
    public static ResumeMapping Refused(string detail)
        => new(
            Results.Problem(title: "Invalid resume", detail: detail, statusCode: StatusCodes.Status400BadRequest),
            [],
            []);
}
