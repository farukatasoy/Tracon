namespace Tracon;

/// <summary>
/// Settings of the AG-UI endpoint connected by <c>MapTraconAGUI</c>.
/// </summary>
/// <remarks>
/// Access protection is not set here: the endpoint inherits it from <c>MapTracon</c>.
/// </remarks>
public sealed class TraconAGUIOptions
{
    /// <summary>
    /// Whether the front end may supply the values of the agent's run parameters in <c>forwardedProps.parameters</c>.
    /// Default <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Off, an AG-UI request cannot carry a parameter: <c>forwardedProps</c> is ignored, and an agent with a required
    /// parameter cannot be started from AG-UI. On, <c>forwardedProps.parameters</c> is a JSON object whose values are all
    /// strings, and it is checked exactly like the <c>parameters</c> of <c>POST /api/agents/{name}/run</c>: a name the
    /// agent's schema does not declare, a missing required value and a value over <c>MaxParameterValueLength</c> are each a
    /// <c>400</c>. A value that is not a string is a <c>400</c> as well. The values are recorded with the run, so a replay
    /// repeats them. Nothing else is read from <c>forwardedProps</c>: the tenant, the session and the agent are never taken
    /// from it.
    /// </para>
    /// <para>
    /// <strong>A value becomes part of the agent's instructions.</strong> The instructions are the trusted channel to the
    /// model, and the content guard does not read them. A browser that can set the value writes part of them. Turn this on
    /// when the host accepts that for its front end and keeps the schema narrow: declare only the parameters the front
    /// end needs, and keep the value short. A host that can produce the value on its own server should do that instead.
    /// </para>
    /// <para>
    /// Tracon's own log lines and the <c>RUN_ERROR</c> text carry the names of parameters, never their values. An error that
    /// a model provider returns can quote the instructions, and the server log then holds that text.
    /// </para>
    /// </remarks>
    public bool AcceptForwardedParameters { get; set; }

    /// <summary>
    /// The host's own code that decides the parameter values of an AG-UI run, on the server. Default <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Set, it replaces <see cref="AcceptForwardedParameters"/>: the endpoint calls it once per request, after the run gates
    /// and before the agent is resolved, with the agent, the thread, the caller and what the front end sent
    /// (<see cref="AGUIParameterRequest"/>). <strong>Only what it returns reaches the run.</strong> The front end's own values
    /// are an input of the resolver and enter the run only if the resolver returns them. A <see langword="null"/> or empty
    /// result runs the agent with its defaults.
    /// </para>
    /// <para>
    /// The values it returns are checked against the agent's schema and <c>MaxParameterValueLength</c> like any others, and are
    /// recorded with the run. A tool of the run reads them from <c>TraconRunContext.Current.Parameters</c> with the source
    /// <see cref="ParameterValueSource.Host"/>: they are the host's, not the browser's, so a tool may decide by them what a
    /// <see cref="ParameterValueSource.Client"/> value could never decide. A run that repeats them later (an approval resumed
    /// from the inbox, a replay) reads them as <see cref="ParameterValueSource.Client"/>: the source is not stored with the
    /// values.
    /// </para>
    /// <para>
    /// <strong>It fails closed.</strong> A resolver that throws ends the request with <c>500</c> and the error type
    /// <c>parameter_resolution_failed</c>, and no run starts. Nothing the front end sent, and no message of the exception, is
    /// in the answer. A resolver reads the tenant from <c>ITenantContext</c> itself, the same as a tool; it receives a
    /// cancellation token that is the request's.
    /// </para>
    /// <para>
    /// A resolver is called for every agent the endpoint serves. It tells them apart by <see cref="AGUIParameterRequest.AgentName"/>,
    /// which is how a host accepts values for one agent and none for another.
    /// </para>
    /// </remarks>
    public Func<AGUIParameterRequest, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>?>>? ResolveParameters { get; set; }

    /// <summary>
    /// The host's own code that decides the sentence an assistant says first in a new conversation, on the server. Default
    /// <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Set, a request that carries no new input (no user message, no tool result and no answer to an approval or a request
    /// for input) is an <strong>opening request</strong> and not a mistake. It passes the same gates as a run and resolves the
    /// agent the same way, with the parameters <see cref="ResolveParameters"/> or <see cref="AcceptForwardedParameters"/> decide.
    /// Then, when the thread has no history yet, the resolver is called once with the agent, the thread, the caller and what the
    /// front end sent. A non-blank text it returns is written to the thread's history as an assistant message, with no model
    /// call and no run, and is streamed back as <c>RUN_STARTED</c>, <c>TEXT_MESSAGE_START</c>, <c>TEXT_MESSAGE_CONTENT</c>,
    /// <c>TEXT_MESSAGE_END</c> and <c>RUN_FINISHED</c>. The agent's next turn reads it from the history, so it knows it has already
    /// greeted, and an evaluation of the conversation reads it as the first message.
    /// </para>
    /// <para>
    /// The greeting is said <strong>once</strong>: a thread that has any history, and a thread another request opened first, is
    /// answered with <c>RUN_STARTED</c> and <c>RUN_FINISHED</c> and nothing else, and the resolver is not called. A <see langword="null"/>
    /// or blank text says nothing in the same way. The text is the host's own: it is not screened by a content guard and it
    /// is never taken from the front end.
    /// </para>
    /// <para>
    /// <strong>It fails closed.</strong> A resolver that throws ends the request with <c>500</c> and the error type
    /// <c>greeting_resolution_failed</c>, and nothing is written. Without a resolver an opening request is the <c>400</c> it
    /// always was.
    /// </para>
    /// <example>
    /// <code>
    /// app.MapTraconAGUI("/tracon/agui", options =>
    ///     options.ResolveGreeting = (request, _) =&gt; ValueTask.FromResult&lt;string?&gt;(
    ///         $"Hello {request.User.Identity?.Name}! Are you ready to start?"));
    /// </code>
    /// </example>
    /// </remarks>
    public Func<AGUIParameterRequest, CancellationToken, ValueTask<string?>>? ResolveGreeting { get; set; }

    /// <summary>
    /// The host's own code that decides the <c>code</c> and the <c>message</c> of a <c>RUN_ERROR</c> event, on the server. Default
    /// <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unset, a <c>RUN_ERROR</c> carries an error code as its <c>code</c> (the exception's <see cref="TraconException.ErrorType"/>, or
    /// <see cref="TraconErrorTypes.InternalError"/> for any other exception, whose type stays in the log) and Tracon's text as its
    /// <c>message</c>. That
    /// text is written for an operator: a model provider failure names the provider binding and the fault type, and a content
    /// guard's refusal surrounds the guard's reason with Tracon's own English sentences. A host whose front end is used by people
    /// who should see neither sets this and writes the event itself: a stable code its front end branches on, and a message in
    /// the caller's language.
    /// </para>
    /// <para>
    /// The resolver is called once per failure that becomes a <c>RUN_ERROR</c>, after Tracon has logged the failure, with the
    /// agent, the thread, the run, the caller, the exception, its stable <see cref="AGUIRunErrorContext.ErrorType"/>, the log
    /// line's correlation reference and the default <c>code</c> and <c>message</c> (<see cref="AGUIRunErrorContext"/>). It
    /// receives the request's cancellation token. A refusal answered with a status code before the stream begins (a
    /// <c>400</c>, a <c>403</c>, a <c>429</c>) is not a <c>RUN_ERROR</c> and does not reach it. A content guard runs inside the
    /// run, so on this endpoint its refusal is always a <c>RUN_ERROR</c> and always reaches it.
    /// </para>
    /// <para>
    /// <strong>It cannot stop the event.</strong> A <see langword="null"/> result, and a blank <see cref="AGUIRunError.Code"/> or
    /// <see cref="AGUIRunError.Message"/>, keeps Tracon's value for that field. A resolver that throws is logged, and the event is
    /// written with Tracon's values: a failure is always told to the front end.
    /// </para>
    /// <example>
    /// <code>
    /// app.MapTraconAGUI("/tracon/agui", options =&gt;
    ///     options.ResolveRunError = (error, _) =&gt; ValueTask.FromResult&lt;AGUIRunError?&gt;(error.Exception switch
    ///     {
    ///         TraconContentBlockedException blocked =&gt; new AGUIRunError { Code = "content_blocked", Message = blocked.Reason },
    ///         _ when error.ErrorType == TraconErrorTypes.UpstreamError =&gt;
    ///             new AGUIRunError { Code = "model_unavailable", Message = "The assistant cannot answer right now." },
    ///         _ =&gt; null,
    ///     }));
    /// </code>
    /// </example>
    /// </remarks>
    public Func<AGUIRunErrorContext, CancellationToken, ValueTask<AGUIRunError?>>? ResolveRunError { get; set; }

    /// <summary>
    /// Whether the <c>state</c> of a request reaches the model, as a data document of that turn. Default
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Off, <c>state</c> is not used. On, a <c>state</c> that is not <see langword="null"/> becomes a document named
    /// <c>state</c>, wrapped like a <c>context</c> document and placed after the <c>context</c> documents, before the user's
    /// message. It is data, never an instruction, and the content guard reads it like the user's message. The wrapping is a
    /// convention, not a security guarantee: a model can still be steered by text inside a document.
    /// </para>
    /// <para>
    /// <strong>The state is not stored.</strong> The front end owns it and sends it with every request; it reaches the model
    /// for that turn alone. It is not written to the conversation history, to a canceled turn or to the run's recorded input:
    /// the run record holds its name, size and SHA-256. A replay and a run resumed from the approval inbox go without it. A
    /// trace store that records sensitive data (<c>Tracon:RunRecording:RecordSensitiveData</c>) records what the model was
    /// asked, the state among it.
    /// </para>
    /// <para>
    /// It needs run recording on (<c>Tracon:RunRecording:Enabled</c>) and an agent whose model calls go through Tracon's model
    /// pipeline (compiled from a definition, or a code agent whose chat client <c>IModelProviderRegistry</c> built). Otherwise a
    /// request with a <c>state</c> is a <c>400</c>.
    /// The document joins the agent's own turns only, not a model call that a context provider, a content guard, a response
    /// validator, a loop evaluator or a tool makes.
    /// A <c>state</c> larger than <see cref="MaxStateBytes"/>, or with a name or a value that is not text, is a <c>400</c>.
    /// </para>
    /// <example>
    /// <code>
    /// app.MapTraconAGUI("/tracon/agui", options =&gt;
    /// {
    ///     options.AcceptState = true;
    ///     options.StateSnapshotTools.Add("add_to_cart");
    ///     options.SendMessagesSnapshot = true;
    /// });
    /// </code>
    /// </example>
    /// </remarks>
    public bool AcceptState { get; set; }

    /// <summary>
    /// The largest <c>state</c> a request may carry, in UTF-8 bytes of its JSON text. Default 65536.
    /// </summary>
    /// <remarks>Read only when <see cref="AcceptState"/> is on. Must be at least 1.</remarks>
    public int MaxStateBytes { get; set; } = 65_536;

    /// <summary>
    /// The largest <c>context</c> a request may carry, in UTF-8 bytes: the descriptions and the values of all items together.
    /// Default 262144. A larger one, or more than 256 items, is a <c>400</c>.
    /// </summary>
    /// <remarks>This limit holds whether or not any other setting is on. Must be at least 1.</remarks>
    public int MaxContextBytes { get; set; } = 262_144;

    /// <summary>
    /// The tools registered in code whose result replaces the front end's state, as a <c>STATE_SNAPSHOT</c> event. Empty by
    /// default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The result of such a call is sent as <c>TOOL_CALL_RESULT</c> as always, then as <c>STATE_SNAPSHOT</c> when it is JSON
    /// (a returned object, or a string that holds JSON). The model reads the result the same way, and approval, audit and
    /// output trimming are unchanged. A result that is not JSON, a trimmed result, a failed call and a call of a client-side
    /// tool send no state event.
    /// </para>
    /// <para>
    /// A name cannot also be in <see cref="StateDeltaTools"/>, and cannot be a client-side tool.
    /// </para>
    /// </remarks>
    public ISet<string> StateSnapshotTools { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// The tools registered in code whose result changes the front end's state, as a <c>STATE_DELTA</c> event. Empty by
    /// default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The result of such a call must be a JSON Patch (RFC 6902): a JSON array of operations. It is sent as
    /// <c>STATE_DELTA</c> after the call's <c>TOOL_CALL_RESULT</c>. A result that is not an array of operations sends no state
    /// event. The rules of <see cref="StateSnapshotTools"/> hold as well.
    /// </para>
    /// </remarks>
    public ISet<string> StateDeltaTools { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Whether an opening request returns the thread's conversation as a <c>MESSAGES_SNAPSHOT</c> event, so a reloaded page
    /// shows it again. Default <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An opening request carries no new input: no user message, no tool result and no <c>resume</c>. It passes the same gates
    /// as a run, including the session ownership of the thread and the authorization handler's read access to the session.
    /// For a thread with a history the answer is <c>RUN_STARTED</c>, <c>MESSAGES_SNAPSHOT</c>, <c>RUN_FINISHED</c>; no run
    /// starts and no model is called.
    /// </para>
    /// <para>
    /// The snapshot holds the user's and the assistant's text, the tool calls and their results, and nothing else: no system or
    /// developer message, no <c>context</c> or <c>state</c> document, no context provider's message, no approval, reasoning,
    /// error or usage content, and no attachment. The registered content guards mask it as they mask the run record, and with
    /// <c>Tracon:RunRecording:RecordToolPayloads</c> off the arguments and results of tools are empty. It holds at most the
    /// last <see cref="MaxSnapshotMessages"/> messages, starting at a user message, and ends with an assistant message (an
    /// empty one when the last turn has no answer to show), so that only what follows is new input of the next request. A
    /// message without a stored identity is given <c>{prefix}-history-{position}</c>, the same on every read.
    /// </para>
    /// <para>
    /// A context provider's message is recognized by a mark Tracon puts on it. A conversation whose history does not keep it
    /// is not returned: a <c>ChatHistoryProvider</c> of your own, or an agent with its own model client that does not use
    /// Tracon's history provider. The request then answers with a <c>CUSTOM</c> event named
    /// <c>{prefix}.snapshot_unavailable</c>, and the server logs a warning.
    /// </para>
    /// <para>
    /// The thread identity is what names the conversation. With session ownership off, a caller who knows a thread's identity
    /// reads its history.
    /// </para>
    /// </remarks>
    public bool SendMessagesSnapshot { get; set; }

    /// <summary>
    /// The most messages a <c>MESSAGES_SNAPSHOT</c> holds. Default 200; from 1 to 1000.
    /// </summary>
    public int MaxSnapshotMessages { get; set; } = 200;
}
