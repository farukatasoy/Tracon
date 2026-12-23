using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Run options that let the caller determine a run's identifier, its place
/// in the tree, and its budget, and add instructions for that one run.
/// </summary>
/// <remarks>
/// <para>
/// The wrapper writing the run record normally generates its own identifier
/// and does not report it outward. A streaming endpoint, however, must know
/// the identifier <strong>before the first frame</strong>: only then can the
/// client associate the streamed response with the run record. Having the
/// caller generate the identifier solves this without an extra notification
/// channel or ambient state, and follows the same approach as
/// <see cref="RunStartInfo.RunId"/>.
/// </para>
/// <para>
/// The <see cref="ParentRunId"/>, <see cref="RootRunId"/>, <see cref="Depth"/>,
/// and <see cref="Budget"/> fields are filled in by <c>ChildAgentInvoker</c>
/// when an agent calls another agent. They do not need to be filled in by
/// hand; if they are, the run is placed at the specified spot in the tree.
/// </para>
/// <para>
/// Code that runs an agent itself inside another run (a custom workflow executor, a
/// step of <see cref="ITraconStepRunner"/>, a tool of an agent run) only has to set
/// <see cref="ParentRunId"/> to the run it is in (<c>TraconRunContext.CurrentRunId</c>).
/// When that run is the current run scope of the same tenant, the new run takes the
/// root, the depth, the shared budget, the session and the culture from it, unless the
/// options set them: its tokens and cost count in the parent's tree totals and on the
/// quota counter of the root (with no second run), and cancelling the root cancels it.
/// A run of another tenant is never joined: the new run then starts a tree of its own.
/// </para>
/// <para>
/// Outside the parent's scope (another task, a background job) the parent and the root
/// are read from the run store before the run starts, filtered by the run's tenant. A
/// parent found there places the run one level below <see cref="ParentRunId"/>, with that
/// run as its root, and the run opens a budget of its own. A parent or a root that is not
/// found (another tenant's run, a run that does not exist or whose row is not written yet,
/// or a store that cannot be read) is not recorded: the run is a root of its own tree and
/// counts as a run on its tenant's quota counter.
/// A caller that attaches a run deeper in a tree passes the real <see cref="RootRunId"/>,
/// <see cref="Depth"/> and <see cref="Budget"/>, or opens the work with
/// <see cref="ITraconStepRunner"/>. A run below a parent follows the rules of a child run
/// either way: a tool approval it asks for fails it, it receives no parameter values,
/// and it publishes no completion webhook of its own.
/// </para>
/// <para>
/// This type <em>carries no</em> public <c>ChatOptions</c>. Tracon's own
/// endpoints resolve the model options from the agent definition, so a run that
/// starts at an endpoint cannot change them. Code that runs an agent directly can
/// add instructions for one run with <see cref="AdditionalInstructions"/> and keep the
/// identifier it chose with <see cref="RunId"/>. For any other per-run model option it can
/// pass Microsoft Agent Framework's <c>ChatClientAgentRunOptions</c> instead; that
/// run then has no identifier, tree position, or budget that the caller sets. The
/// run-recording wrapper refuses such options when they set what the definition
/// owns (the model, sampling, the response format, a chat client factory, or a
/// tool that runs); it accepts added instructions and tool declarations.
/// </para>
/// <para>
/// Only the outermost run-recording wrapper reads this type. It hands the
/// agents inside it a plain <see cref="AgentRunOptions"/> that carries the base
/// properties (a <c>ChatClientAgentRunOptions</c> when a workflow step was given
/// model options for the run), and the run's identity reaches them through
/// <c>TraconRunContext</c>. Microsoft Agent Framework's function-invocation
/// middleware rejects any other options type, so an <c>IAgentDecorator</c>
/// that adds it must have an <c>Order</c> above 0.
/// </para>
/// </remarks>
public sealed class TraconRunOptions : AgentRunOptions
{
    /// <summary>Creates a new options object.</summary>
    public TraconRunOptions()
    {
    }

    private TraconRunOptions(TraconRunOptions other)
        : base(other)
    {
        RunId = other.RunId;
        AdditionalInstructions = other.AdditionalInstructions;
        ParentRunId = other.ParentRunId;
        RootRunId = other.RootRunId;
        Depth = other.Depth;
        Budget = other.Budget;
        Kind = other.Kind;
        AgentVersion = other.AgentVersion;
        ExperimentId = other.ExperimentId;
        Variant = other.Variant;
        SessionId = other.SessionId;
        ReplayOfRunId = other.ReplayOfRunId;
        ContinuedFromRunId = other.ContinuedFromRunId;
        BeforePendingApprovalIsPublished = other.BeforePendingApprovalIsPublished;
        ParameterValues = other.ParameterValues;
        Culture = other.Culture;
        ChatOptions = other.ChatOptions;
        SuspendsWorkflowOnApproval = other.SuspendsWorkflowOnApproval;
        TreeStartAdmitted = other.TreeStartAdmitted;
        WorkflowSession = other.WorkflowSession;
        RecordSession = other.RecordSession;
        AcceptsToolInput = other.AcceptsToolInput;
        ToolInputAnswers = other.ToolInputAnswers;
        BeforePendingToolInputIsPublished = other.BeforePendingToolInputIsPublished;
        AfterLoopIterationRecorded = other.AfterLoopIterationRecorded;
        AfterClientCallWithheldRecorded = other.AfterClientCallWithheldRecorded;
        AfterLiveSignalRecorded = other.AfterLiveSignalRecorded;
        ParameterSource = other.ParameterSource;
    }

    /// <summary>
    /// The run identifier to use. If <see langword="null"/>, the identifier
    /// is generated by the wrapper that writes the run record.
    /// </summary>
    /// <remarks>
    /// The value must be time-ordered; <c>TraconId.NewId()</c> ensures
    /// this. A random identifier produced by <c>Guid.NewGuid()</c> fragments
    /// the storage index.
    /// </remarks>
    public Guid? RunId { get; init; }

    /// <summary>
    /// Instructions to append to the agent's own for this run only. <see langword="null"/> or white space adds nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The text follows the definition's instructions, after a line break, in the system instructions the model
    /// receives. It does not replace them, it is not a parameter value (<c>{{name}}</c> placeholders in it are not bound),
    /// and it is not part of the definition: the next run of the same agent does not carry it, and the definition
    /// stays the record of what an agent is. A sub-agent the run calls does not receive it, and an agent that a
    /// source builds itself reads it only if it reads the run options of Microsoft Agent Framework.
    /// </para>
    /// <para>
    /// Use it when a rule belongs to the caller and not to the agent, and give <see cref="RunId"/> in the same call
    /// when the code has to find the run record afterwards.
    /// </para>
    /// <para>
    /// Treat the text as trusted: a guard that checks the user's messages does not read system instructions, so text
    /// that came from an end user must not be passed here. The run does not record the text. A replay, an automatic
    /// continuation after an interruption and a resumed approval run without it, so a run that depends on it cannot
    /// be repeated from its record. With <c>RecordSensitiveData</c> on, a trace can carry it as system instructions.
    /// </para>
    /// </remarks>
    public string? AdditionalInstructions { get; init; }

    /// <summary>
    /// The identifier of the run that started this run. <see langword="null"/>
    /// for the root run.
    /// </summary>
    /// <remarks>
    /// When it names the current run scope of the same tenant, the run inherits
    /// <see cref="RootRunId"/>, <see cref="Depth"/> (one below the parent),
    /// <see cref="Budget"/>, <see cref="SessionId"/> and <see cref="Culture"/> from that
    /// scope when they are not set. Outside that scope the parent is read from the run
    /// store: when the run's tenant has it, the run is placed one level below this run, with
    /// this run as its root. A parent of another tenant, inside its scope or outside, and a
    /// parent the store does not return are not recorded, and the run is a root.
    /// </remarks>
    public Guid? ParentRunId { get; init; }

    /// <summary>
    /// The identifier of the run at the root of the tree. <see langword="null"/> if the
    /// run itself is the root.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The value is denormalized: fetching a whole tree through <see
    /// cref="ParentRunId"/> would require a recursive query; a single indexed query on
    /// the root identifier is enough.
    /// </para>
    /// <para>
    /// When it is <see langword="null"/> on a run that names a parent, the root comes from
    /// the parent's run scope or, outside it, is <see cref="ParentRunId"/> itself. A root is
    /// kept only when it is a run of the run's own tenant (the current run scope names it, or
    /// the run store returns it); a run whose root is kept is never recorded as a root of its
    /// own: its depth is at least 1. A root that is not kept leaves the run a root.
    /// </para>
    /// </remarks>
    public Guid? RootRunId { get; init; }

    /// <summary>
    /// The depth in the tree. The root run is 0.
    /// </summary>
    /// <remarks>
    /// 0 or less means "not set": a run that names a parent is one level below it (the parent's
    /// depth plus one inside the parent's run scope, 1 outside it). A run left with neither a
    /// parent nor a root (none named, or none kept; see <see cref="ParentRunId"/>) is a root
    /// whatever this value is.
    /// </remarks>
    public int Depth { get; init; }

    /// <summary>
    /// The budget <strong>shared</strong> across the tree. If
    /// <see langword="null"/>, a run below a parent in the parent's run scope shares the
    /// parent's budget, and any other run produces a budget from its settings.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The object is the <em>same instance</em> at every run in the tree. If
    /// it were copied, each branch would get its own budget and the limit
    /// would lose its meaning.
    /// </para>
    /// <para>
    /// A run placed below a parent outside the parent's scope with no budget gets one of its
    /// own: its limits apply to it and to the runs it calls, and its tokens and cost are added to
    /// the quota counter of its own name as a child's (no run is counted). Pass the root's budget
    /// to keep the whole tree under one ceiling and one counter.
    /// </para>
    /// </remarks>
    public AgentRunBudget? Budget { get; init; }

    /// <summary>
    /// This run's kind. If <see langword="null"/>, the wrapper assumes
    /// <see cref="RunKind.Agent"/>.
    /// </summary>
    /// <remarks>
    /// The eval job processor gives <see cref="RunKind.Eval"/> for
    /// every case run; this lets <see cref="IRunStore.GetStatisticsAsync"/>
    /// exclude these synthetic calls from the summary.
    /// </remarks>
    public RunKind? Kind { get; init; }

    /// <summary>
    /// The definition version this run measures. If <see langword="null"/>,
    /// the wrapper uses the (current) version from the agent's catalog
    /// summary. For runs resolved by an A/B experiment, this field is
    /// filled in because the compiled agent's <em>actual</em> version may
    /// differ from the current one.
    /// </summary>
    public int? AgentVersion { get; init; }

    /// <summary>The identifier of the experiment this run belongs to. <see langword="null"/> for a non-experiment run.</summary>
    public Guid? ExperimentId { get; init; }

    /// <summary>
    /// The name of the experiment variant this run is assigned to. <see
    /// langword="null"/> for a non-experiment run.
    /// </summary>
    public string? Variant { get; init; }

    /// <summary>
    /// The identifier of the session at the root of the tree. Filled in for child runs;
    /// the root run reads its identifier from its own <c>AgentSession</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This field only feeds <c>AgentRunScope.SessionId</c>; it <strong>does not
    /// change</strong> a run record's <c>session_id</c> column. The two concepts are
    /// separate: the column says "the run was started with this session," while the
    /// scope says "content produced here belongs to this session." On a child agent
    /// call, MAF passes no session, but the produced attachment still belongs to the
    /// root session.
    /// </para>
    /// <para>
    /// This matters for retention: an attachment written without a session counts as
    /// orphaned, and the retention policy deletes it.
    /// </para>
    /// </remarks>
    public string? SessionId { get; init; }

    /// <summary>
    /// If this run is a replay, the source run's identifier. The
    /// value is written to the <c>runs.replay_of_run_id</c> column.
    /// </summary>
    /// <remarks>
    /// This field is meaningful only for the <strong>root</strong> run; a
    /// replay's child calls do not carry their own lineage.
    /// </remarks>
    public Guid? ReplayOfRunId { get; init; }

    /// <summary>
    /// If this run continues an interrupted run, the interrupted run's
    /// identifier. The value is written to the <c>runs.continued_from_run_id</c> column.
    /// </summary>
    /// <remarks>
    /// This field is meaningful only for the <strong>root</strong> run; a
    /// continuation's child calls do not carry their own lineage.
    /// </remarks>
    public Guid? ContinuedFromRunId { get; init; }

    /// <summary>
    /// Gets the work that must be DONE AND VISIBLE before the run is closed with
    /// <see cref="RunStatus.AwaitingApproval"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="RunStatus.AwaitingApproval"/> is TERMINAL and is the signal a
    /// consumer polls on. Whoever records the pending approval does so AFTER the
    /// agent call returns — but the run is closed INSIDE that call, so without this
    /// hook the status is published first and <c>GET /api/approvals/pending</c>
    /// answers an empty list for a run that already says it is waiting. The window
    /// was not a race: the order was fixed, so it was open on EVERY such run.
    /// </para>
    /// <para>
    /// The callback receives the messages the run produced and runs on BOTH the
    /// buffered and the streaming path, immediately before the terminal status is
    /// written. It runs only when the run actually ends by requesting approval;
    /// anything it throws fails the run, which is correct — a published
    /// <see cref="RunStatus.AwaitingApproval"/> whose approval was never recorded
    /// is unanswerable.
    /// </para>
    /// <para>
    /// The second parameter carries the <see cref="ToolApprovalPresentation"/> already
    /// resolved for each pending request, keyed by <c>ToolApprovalRequestContent.RequestId</c>
    /// — the same resolution the closing run event's payload was built from. A caller that
    /// also persists a <see cref="PendingApproval"/> row (as <c>AgentRunJobHandler</c> does)
    /// reads the presentation from here instead of resolving it a second time.
    /// </para>
    /// </remarks>
    public Func<IEnumerable<ChatMessage>, IReadOnlyDictionary<string, ToolApprovalPresentation?>, CancellationToken, ValueTask>? BeforePendingApprovalIsPublished { get; init; }

    /// <summary>
    /// The parameter values the run's agent was compiled with. <see langword="null"/>
    /// when the caller bound no values (and so recorded none).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Internal on purpose: the value is not an instruction to the recording
    /// wrapper, it is the record of an instruction already followed. The caller
    /// that compiled the agent (the <c>/run</c> endpoint, a job handler, a
    /// workflow step) passes the SAME dictionary it bound, and the wrapper writes
    /// it to <see cref="RunInputRecord.Parameters"/> so a replay and a resume run
    /// with the source run's values.
    /// </para>
    /// <para>
    /// Setting it on options for an agent that was NOT compiled with those values
    /// would record a claim the run never followed; there is no validation here.
    /// </para>
    /// </remarks>
    internal IReadOnlyDictionary<string, string>? ParameterValues { get; init; }

    /// <summary>
    /// Gets where <see cref="ParameterValues"/> came from. <see langword="null"/> reads as
    /// <see cref="ParameterValueSource.Client"/>: a surface that repeats the values of an earlier request does not know who
    /// wrote them, and the least trusted answer is the safe one.
    /// </summary>
    /// <remarks>
    /// Set by the surface that took the values from a request (a front end's, or the host's own code that stood in for it).
    /// Never inherited by a sub-run: a sub-agent receives no values.
    /// </remarks>
    internal ParameterValueSource? ParameterSource { get; init; }

    /// <summary>
    /// Gets the culture the run's agent was resolved with. <see langword="null"/> when none was requested.
    /// </summary>
    /// <remarks>
    /// Internal for the reason <see cref="ParameterValues"/> is: it is the record of a choice already made, not an
    /// instruction to the recording wrapper. The caller that resolved the agent with a culture (the run endpoint, the
    /// queued run) passes the SAME text, and the run's scope hands it to every sub-agent the run calls
    /// (<c>AgentRunScope.Culture</c>). A sub-run's options carry the parent scope's value. The recording wrapper writes
    /// it to <see cref="RunRecord.Culture"/>, and a run Tracon starts from that run passes it here again.
    /// </remarks>
    internal string? Culture { get; init; }

    /// <summary>
    /// Gets the model options a sub-run was given for this run only, passed on to the agent as
    /// <c>ChatClientAgentRunOptions</c>.
    /// </summary>
    /// <remarks>
    /// A workflow step is Tracon's sub-agent wrapper, and the wrapper builds these options itself.
    /// Microsoft Agent Framework's handoff step gives its agent the handoff tools and instructions on
    /// <c>ChatClientAgentRunOptions</c>; without this member the wrapper dropped them, and no workflow
    /// handed off. The wrapper checks them with the same rule as a caller's own run options. A caller
    /// adds instructions through <see cref="AdditionalInstructions"/>, which follow these.
    /// </remarks>
    internal ChatOptions? ChatOptions { get; init; }

    /// <summary>
    /// Gets whether a tool approval the run asks for suspends the WORKFLOW that called it
    /// instead of failing the run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Set only by a workflow step's sub-agent wrapper. A sub-run that ends by asking for approval
    /// is <see cref="RunStatus.Failed"/>, because an agent tree cannot wait in its middle. A workflow can:
    /// Microsoft Agent Framework turns the request into an external request, the workflow stops at its checkpoint,
    /// and the answer continues it on a new run. The step's row then closes <see cref="RunStatus.AwaitingApproval"/>,
    /// the way a root run's does.
    /// </para>
    /// <para>
    /// It is not inherited: the wrapper of a sub-agent the step's agent calls builds its own options
    /// without it, so a sub-agent's approval is still refused below the step.
    /// </para>
    /// </remarks>
    internal bool SuspendsWorkflowOnApproval { get; init; }

    /// <summary>
    /// Gets whether the run's start was already asked of the tree's quota by the caller that built these options (the
    /// agent call path), so the run does not ask a second time.
    /// </summary>
    /// <remarks>Internal: a caller outside Tracon cannot claim it asked.</remarks>
    internal bool TreeStartAdmitted { get; init; }

    /// <summary>
    /// Gets the anchor of the workflow session <see cref="SessionId"/> names, or <see langword="null"/> when the id is
    /// not a workflow's session.
    /// </summary>
    /// <remarks>
    /// A workflow run's session id is its own and never gets a session record; its anchor is the root workflow run
    /// that carries it. Every run below the workflow (an agent step, the sub-agents it calls) inherits the id and the
    /// same anchor. Conversation memory and the session workspace keep nothing under the id until the anchor is
    /// written (<see cref="WorkflowSessionAnchor.IsWritten"/>), because session delete and retention find what was kept
    /// through that row.
    /// </remarks>
    internal WorkflowSessionAnchor? WorkflowSession { get; init; }

    /// <summary>Gets whether <see cref="SessionId"/> names a workflow's session (see <see cref="WorkflowSession"/>).</summary>
    internal bool IsWorkflowSession => WorkflowSession is not null;

    /// <summary>
    /// Gets the session of the root run that this run, or a run below it, keeps files for: the object that
    /// <c>AgentSessionManager</c> opened, so that the first change to those files can give the session its record.
    /// </summary>
    /// <remarks>
    /// MAF passes no session to a sub-agent, so a run below the root inherits the root's: the files it writes belong to
    /// the root's session, and so does the record that has to exist for them.
    /// </remarks>
    internal AgentSession? RecordSession { get; init; }

    /// <summary>
    /// Gets whether the caller of this run can answer a tool's request for user input
    /// (MCP elicitation) on the next turn of the session.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Set only by the management API's run endpoint and the AG-UI endpoint, whose responses carry the
    /// request and whose next request carries the answer. Every other surface leaves it off, and an MCP
    /// server's request on such a run gets an explicit <c>decline</c>: an OpenAI-compatible
    /// call, an A2A task, an MCP tool call and a queued run have no channel for the answer.
    /// </para>
    /// <para>
    /// Never inherited: a sub-agent cannot suspend its parent's tree (the rule that governs approvals), so the wrapper of
    /// a sub-agent builds its own options without it.
    /// </para>
    /// </remarks>
    internal bool AcceptsToolInput { get; init; }

    /// <summary>
    /// Gets the user's answers to earlier tool input requests, keyed by the call identity of the call
    /// that replays the suspended tool call.
    /// </summary>
    /// <remarks>
    /// The call that was suspended runs again from its start: the tool wrapper answers the server's
    /// request with the answer given to that very question (matched by the digest of its message and
    /// fields) instead of asking the user again. A question the answer was not given to, and a second
    /// request of the same call, are declined: a call is suspended at most once.
    /// </remarks>
    internal IReadOnlyDictionary<string, IReadOnlyList<ToolInputAnswer>>? ToolInputAnswers { get; init; }

    /// <summary>
    /// Gets the callback that runs immediately before a run closes
    /// <see cref="RunStatus.AwaitingInput"/> because a tool asked for user input.
    /// </summary>
    /// <remarks>
    /// The same moment and the same guarantee as <see cref="BeforePendingApprovalIsPublished"/>:
    /// the request is announced to the caller before the terminal status is visible, and a
    /// failure fails the run, because a published status whose request nobody saw cannot be answered.
    /// </remarks>
    internal Func<IReadOnlyList<PendingToolInput>, CancellationToken, ValueTask>? BeforePendingToolInputIsPublished { get; init; }

    /// <summary>
    /// Gets the callback that receives the <see cref="RunEventType.LoopIterationCompleted"/> event of this run's
    /// harness loop right after the run recorded it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The native agent stream sets it to mirror the event as a <c>loop.iteration-completed</c> frame, so the
    /// frame carries the very event <c>GET /api/runs/{id}/events</c> serves. It runs on the loop evaluator's
    /// own flow, between two iterations, and only when the run records its events: a run with no event writer
    /// has no event to hand over. A failure of the callback is not a criterion failure; it ends the run like
    /// any other failure of the stream.
    /// </para>
    /// <para>
    /// Never inherited: it reaches the scope of the root run only, so a sub-agent's loop writes to its own
    /// run and to nobody's stream.
    /// </para>
    /// </remarks>
    internal Func<RunEvent, CancellationToken, ValueTask>? AfterLoopIterationRecorded { get; init; }

    /// <summary>
    /// Gets the callback the model pipeline hands each recorded <see cref="RunEventCustomTypes.ClientCallWithheld"/> event to.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The AG-UI endpoint sets it to send the event as a <c>CUSTOM</c> event of its stream, between the answer and the end of the
    /// run, so a front end learns that a client call was held back without reading the run's events. It runs on the flow of the
    /// model call and only when the run records its events. A failure of the callback is logged and the answer goes on: a
    /// notice never costs the run its answer.
    /// </para>
    /// <para>
    /// Never inherited: it reaches the scope of the root run only.
    /// </para>
    /// </remarks>
    internal Func<RunEvent, CancellationToken, ValueTask>? AfterClientCallWithheldRecorded { get; init; }

    /// <summary>
    /// Gets the callback that receives each live signal of this run right after the run recorded it: the reserved
    /// <c>Custom</c> events a stream shows while the run goes on (citation, content, context and tool progress).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The streaming surfaces (the native agent stream and AG-UI) set it. The run's event writer calls it, one
    /// signal at a time and in record order, with the event exactly as recorded, so what a client sees live
    /// carries the same redaction as the record. A callback that fails or takes longer than the sink timeout is
    /// switched off for the run and logged; the run goes on. A cancellation of the caller is not swallowed.
    /// </para>
    /// <para>
    /// Never inherited: it reaches the writer of the root run only.
    /// </para>
    /// </remarks>
    internal Func<RunEvent, CancellationToken, ValueTask>? AfterLiveSignalRecorded { get; init; }

    /// <inheritdoc />
    /// <remarks>
    /// Cloning preserves all fields. Otherwise, a middleware layer copying
    /// the options would silently drop the identifier, and the wrapper would
    /// generate its own — the identifier reported to the client would then
    /// correspond to no record at all. The same trap is more insidious for
    /// the tree fields: a dropped <see cref="Depth"/> value silently disables
    /// recursion protection.
    /// </remarks>
    public override AgentRunOptions Clone() => new TraconRunOptions(this);
}
