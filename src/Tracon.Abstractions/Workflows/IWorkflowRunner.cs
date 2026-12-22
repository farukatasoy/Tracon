namespace Tracon;

/// <summary>
/// Reads the workflow catalog and runs workflows.
/// </summary>
/// <remarks>
/// <para>
/// The abstraction lives in <c>Tracon.Abstractions</c> because the HTTP
/// layer runs workflows but does <strong>not</strong> depend on the
/// <c>Tracon.Workflows</c> package. This is the same pattern the MCP
/// package follows: the workflow engine stays an
/// optional package, and a consumer who does not use it does not pull in a
/// 130-type execution engine.
/// </para>
/// <para>
/// Call this interface to run a workflow in process; the <c>Tracon.Workflows</c> package
/// supplies the implementation, so do not implement or replace it.
/// </para>
/// <para>
/// The contract carries no Microsoft Agent Framework type. Events flow
/// through Tracon's own <see cref="RunEvent"/> type; the conversion from
/// MAF events happens inside <c>Tracon.Workflows</c>.
/// </para>
/// <para>
/// <strong>Delivery guarantee — AT-LEAST-ONCE, on <see cref="ResumeStreamingAsync"/>
/// specifically.</strong> Resuming from a run's LATEST checkpoint after it has
/// already completed does not re-run anything — there is nothing left to do. But
/// resuming from an EARLIER checkpoint (the shape a real crash recovery takes)
/// replays every super-step from that point forward, including any
/// <c>AddWorkflowFunction&lt;T&gt;()</c> handler node in them, with the SAME
/// input — this is exactly the reason a workflow function handler with a real
/// side effect must be idempotent (see <c>AddWorkflowFunction&lt;T&gt;()</c>'s
/// own remarks, where this was originally documented). <see cref="RunStreamingAsync"/>
/// and <see cref="RespondStreamingAsync"/> carry no such guarantee of their own:
/// each opens a fresh run and does not replay prior work.
/// </para>
/// </remarks>
public interface IWorkflowRunner
{
    /// <summary>Lists the workflows in the catalog (defined in code + database).</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The summaries.</returns>
    ValueTask<IReadOnlyList<WorkflowDescriptor>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Fetches a single workflow's summary.</summary>
    /// <param name="name">The workflow name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The summary; <see langword="null"/> if it does not exist.</returns>
    ValueTask<WorkflowDescriptor?> GetAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Compiles a workflow and extracts its graph.
    /// </summary>
    /// <param name="name">The workflow name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The graph; <see langword="null"/> if the workflow is not in the catalog.</returns>
    /// <remarks>
    /// The graph is <strong>actually compiled</strong>: the helper nodes added
    /// by prebuilt patterns are visible only after compilation, and the
    /// executor identifiers in run events come from there too. Compilation
    /// makes no agent call, it only wires up the wrappers.
    /// </remarks>
    ValueTask<WorkflowGraph?> GetGraphAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists a run's pending human-input requests.
    /// </summary>
    /// <param name="runId">The run identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The pending requests; an empty list if none.</returns>
    /// <exception cref="TraconException">
    /// The run does not exist or belongs to another tenant.
    /// </exception>
    ValueTask<IReadOnlyList<WorkflowPendingRequest>> ListPendingRequestsAsync(
        Guid runId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the human requests the caller's tenant is waiting on, across runs.
    /// </summary>
    /// <param name="query">Which requests, and which page.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The requests, oldest first, one per logical request: the same request id in the same session
    /// is listed once, under the newest run that still waits on it.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Each item carries what <see cref="ListPendingRequestsAsync"/> returns and the workflow name,
    /// the session, the expiry and whether the request was answered.
    /// </para>
    /// <para>
    /// The default implementation returns an empty list. An implementation written before this
    /// member existed keeps compiling; it lists nothing here.
    /// </para>
    /// </remarks>
    ValueTask<IReadOnlyList<WorkflowPendingRequest>> ListRequestsAsync(
        WorkflowRequestQuery query,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<WorkflowPendingRequest>>([]);

    /// <summary>
    /// Responds to a pending request and resumes the run from its checkpoint.
    /// </summary>
    /// <param name="request">The response.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The ordered event stream.</returns>
    /// <remarks>
    /// Resuming opens a <strong>new run record</strong>; the same rule as
    /// <see cref="ResumeStreamingAsync"/>. The response is matched to the
    /// request republished from the checkpoint by identifier. This call writes no audit entry for the
    /// answer and does not apply <see cref="WorkflowResponseMode"/>: the HTTP endpoint and
    /// <see cref="IWorkflowRunQueue"/> do both.
    /// </remarks>
    IAsyncEnumerable<RunEvent> RespondStreamingAsync(
        WorkflowRespondRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks a response against the pending request it answers, without starting a run.
    /// </summary>
    /// <param name="request">The response to check.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// A sentence that names the missing or unreadable field when the response cannot be
    /// translated to the type the request's port expects; otherwise <see langword="null"/>.
    /// It is also <see langword="null"/> when the check cannot be made before a run starts:
    /// the run or the request is not found, or the run is not waiting for input.
    /// <see cref="RespondStreamingAsync"/> reports those.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The HTTP layer calls this before the event stream opens, so a response of the wrong
    /// shape is refused with <c>400</c> and no run row is opened.
    /// <see cref="RespondStreamingAsync"/> applies the same rule when the request is
    /// republished and fails the run it opened: a caller that skips this check is refused
    /// too, but only after a run has started.
    /// </para>
    /// <para>
    /// The default implementation returns <see langword="null"/>. An implementation written
    /// before this member keeps compiling and keeps reporting a wrong response on the stream.
    /// </para>
    /// </remarks>
    ValueTask<string?> ValidateResponseAsync(
        WorkflowRespondRequest request,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<string?>(null);

    /// <summary>
    /// Runs a workflow and streams its events.
    /// </summary>
    /// <param name="request">The run request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The ordered event stream.</returns>
    /// <remarks>
    /// The first event is <see cref="RunEventType.RunStarted"/>, and every
    /// event's <see cref="RunEvent.RunId"/> field carries the run identifier; the
    /// caller learns the identifier from the stream's first frame. A run stopped
    /// before it started (its caller cancelled, or its time ran out, while it was
    /// being set up) yields one event only: its closing
    /// <see cref="RunEventType.RunFailed"/>, and the run is closed
    /// <see cref="RunStatus.Canceled"/>. The last event is the closing event as the
    /// store and the run event sinks have it.
    /// </remarks>
    IAsyncEnumerable<RunEvent> RunStreamingAsync(
        WorkflowRunRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resumes from a checkpoint and streams its events.
    /// </summary>
    /// <param name="request">The resume request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The ordered event stream.</returns>
    /// <remarks>
    /// Resuming opens a <strong>new run record</strong>. Reopening the same
    /// row would break the event stream's append-only rule and would
    /// leave "when did this run end" unanswered.
    /// </remarks>
    IAsyncEnumerable<RunEvent> ResumeStreamingAsync(
        WorkflowResumeRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>The information needed to run a workflow.</summary>
public sealed record WorkflowRunRequest
{
    /// <summary>The name of the workflow to run.</summary>
    public required string WorkflowName { get; init; }

    /// <summary>The user message to feed into the graph.</summary>
    public string? Message { get; init; }

    /// <summary>
    /// The execution session's identifier. Generated if left empty.
    /// </summary>
    /// <remarks>
    /// The value <strong>comes from the client and is untrusted input</strong>.
    /// Since checkpoints are grouped under this value, using it without
    /// validation means access to another execution's state.
    /// </remarks>
    public string? SessionId { get; init; }

    /// <summary>
    /// The run identifier. If given, the record is opened with this
    /// identifier; a streaming endpoint uses this to know the identifier
    /// before writing the first frame.
    /// </summary>
    public Guid? RunId { get; init; }

    /// <summary>
    /// Values for the parameters the workflow declares
    /// (<see cref="WorkflowDefinition.Parameters"/>), by name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The runner validates them against the workflow's schema and fails the
    /// run before the first model call when a required value is missing, a name
    /// is not declared, a value is over the configured <c>MaxParameterValueLength</c>,
    /// or a participant agent needs a required parameter the workflow cannot
    /// supply. The HTTP endpoint checks the same rules first only to answer
    /// <c>400</c> before the stream opens; this runner is the authority, so a
    /// caller that skips HTTP gets the same refusal.
    /// </para>
    /// <para>
    /// The final values (these, with the schema defaults applied) are recorded
    /// with the run, and a resume or a response to the run uses them again.
    /// </para>
    /// </remarks>
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }

    /// <summary>
    /// The labels of the run: the domain record it is made for. <see langword="null"/> (the default) takes the
    /// labels of <see cref="IRunAttributionContext"/>, which reports <see cref="AmbientRunAttributionScope"/> while
    /// one is open.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A value given here wins over the ambient one: the workflow run's row and the scope its graph's steps read
    /// carry exactly this set. An agent run a step starts resolves its own attribution from
    /// <see cref="IRunAttributionContext"/>, as it always did, so open an <see cref="AmbientRunAttributionScope"/>
    /// around the call when those rows must carry the labels too (a queued run is run under one). A set over the
    /// limits of <see cref="RunLabels"/> is refused with a <see cref="TraconException"/> before the run starts, never
    /// trimmed. The user is not part of this request: it still comes from <see cref="IRunAttributionContext"/>. A
    /// resume and a response take no labels of their own.
    /// </para>
    /// </remarks>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>
    /// The version of the workflow's stored definition to run.
    /// <see langword="null"/> (the default) runs the current definition.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same rule as <see cref="WorkflowResumeRequest.DefinitionVersion"/>: the run compiles
    /// that version and records it on its row, so a later resume or response uses it too. A
    /// version the workflow does not have fails the run (its row opens, closes
    /// <see cref="RunStatus.Failed"/>, and no model is called); the run never falls back to the
    /// current definition. A workflow defined in code has no versions and ignores the value.
    /// </para>
    /// <para>
    /// The HTTP API does not set it. Recovery sets it: a queued run that is started again
    /// because the interrupted attempt wrote no checkpoint names the version that attempt
    /// recorded, so an edit made while the job waited does not change what runs.
    /// </para>
    /// </remarks>
    public int? DefinitionVersion { get; init; }
}

/// <summary>The information needed to resume a workflow from a checkpoint.</summary>
public sealed record WorkflowResumeRequest
{
    /// <summary>The identifier of the run to resume.</summary>
    public required Guid RunId { get; init; }

    /// <summary>
    /// The identifier of the checkpoint to resume from. If left empty, that
    /// run's <em>most recent</em> checkpoint is used.
    /// </summary>
    public string? CheckpointId { get; init; }

    /// <summary>The new run's identifier. If given, the record is opened with this identifier.</summary>
    public Guid? NewRunId { get; init; }

    /// <summary>
    /// The version of the workflow's stored definition to resume with.
    /// <see langword="null"/> (the default) resumes with the version the source run
    /// recorded, so an edit made while the run waited does not change what resumes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A source run that recorded no version (it predates version recording, or the
    /// workflow is defined in code) resumes with the current definition. A version the
    /// workflow does not have is refused with a <see cref="TraconException"/> before any run row is
    /// opened; the run never falls back to the current definition.
    /// </para>
    /// <para>
    /// Naming a version whose graph differs from the one the checkpoint was written
    /// with fails the run with "the graph's structure differs": the checkpoint belongs
    /// to the graph it was written from. That is how an operator carries a run over a
    /// fix, when the fix did not change the structure.
    /// </para>
    /// </remarks>
    public int? DefinitionVersion { get; init; }
}
