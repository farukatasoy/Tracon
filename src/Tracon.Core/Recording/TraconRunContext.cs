using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>
/// Carries the identity, tree position, and budget of the running run to the
/// helper components inside the run path.
/// </summary>
/// <remarks>
/// <para>
/// It has two consumers. Skill script execution is triggered from inside MAF,
/// <em>below</em> the recording wrapper; sub-agent invocation is triggered
/// from MAF's background task tool. Neither has a way to pass the run
/// identity as a parameter: the call chain belongs to MAF.
/// </para>
/// <para>
/// The value is held in an <see cref="AsyncLocal{T}"/>. This means the
/// assignment <strong>does not flow back to the caller</strong>: the
/// <c>Set</c> call must happen in the <em>own body</em> of the method that
/// starts the run. The same trap happened with
/// <see cref="System.Diagnostics.Activity.Current"/>.
/// </para>
/// <para>
/// The value <strong>flows downward</strong>: because Microsoft Agent
/// Framework's background agent task captures <c>ExecutionContext</c>, a
/// sub-agent running on a different thread also sees the same scope.
/// </para>
/// </remarks>
public static class TraconRunContext
{
    private static readonly AsyncLocal<AgentRunScope?> ScopeHolder = new();

    /// <summary>Gets the scope of the running run. <see langword="null"/> outside a run.</summary>
    public static AgentRunScope? Current => ScopeHolder.Value;

    /// <summary>Gets the identity of the running run. <see langword="null"/> outside a run.</summary>
    public static Guid? CurrentRunId => ScopeHolder.Value?.RunId;

    /// <summary>Sets the scope of the running run.</summary>
    /// <param name="scope">The scope. If <see langword="null"/>, the scope is cleared.</param>
    public static void SetCurrent(AgentRunScope? scope) => ScopeHolder.Value = scope;
}

/// <summary>
/// Represents the view of a running run that is exposed to the helper
/// components in the run path.
/// </summary>
/// <remarks>
/// The scope is opened by <see cref="RunRecordingAgent"/>. A sub-agent
/// invocation builds its own <see cref="TraconRunOptions"/> object from
/// the values it reads here; this is how tree linkage, depth, and budget are
/// carried through the call chain.
/// </remarks>
public sealed record AgentRunScope
{
    /// <summary>Gets the identity of the running run.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Gets the identity of the run at the root of the tree. Equal to <see cref="RunId"/> at the root.</summary>
    public required Guid RootRunId { get; init; }

    /// <summary>
    /// Gets the parameter values the root run of an agent was bound with: the final set, the schema's defaults included, the
    /// same the run records. <see langword="null"/> for an agent that declares no parameters, for a sub-agent's run, and
    /// outside a recorded run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A tool reads it to know what the run was started for, such as the document a chat is about. Read
    /// <see cref="ParameterSource"/> with it: a value of <see cref="ParameterValueSource.Client"/> is text the user chose and
    /// carries no authority.
    /// </para>
    /// <para>
    /// A sub-agent the run calls receives none, and its scope has none. A queued run, an approval resumed from the inbox and a
    /// replay see the values their source run was bound with.
    /// </para>
    /// </remarks>
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }

    /// <summary>
    /// Gets where <see cref="Parameters"/> came from. <see cref="ParameterValueSource.Client"/>, the least trusted source, when
    /// the scope says nothing.
    /// </summary>
    public ParameterValueSource ParameterSource { get; init; }

    /// <summary>Gets the depth in the tree. The root run is 0.</summary>
    public int Depth { get; init; }

    /// <summary>Gets the name of the agent running this run.</summary>
    public string? AgentName { get; init; }

    /// <summary>Gets the tenant of the run. A sub-run cannot leave this tenant.</summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Gets the session the run belongs to. <see langword="null"/> for a sessionless run.
    /// </summary>
    /// <remarks>
    /// Content that a tool produces and writes to the <c>attachments</c>
    /// table MUST CARRY this field. The retention policy treats an
    /// attachment with an empty <c>session_id</c> field as <strong>orphaned</strong>
    /// and deletes it after the cutoff date; the content in the transcript is
    /// then lost while the session is still alive. A tool cannot access
    /// <c>AgentSession</c>, so this is the only place it can read the session
    /// identity from.
    /// </remarks>
    public string? SessionId { get; init; }

    /// <summary>
    /// Gets the user this run belongs to, or <see langword="null"/> when unknown.
    /// </summary>
    /// <remarks>
    /// The same value <see cref="IRunAttributionContext"/> resolved for the run
    /// record (<see cref="RunRecord.UserId"/>) — this is not a new concept, only
    /// a new place to read it from. A tool reads it from
    /// <see cref="TraconRunContext.Current"/> to learn who is calling it,
    /// since a tool cannot depend on HTTP request state directly.
    /// </remarks>
    public string? UserId { get; init; }

    /// <summary>
    /// Gets the labels of this run, or <see langword="null"/> when there are none.
    /// </summary>
    /// <remarks>
    /// The same value <see cref="IRunAttributionContext"/> resolved for the run
    /// record (<see cref="RunRecord.Labels"/>).
    /// </remarks>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>Gets the budget shared across the tree.</summary>
    public AgentRunBudget? Budget { get; init; }

    /// <summary>
    /// Gets the culture the run was requested with, exactly as the caller wrote it (for example <c>"tr"</c>
    /// or <c>"tr-TR"</c>). <see langword="null"/> when the run was requested with none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The root run's culture selects which entry of <see cref="AgentDefinition.InstructionsByCulture"/> the
    /// agent's model reads. Every sub-run of the tree carries the same value, so a sub-agent the run calls
    /// resolves its own instructions with it: a Turkish run does not hand its work to an English sub-agent. An
    /// agent that has no entry for the culture runs with its default instructions, as a root run does.
    /// </para>
    /// <para>
    /// It is the request's text, not the entry an agent matched: each agent matches it against its own
    /// dictionary, and a sub-agent may carry an entry the parent does not. An agent run's record keeps it
    /// (<see cref="RunRecord.Culture"/>).
    /// </para>
    /// </remarks>
    public string? Culture { get; init; }

    /// <summary>Gets the definition version this run measures. <see langword="null"/> if unknown.</summary>
    public int? AgentVersion { get; init; }

    /// <summary>
    /// Gets the identity of the experiment this run belongs to. <see langword="null"/>
    /// for a run outside an experiment.
    /// </summary>
    public Guid? ExperimentId { get; init; }

    /// <summary>
    /// Gets the name of the experiment arm this run is assigned to. <see
    /// langword="null"/> for a run outside an experiment.
    /// </summary>
    public string? Variant { get; init; }

    /// <summary>
    /// Gets the parameter values of a WORKFLOW run: the final set (the supplied
    /// values with the workflow schema's defaults applied). <see langword="null"/>
    /// outside a workflow and for a workflow that declares no parameters.
    /// </summary>
    /// <remarks>
    /// Each workflow agent step reads this and binds the values its own schema
    /// declares. It is not copied into a step's own scope: a step records the
    /// values it was bound with (<see cref="TraconRunOptions"/>), and a sub-agent
    /// the step calls receives none, the same as an agent called from a direct run.
    /// </remarks>
    internal IReadOnlyDictionary<string, string>? ParameterValues { get; init; }

    /// <summary>
    /// Gets the names a WORKFLOW run's schema declares, whether or not a value was supplied.
    /// <see langword="null"/> outside a workflow and for a workflow that declares no parameters.
    /// </summary>
    /// <remarks>
    /// <see cref="ParameterValues"/> leaves out a declared parameter that has neither a value nor a default,
    /// so it cannot tell that parameter from a name nobody declared. A step that reads a parameter by name
    /// (an agent version) needs the difference: the first means "not given", the second a mistake.
    /// </remarks>
    internal IReadOnlySet<string>? ParameterNames { get; init; }

    /// <summary>
    /// Gets the handoff counter of a Handoff WORKFLOW run. <see langword="null"/> outside a workflow, for a
    /// workflow of another pattern and for a workflow defined in code.
    /// </summary>
    /// <remarks>
    /// The workflow runner builds it from <see cref="WorkflowDefinition.MaxHandoffs"/> and every step wrapper
    /// reads it here, so one counter serves the whole run (<see cref="HandoffLimit"/>). It is set on the root
    /// scope only and is never copied to a step's own scope: the sub-agent a step's agent calls makes no handoff.
    /// </remarks>
    internal HandoffLimit? Handoffs { get; init; }

    /// <summary>
    /// Gets whether a tool approval this run asks for suspends the workflow that called it
    /// (<see cref="TraconRunOptions.SuspendsWorkflowOnApproval"/>), so the run closes
    /// <see cref="RunStatus.AwaitingApproval"/> and not <see cref="RunStatus.Failed"/>.
    /// </summary>
    /// <remarks>
    /// Read by <see cref="RunRecordingAgent"/> at the end of the run. It is never copied to a
    /// sub-run: the sub-agent a step's agent calls still cannot wait for an approval.
    /// </remarks>
    internal bool SuspendsWorkflowOnApproval { get; init; }

    /// <summary>
    /// Gets the anchor of the workflow session <see cref="SessionId"/> names: set on a workflow's root run and inherited,
    /// as the same instance, by the steps and sub-agents below it. <see langword="null"/> when the id is not a workflow's
    /// session.
    /// </summary>
    /// <remarks>
    /// A workflow's session id never gets a <c>sessions</c> record; session delete and the workflow session retention
    /// target find what is kept under it through the root workflow run's row. Conversation memory reads under such an id
    /// at any time (the search names no session), and writes, like the session workspace, only once the anchor is written.
    /// </remarks>
    internal WorkflowSessionAnchor? WorkflowSession { get; init; }

    /// <summary>Gets whether <see cref="SessionId"/> names a workflow's session (see <see cref="WorkflowSession"/>).</summary>
    internal bool IsWorkflowSession => WorkflowSession is not null;

    /// <summary>
    /// Gets whether something may be kept under <see cref="SessionId"/>: the id is not a workflow's session, or the
    /// workflow's anchor is written.
    /// </summary>
    internal bool SessionCanKeepContent => WorkflowSession is not { IsWritten: false };

    /// <summary>
    /// Gets the session this run keeps files for, as the root opened it, or <see langword="null"/> when the run has none
    /// (see <see cref="TraconRunOptions.RecordSession"/>).
    /// </summary>
    /// <remarks>
    /// The session workspace asks the manager that opened it for the session's first record before the first change it
    /// makes, and conversation memory before it writes: a run that ends in a failure writes no record of its own, and what
    /// the run kept would stay behind a session that does not exist.
    /// </remarks>
    internal AgentSession? RecordSession { get; init; }

    /// <summary>
    /// Gets whether a tool of this run may ask the user for input (MCP elicitation): the caller can
    /// answer on the next turn of the session (<see cref="TraconRunOptions.AcceptsToolInput"/>).
    /// </summary>
    /// <remarks>Never copied to a sub-run; the MCP tool wrapper also refuses by <see cref="Depth"/>.</remarks>
    internal bool AcceptsToolInput { get; init; }

    /// <summary>
    /// Gets the user's earlier answers to tool input requests, keyed by the call identity of the call
    /// that replays the suspended tool call (<see cref="TraconRunOptions.ToolInputAnswers"/>).
    /// </summary>
    internal IReadOnlyDictionary<string, IReadOnlyList<ToolInputAnswer>>? ToolInputAnswers { get; init; }

    /// <summary>
    /// Gets the tool input requests that suspended a call of this run.
    /// </summary>
    /// <remarks>
    /// The write surface is the MCP tool wrapper; the read side is the run recorder, which closes the
    /// run <see cref="RunStatus.AwaitingInput"/> when the ledger holds a request. Same
    /// ambient-write/scoped-read pattern as <see cref="ToolExplainedFailures"/>.
    /// </remarks>
    internal ToolInputLedger? ToolInputs { get; init; }

    /// <summary>
    /// Gets the callback the loop evaluator hands each recorded <see cref="RunEventType.LoopIterationCompleted"/>
    /// event to (<see cref="TraconRunOptions.AfterLoopIterationRecorded"/>).
    /// </summary>
    /// <remarks>
    /// Set on the root run only. A sub-run reads its own scope, which has none, so its loop never reaches the
    /// stream of the run above it.
    /// </remarks>
    internal Func<RunEvent, CancellationToken, ValueTask>? AfterLoopIterationRecorded { get; init; }

    /// <summary>
    /// Gets the callback the model pipeline hands each recorded <see cref="RunEventCustomTypes.ClientCallWithheld"/> event to
    /// (<see cref="TraconRunOptions.AfterClientCallWithheldRecorded"/>). Set on the root run only.
    /// </summary>
    internal Func<RunEvent, CancellationToken, ValueTask>? AfterClientCallWithheldRecorded { get; init; }

    /// <summary>
    /// Gets the tracker for messages injected into this run while it executes.
    /// <see langword="null"/> when the agent definition does not enable message injection.
    /// </summary>
    internal RunInjectionTracker? Injection { get; init; }

    /// <summary>
    /// Gets the event writer for this run. A sub-run writes its summary events here.
    /// </summary>
    /// <remarks>
    /// The sequence number is produced by <strong>a single writer</strong>.
    /// If a sub-call set up its own writer, the same run
    /// would end up with two independent counters and the sequence numbers
    /// would collide.
    /// </remarks>
    public RunEventWriter? Writer { get; init; }

    /// <summary>
    /// Gets the accumulator that collects the extra token usage produced by
    /// side-channel model calls during the run — context compaction
    /// (summarization), the <c>aiJudge</c> loop judge, bounded
    /// structured-response repair and the turns of a loop that fails its run.
    /// It keeps each model's share apart and is folded into the final usage and
    /// cost at the end of the run.
    /// </summary>
    internal SideChannelUsageAccumulator? ExtraUsage { get; init; }

    /// <summary>
    /// Gets the accumulator that adds up the usage of every response the provider billed to the agent's own
    /// model during the run, as each response arrives.
    /// </summary>
    /// <remarks>
    /// The write surface is the usage ring of the model pipeline (<c>ObservedUsageChatClient</c>); the read side
    /// is <c>RunRecordingAgent.CompleteAsync</c>, which uses it for a run that ends in an exception or a
    /// cancellation, because such a run has no answer to read its usage from. Same ambient-write/scoped-read
    /// pattern as <see cref="ExtraUsage"/>, and a separate accumulator: a run that answers keeps the usage of its answer,
    /// and adding this one to it would count the same calls twice.
    /// </remarks>
    internal ObservedUsageAccumulator? ObservedUsage { get; init; }

    /// <summary>
    /// Gets the non-token metrics reported by tools, keyed by call identity.
    /// </summary>
    /// <remarks>
    /// The write surface is <see cref="TraconToolUsage.Report"/>; the read
    /// side is in <c>ToolInvocationTracker</c>.
    /// </remarks>
    internal ToolUsageAccumulator? ToolUsage { get; init; }

    /// <summary>
    /// Gets the registered names of the run's hosted tool calls, keyed by call identity.
    /// </summary>
    /// <remarks>
    /// The write surface is the cost ring of the model pipeline (<c>HostedToolUsageChatClient</c>); the read
    /// side is the run recorder, which writes a registered tool's call as a tool event. Same
    /// ambient-write/scoped-read pattern as <see cref="ToolUsage"/>.
    /// </remarks>
    internal HostedCallLedger? HostedCalls { get; init; }

    /// <summary>
    /// Gets the claim on the run's one <see cref="RunEventCustomTypes.Context"/> event.
    /// <see langword="null"/> where no code records: a scope a workflow opens for itself.
    /// </summary>
    /// <remarks>
    /// A reference holder because the scope is a record (see <see cref="ContextRecordClaim"/>). Read it
    /// through <see cref="TryClaimContextRecord"/>.
    /// </remarks>
    internal ContextRecordClaim? ContextRecord { get; init; }

    /// <summary>
    /// Gets the documents each model call of this run receives without the agent holding them as input
    /// (<see cref="Tracon.TurnDocuments"/>); <see langword="null"/> when it has none.
    /// </summary>
    internal TurnDocumentFrame? TurnDocuments { get; init; }

    /// <summary>
    /// Gets the files the model calls of this run counted to the turn (<see cref="Tracon.TurnFiles"/>), written and read by
    /// the turn ring of the model pipeline. <see langword="null"/> in a scope a workflow opens for itself.
    /// </summary>
    internal TurnFileLedger? TurnFiles { get; init; }

    /// <summary>Claims the right to write the run's context event, once for the run.</summary>
    /// <returns>
    /// <see langword="true"/> for the first claim; <see langword="false"/> after it, and in a scope that
    /// records no context.
    /// </returns>
    internal bool TryClaimContextRecord() => ContextRecord?.TryClaim() ?? false;

    /// <summary>
    /// Gets the accumulator that adds up the non-token amounts the run reported: what its
    /// workflow function nodes reported and what its tools measured.
    /// </summary>
    /// <remarks>
    /// The write surfaces are <c>IWorkflowContext.ReportUsageAsync</c> (a function node)
    /// and <c>ToolInvocationTracker</c> (a tool's measurement); the run reads the total
    /// once, when it closes. <see langword="null"/> where no code reports: a run opened
    /// by a path that does not record.
    /// </remarks>
    internal NonTokenCostAccumulator? NonTokenCost { get; init; }

    /// <summary>
    /// Gets the authorization decisions made by <see cref="AuthorizingAIFunction"/>, keyed by call identity.
    /// </summary>
    /// <remarks>
    /// The write surface is <see cref="AuthorizingAIFunction"/>; the read side
    /// is <c>ToolInvocationTracker</c>. Same ambient-write/scoped-read pattern
    /// as <see cref="ToolUsage"/>.
    /// </remarks>
    internal ToolAuthorizationAccumulator? ToolAuthorization { get; init; }

    /// <summary>
    /// Gets the tools the model of this run was last offered, and the refusals the approval pre-check made, so a call to
    /// an approval-required tool can be checked before its request is opened and refused once by the chain.
    /// </summary>
    /// <remarks>
    /// The tools are written by <see cref="ToolOfferChatClient"/>, right above the tool-call loop, and read by
    /// <see cref="ToolApprovalPreCheck"/>, which also writes the refusals the gates of the chain read
    /// (<see cref="ToolGateRefusals"/>). Same ambient-write/scoped-read pattern as <see cref="ToolAuthorization"/>.
    /// <see langword="null"/> where no model call is made under the scope: a scope a workflow opens for itself.
    /// </remarks>
    internal ToolCallGateLedger? ToolCallGates { get; init; }

    /// <summary>
    /// Gets the failures <see cref="ExplainedFailureAIFunction"/> turned into
    /// results, keyed by call identity.
    /// </summary>
    /// <remarks>
    /// Same reason and same pattern as <see cref="ToolAuthorization"/>: a call
    /// whose explanation became its result carries no exception for the record
    /// to read, so the failure travels beside it instead.
    /// </remarks>
    internal ToolExplainedFailureAccumulator? ToolExplainedFailures { get; init; }

    /// <summary>
    /// Gets the ledger of the tool calls that passed through the tool chain, written when each call starts and ends.
    /// </summary>
    /// <remarks>
    /// The write surface is <see cref="CallRecordingAIFunction"/>, the outermost layer of the chain; the read side is
    /// the run recorder, which writes the rows and the events of the calls no message reported when the run closes.
    /// Same ambient-write/scoped-read pattern as <see cref="ToolExplainedFailures"/>: the ledger is made with the
    /// scope, so a layer of the chain never opens one. <see langword="null"/> where no code records: a scope a
    /// workflow opens for itself.
    /// </remarks>
    internal ToolCallLedger? ToolCalls { get; init; }

    /// <summary>
    /// Gets the holder that records which model actually answered when a
    /// <see cref="ModelBinding.Fallbacks"/> link was used instead of the
    /// primary binding.
    /// </summary>
    /// <remarks>
    /// The write surface is <c>FallbackChatClient</c>, and only on the agent's
    /// own model binding: a side-channel call writes to
    /// <see cref="SideChannelFallback"/> instead. The read side is
    /// <c>RunRecordingAgent.CompleteAsync</c>, which uses it in place of the
    /// primary model for cost resolution, metrics, and the <c>runs.model_id</c>
    /// override — the same ambient-write/scoped-read pattern as
    /// <see cref="ToolUsage"/>.
    /// </remarks>
    internal FallbackModelAttribution? FallbackAttribution { get; init; }

    // Before this holder, a judge whose binding had its own fallbacks
    // wrote the run's fallback. runs.model_id named the judge's fallback model,
    // the agent's own tokens were priced at it, and the run got a
    // ModelFallbackUsed event its own model never caused.

    /// <summary>
    /// Gets the holder that records which fallback link answered the
    /// side-channel model call in progress (the compaction summarizer, an
    /// <c>aiJudge</c> loop judge), or <see langword="null"/> on the agent's own turns.
    /// </summary>
    /// <remarks>
    /// <see cref="SideChannelUsageTrackingChatClient"/> sets it for one call, on
    /// a copy of the run's scope. While it is set, <c>FallbackChatClient</c>
    /// writes the link that answered here, not to <see cref="FallbackAttribution"/>
    /// or to the run's event stream, and the side channel's tokens are priced at
    /// that link's model. The run's model, its fallback event and the price of
    /// the agent's own tokens stay with the agent's own binding.
    /// </remarks>
    internal FallbackModelAttribution? SideChannelFallback { get; init; }

    /// <summary>
    /// Gets the holder the loop criterion being evaluated hands its identity back through, or
    /// <see langword="null"/> outside a criterion's evaluation.
    /// </summary>
    /// <remarks>
    /// <see cref="RecordingLoopEvaluator"/> sets it on a copy of the scope for one criterion's call:
    /// the judge's chat client writes the model that answered, an <c>agentReview</c> criterion writes
    /// its reviewer. The child run a reviewer opens builds its own scope and does not inherit it.
    /// </remarks>
    internal LoopCriterionTrail? CriterionTrail { get; init; }
}

/// <summary>
/// Records which model actually answered a run when a
/// <see cref="ModelBinding.Fallbacks"/> link stood in for the primary binding.
/// </summary>
/// <remarks>
/// <para>
/// A run can call the model more than once (a multi-turn tool loop); if a
/// later turn falls back after an earlier turn already answered, the LAST
/// recorded link wins — that is the model actually in use by the time the run
/// completes, since a fallback stays selected until the run tries the primary
/// again from a fresh recompiled agent, not mid-run.
/// </para>
/// <para>
/// A side-channel call gets an instance of its own for exactly one call
/// (<see cref="AgentRunScope.SideChannelFallback"/>), so it learns which model
/// answered it without touching the run's.
/// </para>
/// </remarks>
internal sealed class FallbackModelAttribution
{
    private string? _provider;
    private string? _model;

    /// <summary>
    /// Records that
    /// <paramref name="provider"/>
    /// /
    /// <paramref name="model"/>
    /// answered instead of the primary binding.
    /// </summary>
    public void Record(string provider, string model)
    {
        Volatile.Write(ref _provider, provider);
        Volatile.Write(ref _model, model);
    }

    /// <summary>Gets the last recorded fallback provider and model, or <see langword="null"/> if none was recorded.</summary>
    public (string Provider, string Model)? Current
    {
        get
        {
            var model = Volatile.Read(ref _model);
            return model is null ? null : (Volatile.Read(ref _provider)!, model);
        }
    }
}
