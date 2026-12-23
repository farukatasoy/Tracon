using System.Text.RegularExpressions;

namespace Tracon;

/// <summary>
/// Validation for the <c>CustomType</c> string that qualifies a
/// <see cref="RunEventType.Custom"/> event.
/// </summary>
/// <remarks>
/// Repeats the <see cref="JobHandlerKeys"/> pattern: a namespaced, lowercase
/// ASCII string with a reserved prefix Tracon itself never emits, so a
/// future built-in custom type can never collide with a consumer's own.
/// </remarks>
public static partial class RunEventCustomTypes
{
    /// <summary>The prefix reserved for Tracon's own use.</summary>
    /// <remarks>
    /// A consumer's <c>CustomType</c> starting with this prefix is rejected
    /// at write time — not because Tracon ships a built-in custom type
    /// today, but so one could be added later without ever colliding with a
    /// consumer's own.
    /// </remarks>
    public const string ReservedPrefix = "tracon.";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the quota threshold
    /// notice a run's completion writes into its own event stream when its consumption
    /// crossed the threshold: the root run, or a child run of its call tree.
    /// </summary>
    /// <remarks>
    /// Falls under <see cref="ReservedPrefix"/>: a consumer cannot write an
    /// event under this type, so a client can trust that every event carrying
    /// it came from Tracon itself, not from the agent's own tool code.
    /// Off by default (<c>TraconQuotaOptions.PublishThresholdToRunStream</c>).
    /// </remarks>
    public const string QuotaThreshold = ReservedPrefix + "quota.threshold";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the notice a run writes when
    /// the model stopped a plain-text response at its output token limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The run does not fail: a partial text answer is still useful, so the run
    /// keeps its status and this event says the answer is incomplete. A structured
    /// (JSON) response cut off the same way fails its run with
    /// <see cref="RunErrorClass.OutputTruncated"/> instead, because a partial JSON
    /// document has no use.
    /// </para>
    /// <para>
    /// The payload carries the provider name, what cut the answer off
    /// (<c>cause</c>: <c>output_limit</c> or <c>context_window</c>) and, when the
    /// binding set one, the output token limit. It never carries the response text.
    /// Written only for the agent's own model calls, not for a side-channel call such
    /// as a context summarizer or a loop judge.
    /// </para>
    /// <para>
    /// The live stream of an agent run (<c>POST /api/agents/{name}/run</c> without
    /// <c>Idempotency-Key</c>) also carries this event, always: it arrives as a
    /// <c>custom</c> frame right before <c>done</c>, with the same data
    /// <c>GET /api/runs/{id}/events</c> serves. Each recorded event is one frame, so a
    /// harness loop whose iterations were cut sends more than one. No event is
    /// written, and no frame is sent, when run recording is off.
    /// </para>
    /// </remarks>
    public const string OutputTruncated = ReservedPrefix + "output.truncated";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the notice a run writes when the
    /// provider's content filter stopped the model in the middle of an answer that already
    /// has text.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The run does not fail: the partial answer is still useful, so the run keeps its
    /// status and this event says the answer is incomplete. A filtered answer whose final
    /// turn holds <strong>no</strong> content fails its run with
    /// <see cref="RunErrorClass.ContentFiltered"/> instead, because there is nothing to keep;
    /// what an earlier turn of the tool loop wrote does not count as the final turn's content.
    /// A structured (JSON) response filtered the same way gets this event too; whether
    /// the run then fails is still the structured-response validator's decision, as it is
    /// for any other response.
    /// </para>
    /// <para>
    /// The payload is a JSON object with <c>provider</c>, the provider of the agent's model
    /// binding (behind a fallback chain this is the binding's own provider, not necessarily
    /// the link that answered). It never carries the response text. The filter's own
    /// word (Anthropic <c>refusal</c>, Gemini <c>SAFETY</c>) is not in it: the provider
    /// adapters report every filter stop as the one common finish reason before Tracon sees
    /// it. Written only for the agent's own model calls, not for a side-channel call such
    /// as a context summarizer or a loop judge.
    /// </para>
    /// <para>
    /// The live stream of an agent run (<c>POST /api/agents/{name}/run</c> without
    /// <c>Idempotency-Key</c>) also carries this event, always: it arrives as a
    /// <c>custom</c> frame right before <c>done</c>, with the same data
    /// <c>GET /api/runs/{id}/events</c> serves, and the same list holds
    /// <see cref="OutputTruncated"/>. No event is written, and no frame is sent, when run
    /// recording is off. On <c>POST /v1/responses</c> the same stop makes the response
    /// <c>incomplete</c> with the reason <c>content_filter</c>.
    /// </para>
    /// </remarks>
    public const string OutputFiltered = ReservedPrefix + "output.filtered";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the event a run writes for model
    /// content that no other event type covers: a hosted tool call or result, a provider
    /// <c>ErrorContent</c>, generated or attached data, a file reference, and any content
    /// type Tracon does not know yet.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>Text</c> is a short summary such as <c>web_search call</c> or <c>error: rate_limited</c>. For a tool
    /// call or result, <c>ToolCallId</c> is the call's identity, also with payloads not recorded.
    /// The payload is a JSON object with a <c>type</c> key and metadata, plus one bounded text:
    /// <c>hosted_tool_call</c> and <c>hosted_tool_result</c> carry <c>tool</c>
    /// (<c>web_search</c>, <c>code_interpreter</c>, <c>image_generation</c> or
    /// <c>mcp_server</c>) and <c>callId</c>; <c>error</c> carries <c>errorCode</c> and
    /// <c>message</c>; <c>data</c> carries <c>mediaType</c> and <c>length</c> in bytes;
    /// <c>uri</c> carries <c>mediaType</c>; <c>hosted_file</c> and
    /// <c>hosted_vector_store</c> carry <c>id</c>; <c>input_request</c>, the input request that failed
    /// the run (<see cref="RunErrorClass.InputRequestUnsupported"/>), carries <c>clrType</c> and
    /// <c>requestId</c> (at most 256 characters); <c>unrecognized</c> carries
    /// <c>clrType</c>. It never carries the content itself: no data bytes, no address of
    /// a <c>uri</c> (a signed URL can hold a credential), no tool inputs or outputs. The one
    /// free text is the provider's <c>message</c> of an <c>error</c>, cut at 2 048 characters
    /// (and shorter when <c>MaxPayloadLength</c> needs it) so the JSON stays whole.
    /// </para>
    /// <para>
    /// Unlike <see cref="QuotaThreshold"/> and <see cref="OutputTruncated"/>, the payload
    /// follows <c>TraconRunRecordingOptions.RecordToolPayloads</c>: with it off the event
    /// stays and <c>Text</c> stays, but <c>Payload</c> is <see langword="null"/>. Plain
    /// model text and reasoning, tool calls and results, and usage and approval content
    /// keep their own events or accounting and never produce this event.
    /// </para>
    /// <para>
    /// The live stream of an agent run (<c>POST /api/agents/{name}/run</c> without
    /// <c>Idempotency-Key</c>) also carries this event, as a <c>custom</c> frame written the moment the
    /// run records it, with the same data <c>GET /api/runs/{id}/events</c> serves, so with
    /// <c>RecordToolPayloads</c> off the frame's <c>payload</c> is <see langword="null"/> too. An AG-UI
    /// stream carries it as a <c>CUSTOM</c> event named <c>&lt;prefix&gt;.content</c>. Only the run the
    /// request started sends it: a sub-agent's content stays in that sub-agent's own run record.
    /// </para>
    /// </remarks>
    public const string Content = ReservedPrefix + "content";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the event a run writes for each citation the
    /// model attached to its response: a web search or file search source, or a source a retrieval
    /// tool returned.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The payload is a JSON object with <c>type</c> (<c>citation</c>) and the keys the provider
    /// gave: <c>title</c>, <c>url</c>, <c>fileId</c>, <c>toolName</c>, <c>snippet</c> and the character
    /// span of the cited text (<c>start</c> and <c>end</c>). A key the provider left out is not in
    /// the payload. <c>title</c> and <c>snippet</c> are cut at 2 048 characters (and shorter when
    /// <c>MaxPayloadLength</c> needs it) so the JSON stays whole. <c>Text</c> is <c>citation</c> or
    /// <c>citation: &lt;toolName&gt;</c> and carries no title.
    /// </para>
    /// <para>
    /// <c>url</c> is the scheme and host (and a non-default port) of the source, never its path or
    /// query: a retrieval tool's citation can carry a signed address, the same reason a
    /// <c>uri</c> content event writes no address. <c>TraconRunRecordingOptions.RecordCitationUrls</c>
    /// turns the full address on. User information (<c>user:password@</c>) is never written. An
    /// address that is not an absolute <c>http</c> or <c>https</c> address is not written; the event
    /// still is.
    /// </para>
    /// <para>
    /// One event for each citation, however many updates of a stream show it. It does not depend on
    /// <c>RecordMessageDeltas</c>: a citation is not message text. Like <see cref="Content"/>, the
    /// payload follows <c>TraconRunRecordingOptions.RecordToolPayloads</c>: with it off the event stays
    /// and <c>Text</c> stays, but <c>Payload</c> is <see langword="null"/> (a title or a snippet can
    /// carry personal data).
    /// </para>
    /// <para>
    /// The live stream of an agent run (<c>POST /api/agents/{name}/run</c> without
    /// <c>Idempotency-Key</c>) also carries this event, as a <c>custom</c> frame written the moment the
    /// run records it, with the same data <c>GET /api/runs/{id}/events</c> serves. An AG-UI stream
    /// carries it as a <c>CUSTOM</c> event named <c>&lt;prefix&gt;.citation</c>. Only the run the request
    /// started sends it: a sub-agent's citation stays in that sub-agent's own run record.
    /// </para>
    /// </remarks>
    public const string Citation = ReservedPrefix + "citation";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the event a run writes for the first model
    /// request of the run: how many of the messages it sent came from each source.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The payload is a JSON object: <c>type</c> (<c>context</c>) and <c>sources</c>, a list of
    /// <c>{ "type", "id", "count" }</c> in a fixed order (by type, then by id). <c>type</c> is
    /// the source of the message as the framework names it: <c>External</c> (the caller's own
    /// messages), <c>ChatHistory</c> (the stored conversation) or <c>AIContextProvider</c> (a context
    /// provider such as conversation memory or a retrieval provider); <c>id</c> is the provider's
    /// identifier and is left out for a source that has none. A message with no source counts as
    /// <c>External</c>.
    /// </para>
    /// <para>
    /// It carries counts only, never a message or its length. It answers one question: how many
    /// messages did memory or retrieval add to what the model saw. One event for each run: the
    /// later model calls of the tool loop and the side-channel calls (a loop judge, the context
    /// summarizer) write none, and a child run writes its own. <c>Text</c> is
    /// <c>context: &lt;total&gt; messages</c>.
    /// </para>
    /// <para>
    /// The payload carries no user data, so like <see cref="OutputTruncated"/> it is written with
    /// <c>RecordToolPayloads</c> off.
    /// </para>
    /// <para>
    /// The live stream of an agent run (<c>POST /api/agents/{name}/run</c> without
    /// <c>Idempotency-Key</c>) also carries this event, as a <c>custom</c> frame written the moment the
    /// run records it, with the same data <c>GET /api/runs/{id}/events</c> serves. An AG-UI stream
    /// carries it as a <c>CUSTOM</c> event named <c>&lt;prefix&gt;.context</c>. Only the run the request
    /// started sends it: a sub-agent's event stays in that sub-agent's own run record.
    /// </para>
    /// </remarks>
    public const string Context = ReservedPrefix + "context";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the event a run writes when an MCP server reports the
    /// progress of a tool call that is still running.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>ToolName</c> and <c>ToolCallId</c> name the call. <c>Text</c> is
    /// <c>progress: &lt;progress&gt;/&lt;total&gt;</c>, or <c>progress: &lt;progress&gt;</c> when the server gave
    /// no total. The payload is a JSON object with <c>type</c> (<c>tool_progress</c>), <c>progress</c>,
    /// <c>total</c> (only when the server gave one) and <c>message</c> (only when the server gave one, cut at
    /// 2&#160;048 characters, and shorter when <c>MaxPayloadLength</c> needs it, so the JSON stays whole).
    /// </para>
    /// <para>
    /// The server is not trusted. A call writes at most <c>MaxEventsPerCall</c> events, no two closer than
    /// <c>MinInterval</c> (both on <c>McpToolProgressOptions</c>); of the values that arrive in between, the last
    /// one is written. A value that is not a finite number of zero or more, or that does not move past the one
    /// before it, is dropped, and a total that is not a finite number above zero is left out.
    /// </para>
    /// <para>
    /// With <c>RecordToolPayloads</c> off the payload is still written, because <c>progress</c> and
    /// <c>total</c> are numbers, but without <c>message</c>, which is the server's free text.
    /// </para>
    /// <para>
    /// The live stream of an agent run (<c>POST /api/agents/{name}/run</c> without
    /// <c>Idempotency-Key</c>) carries it as a <c>custom</c> frame while the call runs, with the same data
    /// <c>GET /api/runs/{id}/events</c> serves. An AG-UI stream carries it as a <c>CUSTOM</c> event named
    /// <c>&lt;prefix&gt;.tool.progress</c>. Only the run the request started sends it live. No event is
    /// written when run recording is off, when <c>McpToolProgressOptions.Enabled</c> is off, or for a tool
    /// called outside a run.
    /// </para>
    /// </remarks>
    public const string ToolProgress = ReservedPrefix + "tool.progress";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the event a workflow run writes for a
    /// <c>WorkflowEvent</c> that Tracon has no event type for, such as a custom event type
    /// an executor of a code workflow raises.
    /// </summary>
    /// <remarks>
    /// <c>Text</c> is the CLR type name of the event. The payload is a JSON object with
    /// <c>eventType</c> (the full type name), <c>executorId</c> when the event type derives
    /// from the framework's executor event, and <c>data</c>: the text of a string or chat
    /// message payload (cut at 2 048 characters), or only the type name of any other payload,
    /// never its <c>ToString()</c>. The payload follows
    /// <c>TraconRunRecordingOptions.RecordToolPayloads</c> like <see cref="Content"/>. A
    /// workflow run's stream sends the event as an <c>event</c> frame like every recorded
    /// event.
    /// </remarks>
    public const string WorkflowEvent = ReservedPrefix + "workflow.event";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the event a run writes when an MCP server asked
    /// the user for input in the middle of a tool call and Tracon answered the server with
    /// <c>decline</c> instead of asking the user.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The payload is a JSON object with <c>server</c> (the MCP server's name), <c>tool</c> (the
    /// qualified tool name) and <c>reason</c>: <c>no_run</c> (the request reached the client outside
    /// a tool call that is still running), <c>url_mode</c> (the server asked to open an address;
    /// Tracon asks only for form fields), <c>child_run</c> (an agent called by another agent cannot
    /// ask the user, the same as for approvals), <c>no_session</c> (the run has no <c>sessionId</c>,
    /// so the answer has nowhere to go; an OpenAI-compatible Chat Completions call and an MCP tool
    /// call never have one), <c>no_channel</c> (the run has a session, but the surface that started
    /// it cannot carry the answer: an A2A task, a Responses call with a conversation, a queued run),
    /// <c>no_termination</c> (the tool was not called by the function-invocation loop) or
    /// <c>mismatch</c> (the replayed call asked something other than the user was asked). It never
    /// carries the requested fields or any answer. Declining is a complete answer to the server; the
    /// server decides what the tool does next. A request that reaches the client outside any run
    /// (a server on the earlier protocol sends one that way) has no run to hold the event and is
    /// only logged.
    /// </para>
    /// </remarks>
    public const string ToolInputDeclined = ReservedPrefix + "tool.input.declined";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the notice a run records when the front end of an AG-UI request
    /// declared tools the agent does not carry as client-side tools.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An AG-UI front end sends all of its tools with every request. Tracon runs only the client-side tools that
    /// are registered in code and named in the agent's definition (<c>AddClientTool</c>); the schema comes from the
    /// code, never from the request. A declared tool outside that set is ignored, and this event says so: the model
    /// never saw it.
    /// </para>
    /// <para>
    /// The payload is a JSON object with <c>tools</c>, the ignored names, capped at 50 names of at most 128
    /// characters each. It never carries a schema or a description from the request.
    /// </para>
    /// </remarks>
    public const string AGUIToolsIgnored = ReservedPrefix + "agui.tools.ignored";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the notice a run records when the model asked for a tool that runs on the
    /// server and for a tool that runs on the client in one answer, and Tracon held the client call back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The tool loop stops at the first client call it meets and hands back every call of that answer unexecuted, so a server
    /// call that shared the answer would never run. Tracon takes the client call out of the answer: the loop runs the server
    /// call, and the model sees its result and may ask for the client call again. This event says that it happened, once for
    /// each call held back, so a run that ended without the client call can be told from a run in which the model never
    /// asked for it.
    /// </para>
    /// <para>
    /// The payload is a JSON object with <c>toolCallId</c>, the identifier the model gave the call, and <c>toolName</c>. It
    /// never carries the call's arguments. When the server call is one that waits for approval, the run ends at that approval
    /// and the held call does not run in that turn; the model asks for it again after the approval, or not at all.
    /// </para>
    /// </remarks>
    public const string ClientCallWithheld = ReservedPrefix + "client_call_withheld";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the event a run writes when a queued user
    /// message injected into the running turn is claimed by a model call.
    /// </summary>
    /// <remarks>
    /// The payload is a JSON object with <c>injectionId</c>, <c>length</c> (in characters), and
    /// <c>text</c> only when <c>Tracon:RunRecording:RecordRunInput</c> is enabled. With
    /// <c>RecordRunInput</c> off, the <c>text</c> property is omitted. The event is emitted once
    /// per claimed injection even when <c>RecordToolPayloads</c> is off.
    /// </remarks>
    public const string RunInjected = ReservedPrefix + "run.injected";

    /// <summary>
    /// The <see cref="RunEventType.Custom"/> type of the event a workflow run writes when the answer of one of its agent
    /// steps is incomplete: the model stopped at its output token limit or its context window, or the provider's content
    /// filter stopped it after it wrote text.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The step's own run writes <see cref="OutputTruncated"/> or <see cref="OutputFiltered"/>; this event says the same in
    /// the run of the workflow, where a consumer that follows only the workflow reads it. It does not fail the workflow, and
    /// the workflow's output can still be complete: a later step may rewrite what the cut step said. A cut or filtered answer
    /// that fails the step's run (a structured response, or a filtered answer with no content) fails the workflow instead,
    /// and no event of this type is written for that step.
    /// </para>
    /// <para>
    /// The manager of a Magentic workflow is not a step: the framework asks it for its plan and its final answer itself and
    /// keeps the text only, so a cut final answer is reported in the manager's own run and not here. A workflow run that is
    /// cancelled, or stopped by its time limit, before the super step of a step ends may not write that step's event.
    /// </para>
    /// <para>
    /// The payload is a JSON object with <c>executorId</c> and <c>reason</c>: <c>output_limit</c>, <c>context_window</c> or
    /// <c>content_filter</c>. <c>executorId</c> names the step the way the workflow's other events do: the node's name for an
    /// agent step of a chain or of a graph built in code, the framework's executor id for the agent of a pattern.
    /// <c>ToolName</c> carries the same value, as a workflow's <see cref="RunEventType.MessageDelta"/> events do. The payload
    /// never carries the answer text, so it is written with <c>RecordToolPayloads</c> off, and the event is written with
    /// <c>RecordMessageDeltas</c> off too.
    /// </para>
    /// <para>
    /// One event for each step answer that ended that way. The reason that counts is the last one the answer reported: an
    /// earlier turn of the step's tool loop does not count. A step that runs again (a loop in the graph, a turn of a group
    /// chat) is a step again. The stream of a workflow run sends it as an <c>event</c> frame, like every recorded event.
    /// </para>
    /// </remarks>
    public const string WorkflowStepIncomplete = ReservedPrefix + "workflow.step-incomplete";

    /// <summary>
    /// Checks whether <paramref name="customType"/> is a valid custom event
    /// type: 1-128 characters, lowercase ASCII letters, digits, <c>.</c>,
    /// <c>_</c>, or <c>-</c>, starting with a letter or digit.
    /// </summary>
    /// <param name="customType">The candidate type.</param>
    /// <returns><see langword="true"/> if the type is valid.</returns>
    /// <remarks>
    /// Uppercase letters are rejected, not normalized — the same reasoning as
    /// <see cref="JobHandlerKeys.IsValidKey"/>. A consumer that read back its
    /// own event compares the type ordinally, so allowing case variants would
    /// let <c>"Contoso.Preview"</c> and <c>"contoso.preview"</c> silently
    /// become two different types.
    /// </remarks>
    public static bool IsValidType(string? customType) => customType is not null && TypePattern().IsMatch(customType);

    /// <summary>
    /// Checks whether <paramref name="customType"/> falls inside the
    /// <see cref="ReservedPrefix"/> namespace.
    /// </summary>
    /// <param name="customType">The candidate type.</param>
    /// <returns><see langword="true"/> if the type is reserved for Tracon.</returns>
    public static bool IsReserved(string? customType)
        => customType is not null && customType.StartsWith(ReservedPrefix, StringComparison.Ordinal);

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,127}\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TypePattern();
}
