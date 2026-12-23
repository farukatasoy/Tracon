namespace Tracon;

/// <summary>Base class for every error Tracon raises.</summary>
public class TraconException : Exception
{
    /// <summary>Creates a new error.</summary>
    public TraconException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    public TraconException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">
    /// The underlying error, or <see langword="null"/> when there is none to carry.
    /// </param>
    public TraconException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Gets the stable error type name written to the run record.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults to the full name of the exception type, so today's behaviour does
    /// not change. A derived type overrides this member when the record has to be
    /// machine readable — for example <see cref="TraconContentFilteredException"/>
    /// writes <c>content_filtered</c>. Reports and alert rules can rely on this
    /// stable name instead of an assembly name.
    /// </para>
    /// <para>
    /// The value is written to <c>RunError.Type</c> and <strong>carries no secret</strong>.
    /// </para>
    /// </remarks>
    public virtual string ErrorType => GetType().FullName ?? GetType().Name;
}

/// <summary>
/// Thrown when a model provider cuts the response short with its safety or
/// content filter.
/// </summary>
/// <remarks>
/// <para>
/// A filtered response usually arrives <strong>empty</strong>. Treating that as
/// "succeeded but empty" produces the hardest case to debug: the user sees a blank
/// answer and the record holds no trace. Tracon records it as an explicit
/// failure instead — <c>RunError.Type</c> becomes <c>content_filtered</c>.
/// "Empty" is judged on the turn that ends the run: a tool call or text an earlier turn
/// of the tool loop produced does not make a filtered, empty final turn an answer.
/// A filtered response whose final turn already has text is not an error: the partial answer is
/// kept and the run records a <see cref="RunEventCustomTypes.OutputFiltered"/> event.
/// </para>
/// <para>
/// Detection lives in a shared <c>IChatClient</c> decorator inside
/// <c>Tracon.Core</c>, not inside the provider packages, so every provider
/// gets the same behaviour.
/// </para>
/// </remarks>
public sealed class TraconContentFilteredException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string ContentFilteredErrorType = TraconErrorTypes.ContentFiltered;

    /// <summary>Creates a new error.</summary>
    public TraconContentFilteredException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    public TraconContentFilteredException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconContentFilteredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the provider that filtered the response, or <see langword="null"/> when unknown.</summary>
    public string? ProviderName { get; init; }

    /// <summary>
    /// Gets the finish reason that stopped the response: <c>content_filter</c>, the common reason
    /// every provider adapter reports for a filter stop. The provider's own word (Anthropic
    /// <c>refusal</c>, Gemini <c>SAFETY</c>) is not kept. <strong>Carries no secret.</strong>
    /// </summary>
    public string? FinishReason { get; init; }

    /// <inheritdoc />
    public override string ErrorType => ContentFilteredErrorType;
}

/// <summary>
/// Thrown when an <see cref="IContentGuard"/> blocks content.
/// </summary>
/// <remarks>
/// <para>
/// This is separate from <see cref="TraconContentFilteredException"/> and must
/// stay separate: that one reports that the <em>provider</em> cut the response,
/// this one reports that Tracon's own policy did not let the content through.
/// Writing both to the same stable identity would cost the operator the difference
/// between "the model refused" and "we refused".
/// </para>
/// <para>
/// Neither the message nor the fields <strong>carry the blocked content</strong>.
/// The message can reach the client in a <c>422</c> body; putting sensitive text
/// there would spread the problem.
/// </para>
/// </remarks>
public sealed class TraconContentBlockedException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string ContentBlockedErrorType = TraconErrorTypes.ContentBlocked;

    /// <summary>Creates a new error.</summary>
    public TraconContentBlockedException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. MUST NOT carry the blocked text.</param>
    public TraconContentBlockedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. MUST NOT carry the blocked text.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconContentBlockedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the name of the guard that made the decision.</summary>
    public string? GuardName { get; init; }

    /// <summary>Gets the matched rule name, or <see langword="null"/> when the guard reports none.</summary>
    public string? RuleName { get; init; }

    /// <summary>
    /// Gets the guard's own explanation of the decision (<see cref="ContentGuardResult.Reason"/>), or <see langword="null"/>
    /// when the guard reports none.
    /// </summary>
    /// <remarks>
    /// It is the guard's text, written for the caller in whatever language the guard chose, and it is also inside
    /// <see cref="Exception.Message"/> between Tracon's own sentences. A front end that shows the reason alone reads it here,
    /// or in the <c>reason</c> field of the <c>422</c> body. Like the message, it never carries the blocked content unless the
    /// guard put it there.
    /// </remarks>
    public string? Reason { get; init; }

    /// <summary>Gets the direction that was inspected.</summary>
    public ContentGuardDirection Direction { get; init; }

    /// <inheritdoc />
    public override string ErrorType => ContentBlockedErrorType;
}

/// <summary>
/// Thrown when a content guard could not inspect content: its service failed or did not answer, or the guard
/// itself threw.
/// </summary>
/// <remarks>
/// <para>
/// Content that no guard finished reading is not let through, so the call fails. This is not a block
/// (<see cref="TraconContentBlockedException"/>): no guard decided anything about the content. It is also not a
/// failure of the model provider, so the fallback chain of the model binding does not try its next link: every
/// link asks the same guard.
/// </para>
/// <para>
/// The run fails with error type <c>content_guard_failed</c>, classified as
/// <see cref="RunErrorClass.ContentGuardFailed"/>. A workflow node retry and the job queue treat it as
/// transient. A non-streaming run endpoint answers <c>503</c>.
/// </para>
/// <para>
/// The message names the guard. It carries the message of the guard's own exception only when that exception is
/// a <see cref="TraconException"/>, whose message is written for a run record. Any other exception can quote the
/// content the guard was reading, so its message is left out. On an error Tracon raises,
/// <see cref="Exception.InnerException"/> stands in for what the guard threw: it names its type and keeps its
/// stack trace, and has none of its text, because an error tracker or a structured logger writes the message of
/// every inner exception. A guard that needs that text writes it to its own log.
/// </para>
/// </remarks>
public sealed class TraconContentGuardException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string ContentGuardFailedErrorType = TraconErrorTypes.ContentGuardFailed;

    /// <summary>Creates a new error.</summary>
    public TraconContentGuardException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. Must not carry the content the guard was reading.</param>
    public TraconContentGuardException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. Must not carry the content the guard was reading.</param>
    /// <param name="innerException">The underlying error. Must not carry that content either.</param>
    public TraconContentGuardException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the name of the guard that could not inspect the content.</summary>
    public string? GuardName { get; init; }

    /// <summary>
    /// The exception the guard threw, for Tracon's own retry decisions. <see cref="Exception.InnerException"/> is
    /// a stand-in without its text, and nothing outside Tracon reaches the original.
    /// </summary>
    internal Exception? Original { get; init; }

    /// <inheritdoc />
    public override string ErrorType => ContentGuardFailedErrorType;
}

/// <summary>
/// Thrown when an agent definition cannot be turned into a runnable agent.
/// </summary>
/// <remarks>
/// The most common cause is a tool name in the definition that is not registered
/// in code. That case is never skipped silently — an agent running with an unknown
/// tool is an agent that does not do what the user expects.
/// </remarks>
public sealed class TraconCompilationException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string CompilationFailedErrorType = TraconErrorTypes.CompilationFailed;

    /// <summary>Creates a new compilation error.</summary>
    public TraconCompilationException()
    {
    }

    /// <summary>Creates a new compilation error.</summary>
    /// <param name="message">The error message.</param>
    public TraconCompilationException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new compilation error.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconCompilationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the name of the agent that failed to compile.</summary>
    public string? AgentName { get; init; }

    /// <inheritdoc />
    public override string ErrorType => CompilationFailedErrorType;
}

/// <summary>
/// Thrown when the circuit breaker has temporarily taken a model provider out of
/// service.
/// </summary>
/// <remarks>
/// Thrown while the circuit is <c>Open</c>; <strong>no request reaches the
/// provider</strong>. The circuit opens once consecutive failures pass
/// <c>FailureThreshold</c>, and moves to half-open for a single trial after
/// <c>BreakDuration</c>.
/// </remarks>
public sealed class TraconProviderUnavailableException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string ProviderUnavailableErrorType = TraconErrorTypes.ProviderUnavailable;

    /// <summary>Creates a new error.</summary>
    public TraconProviderUnavailableException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    public TraconProviderUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconProviderUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the name of the provider whose circuit is open.</summary>
    public string? ProviderName { get; init; }

    /// <summary>Gets the time at which the circuit goes half-open and is retried.</summary>
    public DateTimeOffset? RetryAfter { get; init; }

    /// <inheritdoc />
    public override string ErrorType => ProviderUnavailableErrorType;
}

/// <summary>
/// Thrown when a tool call does not settle within its configured timeout.
/// </summary>
/// <remarks>
/// <para>
/// Thrown by the wrapper installed in the tool registry, never by the tool body
/// itself. Microsoft Agent Framework's function-invoking client catches it and
/// turns it into a tool result carrying the error — the run is
/// <strong>not</strong> dropped, and the model sees a tool failure and can
/// continue the turn.
/// </para>
/// <para>
/// <see cref="CancellationToken"/> is cooperative. A tool body that never
/// reads its token is not forcibly stopped by this timeout — only the
/// <em>wait</em> for it is cut short. The underlying work keeps running in the
/// background until it finishes on its own; this is a documented limit, not a
/// bug.
/// </para>
/// </remarks>
public sealed class TraconToolTimeoutException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string ToolTimeoutErrorType = TraconErrorTypes.ToolTimeout;

    /// <summary>Creates a new error.</summary>
    public TraconToolTimeoutException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    public TraconToolTimeoutException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconToolTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the name of the tool that timed out.</summary>
    public string? ToolName { get; init; }

    /// <summary>Gets the timeout that elapsed.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <inheritdoc />
    public override string ErrorType => ToolTimeoutErrorType;
}

/// <summary>
/// Thrown when an agent step of a workflow, or the reviewer agent of an agent's loop, does not answer
/// within the sub-agent wait limit.
/// </summary>
/// <remarks>
/// <para>
/// The limit is <c>Tracon:AgentGraph:ChildDeadline</c>, with
/// <c>Tracon:AgentGraph:WaitTimeout</c> as the hard cutoff for an agent that
/// ignores its cancellation token. A node that sets its own
/// <see cref="WorkflowNodeReference.Timeout"/> replaces both for that step: the
/// timeout, and the timeout plus 30 seconds as the hard cutoff. The exception
/// fails the step, so the workflow run ends <c>Failed</c> and no later node runs. A loop's
/// reviewer agent has no node of its own: it takes the limits of the agent's own
/// <see cref="AgentDefinition.SubAgents"/> or the installation's, and the exception fails the run that runs the loop.
/// </para>
/// <para>
/// An agent called as a TOOL by another agent hits the same limit without this
/// exception: there the limit comes back as a tool result the calling model
/// can act on. A workflow step has no model reading its output — the next node
/// would take the limit's text as the step's content — so a workflow fails
/// instead.
/// </para>
/// </remarks>
public sealed class TraconChildRunTimeoutException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string ChildRunTimeoutErrorType = TraconErrorTypes.ChildRunTimeout;

    /// <summary>Creates a new error.</summary>
    public TraconChildRunTimeoutException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    public TraconChildRunTimeoutException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconChildRunTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the name of the agent that did not answer in time.</summary>
    public string? AgentName { get; init; }

    /// <summary>Gets the wait limit that elapsed.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <inheritdoc />
    public override string ErrorType => ChildRunTimeoutErrorType;
}

/// <summary>
/// Thrown when a function node of a workflow does not return within its timeout.
/// </summary>
/// <remarks>
/// <para>
/// The timeout is the node's own (<see cref="WorkflowNodeReference.Timeout"/>), or the
/// one its function was registered with. When it elapses, the token the function's
/// handler was given is cancelled and the run stops waiting: the exception fails the
/// node, so the workflow run ends <c>Failed</c> and no later node runs.
/// </para>
/// <para>
/// A cancellation of the run itself is not this exception: a run that its caller
/// cancels, or that reaches its own deadline (<c>Tracon:Workflows:RunTimeout</c>),
/// ends <c>Canceled</c> while the node is still running, whatever the node's timeout
/// is.
/// </para>
/// </remarks>
public sealed class TraconWorkflowFunctionTimeoutException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string WorkflowFunctionTimeoutErrorType = TraconErrorTypes.WorkflowFunctionTimeout;

    /// <summary>Creates a new error.</summary>
    public TraconWorkflowFunctionTimeoutException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    public TraconWorkflowFunctionTimeoutException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconWorkflowFunctionTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the name of the function that did not return in time.</summary>
    public string? FunctionName { get; init; }

    /// <summary>Gets the timeout that elapsed.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <inheritdoc />
    public override string ErrorType => WorkflowFunctionTimeoutErrorType;
}

/// <summary>
/// Thrown for the losing request when two turns of the same session meet at the save: two concurrent first requests for
/// a NEW session id, or two turns that read the same version of an existing session.
/// </summary>
/// <remarks>
/// <para>
/// while creating a new session,
/// <c>AgentSessionManager.GetOrCreateSessionAsync</c> attempts an atomic insert
/// through <c>ISessionStore.TryCreateAsync</c>. When a concurrent second request
/// for the same id loses that attempt, it cannot know whether the winner's chat
/// history provider has produced its conversation id yet — that id is produced
/// only while the winner's FIRST turn runs. Had the loser run its own turn anyway,
/// it would have produced its OWN conversation id and the following save would have
/// silently overwritten the winner's state; that was the actual defect. So the loser
/// gets an explicit conflict error instead; a retry takes the normal (race-free)
/// path and finds the winner's record ALREADY in place.
/// </para>
/// <para>
/// A later save of an existing session is guarded the same way: it is refused when another turn advanced the
/// record's version. The refusal does not undo the losing turn. A SQL history provider writes a turn's messages to the
/// conversation when the turn ends, before the save, so the losing turn's messages are already in the conversation
/// the next turn reads; a retry sends the user's message again into a conversation that holds it.
/// </para>
/// </remarks>
public sealed class TraconSessionConflictException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string SessionConflictErrorType = TraconErrorTypes.SessionConflict;

    /// <summary>Creates a new error.</summary>
    public TraconSessionConflictException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    public TraconSessionConflictException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconSessionConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the id of the conflicting session.</summary>
    public string? SessionId { get; init; }

    /// <inheritdoc />
    public override string ErrorType => SessionConflictErrorType;
}

/// <summary>
/// Thrown when an external caller (over MCP or A2A) asked to invoke an agent from
/// the catalog and the call was refused because it crosses a boundary.
/// </summary>
/// <remarks>
/// The most common cause is an external caller trying to open an agent that carries
/// a tool requiring approval. An external caller is not an agent and cannot answer
/// an approval request — the same rule, applied a second time. Over A2A the caller receives
/// the text of this error as a JSON-RPC error and the exception itself is its inner exception;
/// over MCP the same text is a tool error.
/// </remarks>
public sealed class TraconExternalCallException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string ExternalCallRejectedErrorType = TraconErrorTypes.ExternalCallRejected;

    /// <summary>Creates a new error.</summary>
    public TraconExternalCallException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    public TraconExternalCallException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconExternalCallException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the agent the caller asked for.</summary>
    public required string AgentName { get; init; }

    /// <summary>Gets the protocol the call arrived on: <c>mcp</c> or <c>a2a</c>.</summary>
    public required string Protocol { get; init; }

    /// <inheritdoc />
    public override string ErrorType => ExternalCallRejectedErrorType;
}

/// <summary>
/// Thrown when a run's response fails structured output validation.
/// </summary>
/// <remarks>
/// <para>
/// Thrown by the innermost <see cref="IAgentDecorator"/> in the compiled agent's
/// wrapper chain (<c>Order = 30</c>) — closest to the model call, so telemetry
/// and run recording (the outer decorators) both see it exactly like any other
/// run-ending error.
/// </para>
/// <para>
/// The message is either Tracon's own well-formedness reason (the response
/// was empty or not valid JSON) or the reason an
/// <see cref="IStructuredResponseValidator"/> returned through
/// <see cref="StructuredResponseValidationResult.Invalid(string)"/>. Neither
/// source ever carries the model's raw response text.
/// </para>
/// </remarks>
public sealed class TraconStructuredResponseException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string StructuredResponseInvalidErrorType = TraconErrorTypes.StructuredResponseInvalid;

    /// <summary>Creates a new error.</summary>
    public TraconStructuredResponseException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. Must not carry the response text.</param>
    public TraconStructuredResponseException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. Must not carry the response text.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconStructuredResponseException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <inheritdoc />
    public override string ErrorType => StructuredResponseInvalidErrorType;
}

/// <summary>
/// Thrown when a harness loop reaches its iteration ceiling while a criterion still
/// asks for another iteration, and its <see cref="LoopSettings.OnExhausted"/> is
/// <see cref="LoopOutcome.FailRun"/>.
/// </summary>
/// <remarks>
/// <para>
/// The run fails with error type <c>loop_unsatisfied</c>, classified as
/// <see cref="RunErrorClass.LoopUnsatisfied"/>. A workflow that runs the agent stops
/// at that node: the response no criterion accepted does not reach the next one.
/// </para>
/// <para>
/// The message names the agent, the number of iterations and the kind of the
/// criterion that was not satisfied. It never carries the model's response or the
/// criterion's feedback: both are free-form text written for the model, and the
/// error is stored with the run and shown to clients.
/// </para>
/// </remarks>
public sealed class TraconLoopUnsatisfiedException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string LoopUnsatisfiedErrorType = TraconErrorTypes.LoopUnsatisfied;

    /// <summary>Creates a new error.</summary>
    public TraconLoopUnsatisfiedException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. Must not carry the response or the feedback text.</param>
    public TraconLoopUnsatisfiedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. Must not carry the response or the feedback text.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconLoopUnsatisfiedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the name of the agent whose loop was not satisfied.</summary>
    public string? AgentName { get; init; }

    /// <summary>Gets the number of iterations the loop ran.</summary>
    public int Iterations { get; init; }

    /// <summary>Gets the kind of the criterion that still asked for another iteration.</summary>
    public string? UnsatisfiedCriterion { get; init; }

    /// <inheritdoc />
    public override string ErrorType => LoopUnsatisfiedErrorType;
}

/// <summary>
/// Thrown when the model stops at its output token limit before a structured
/// (JSON) response is complete.
/// </summary>
/// <remarks>
/// <para>
/// The run fails with error type <c>output_truncated</c>, classified as
/// <see cref="RunErrorClass.OutputTruncated"/>. A cut-off JSON document cannot be
/// parsed, and asking the model again with the same limit cuts it off again, so
/// no structured-response repair turn runs. Raise
/// <see cref="ModelBinding.MaxOutputTokens"/> instead.
/// </para>
/// <para>
/// Detection lives in the same shared <c>IChatClient</c> decorator that detects a
/// provider's content filter, so every provider that reports
/// <c>ChatFinishReason.Length</c> gets the same behaviour. A plain-text response
/// cut off the same way does not throw this exception; its run records a
/// <see cref="RunEventCustomTypes.OutputTruncated"/> event instead.
/// </para>
/// <para>
/// The message names the provider and the limit. It never carries the response text.
/// </para>
/// </remarks>
public sealed class TraconOutputTruncatedException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string OutputTruncatedErrorType = TraconErrorTypes.OutputTruncated;

    /// <summary>Creates a new error.</summary>
    public TraconOutputTruncatedException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. Must not carry the response text.</param>
    public TraconOutputTruncatedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. Must not carry the response text.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconOutputTruncatedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the provider whose model stopped at the limit, or <see langword="null"/> when unknown.</summary>
    public string? ProviderName { get; init; }

    /// <summary>
    /// Gets the output token limit the request set, or <see langword="null"/> when the
    /// binding set none and the provider applied its own default.
    /// </summary>
    public int? MaxOutputTokens { get; init; }

    /// <inheritdoc />
    public override string ErrorType => OutputTruncatedErrorType;
}

/// <summary>
/// Thrown when session ownership is on, a session write needs an owner, and no
/// authenticated identity could be resolved to be that owner.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Fail-closed.</strong> With
/// <see cref="TraconSessionOwnershipOptions.Enabled"/> on and
/// <see cref="TraconSessionOwnershipOptions.RequireAuthenticatedOwner"/>
/// left at its default, a session is never OPENED without an owner: an
/// ownerless row would be invisible to every owner-filtered listing from that
/// moment on, so the caller would have written a session they can never read
/// back. Rejecting the write is the honest answer; writing the row and hiding
/// it is not.
/// </para>
/// <para>
/// This is the one place where attribution stops being bookkeeping.
/// <see cref="IRunAttributionContext"/> promises that its own failure never
/// stops a run — an unresolved user costs a NULL column and nothing else. With
/// ownership on, the SAME value becomes an authorization input, and its
/// absence rejects the write instead. Same service, two contract strengths;
/// the option is what moves between them.
/// </para>
/// <para>
/// Over HTTP this surfaces as <c>403</c>, not <c>500</c>: it is a policy
/// decision the deployment asked for, not a fault. It is also not <c>401</c> —
/// the caller may be perfectly well authenticated for the endpoint's own role
/// policy and still carry no identity the attribution pipeline can name.
/// </para>
/// </remarks>
public sealed class TraconSessionOwnerRequiredException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string SessionOwnerRequiredErrorType = TraconErrorTypes.SessionOwnerRequired;

    /// <summary>Creates a new error.</summary>
    public TraconSessionOwnerRequiredException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    public TraconSessionOwnerRequiredException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconSessionOwnerRequiredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the id of the session that could not be given an owner.</summary>
    public string? SessionId { get; init; }

    /// <inheritdoc />
    public override string ErrorType => SessionOwnerRequiredErrorType;
}

/// <summary>
/// Thrown when a tenant's provider rules refuse a call before it leaves the process.
/// </summary>
/// <remarks>
/// <para>
/// Three rules refuse: the tenant's egress policy does not allow the provider; the
/// tenant has its own credential for a provider path that cannot use one; or the
/// tenant's binding names a configuration key that has no value or that the tenant
/// may not read. No provider is called, and the setup-time credential is never used
/// in the tenant's place.
/// </para>
/// <para>
/// Every path that checks a tenant throws this one type: the agent's model, its
/// fallbacks, the summarizer and the loop judge (while the agent is compiled), image
/// generation, speech, the knowledge base's embeddings and a live voice session. The
/// error type is <c>tenant_provider_refused</c> and the class is
/// <see cref="RunErrorClass.TenantProviderRefused"/>, so a workflow node retry and the
/// job queue never repeat it. An image, speech or knowledge endpoint answers
/// <c>403</c>; an agent run that the refusal stops before it starts answers <c>400</c>.
/// </para>
/// <para>
/// The message names the tenant and the provider, never a key value.
/// </para>
/// </remarks>
public sealed class TraconTenantProviderRefusedException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string TenantProviderRefusedErrorType = TraconErrorTypes.TenantProviderRefused;

    /// <summary>Creates a new error.</summary>
    public TraconTenantProviderRefusedException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">Why the call was refused. Must not carry a key value.</param>
    public TraconTenantProviderRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">Why the call was refused, with the context the caller adds.</param>
    /// <param name="innerException">The refusal or the configuration error the caller met.</param>
    public TraconTenantProviderRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <inheritdoc />
    public override string ErrorType => TenantProviderRefusedErrorType;
}

/// <summary>
/// Thrown when a response asks for input that Tracon cannot carry back to the caller.
/// </summary>
/// <remarks>
/// <para>
/// Microsoft.Extensions.AI lets a chat client, an agent extension or a framework layer ask the caller for
/// input with a subclass of <c>InputRequestContent</c>. Tracon carries one of them to the caller and brings
/// the answer back: the tool approval request. Every other one stops the run, because no Tracon surface
/// could answer it, and a run that ended <see cref="RunStatus.Completed"/> would report an open question as
/// a finished answer.
/// </para>
/// <para>
/// The run fails with error type <c>input_request_unsupported</c>, classified as
/// <see cref="RunErrorClass.InputRequestUnsupported"/>. A streaming call stops before the update that carries
/// the request. A workflow node retry and the job queue do not repeat the failure.
/// </para>
/// <para>
/// The message names the content's type and the request identifier, never what the request asks.
/// </para>
/// </remarks>
public sealed class TraconInputRequestException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string InputRequestUnsupportedErrorType = TraconErrorTypes.InputRequestUnsupported;

    private const int MaxRequestIdLength = 256;

    /// <summary>Creates a new error.</summary>
    public TraconInputRequestException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. Must not carry what the request asks.</param>
    public TraconInputRequestException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. Must not carry what the request asks.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconInputRequestException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates a new error for one input request.</summary>
    /// <param name="message">The error message. Must not carry what the request asks.</param>
    /// <param name="requestId">The request identifier; kept up to 256 characters.</param>
    /// <param name="contentType">The full type name of the request content.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="requestId"/> or <paramref name="contentType"/> is <see langword="null"/>.
    /// </exception>
    public TraconInputRequestException(string message, string requestId, string contentType)
        : base(message)
    {
        ArgumentNullException.ThrowIfNull(requestId);
        ArgumentNullException.ThrowIfNull(contentType);

        RequestId = SurrogateSafeText.Prefix(requestId, MaxRequestIdLength);
        ContentType = contentType;
    }

    /// <summary>Gets the request identifier, at most 256 characters; empty when the error names no request.</summary>
    public string RequestId { get; } = string.Empty;

    /// <summary>Gets the full type name of the request content; empty when the error names no request.</summary>
    public string ContentType { get; } = string.Empty;

    /// <inheritdoc />
    public override string ErrorType => InputRequestUnsupportedErrorType;
}

/// <summary>
/// Thrown when a model provider's API cannot carry an attachment the turn holds; the call is not sent.
/// </summary>
/// <remarks>
/// <para>
/// A client library that has no part for a file leaves it out of the request without an error, so the model would answer
/// a question about a file it never received. The providers Tracon ships refuse such a turn instead. The OpenAI, Azure
/// OpenAI and OpenAI-compatible providers send images, PDF documents and WAV or MP3 audio on Chat Completions, images and PDF
/// documents on the Responses API, and a text file as text on both. The Anthropic provider sends images, PDF documents and
/// text files. The Google provider sends every inline file and every address.
/// </para>
/// <para>
/// The fallback chain of the model binding tries the next link, which may be able to read the file. A message of an
/// earlier turn, or one a context provider added, is not refused: it is sent with a short note in the file's place. The run
/// fails with error type <c>attachment_unsupported</c>, and a workflow node retry and the job queue do not repeat the
/// failure. The message names the provider, the API and the media type, never the file's content or address.
/// </para>
/// </remarks>
public sealed class TraconAttachmentUnsupportedException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string AttachmentUnsupportedErrorType = TraconErrorTypes.AttachmentUnsupported;

    /// <summary>Creates a new error.</summary>
    public TraconAttachmentUnsupportedException()
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. Must not carry the file's content or address.</param>
    public TraconAttachmentUnsupportedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message. Must not carry the file's content or address.</param>
    /// <param name="innerException">The underlying error.</param>
    public TraconAttachmentUnsupportedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the name of the model provider the call would have gone to.</summary>
    public string? ProviderName { get; init; }

    /// <summary>Gets the media type of the attachment that cannot be carried.</summary>
    public string? MediaType { get; init; }

    /// <inheritdoc />
    public override string ErrorType => AttachmentUnsupportedErrorType;
}
