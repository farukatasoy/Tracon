namespace Tracon;

/// <summary>Summary of a run. It acts as the header of the event stream.</summary>
public sealed record RunRecord
{
    /// <summary>Gets the run id. A time-ordered UUID (v7).</summary>
    public required Guid Id { get; init; }

    /// <summary>
    /// Gets the name of the agent that ran. For workflow runs this is the workflow
    /// name, and for step runs the name the host gave the step: the existing lists,
    /// statistics and user interface read this column, and leaving it empty would show
    /// those rows without a name.
    /// </summary>
    public required string AgentName { get; init; }

    /// <summary>Gets whether this row records an agent, a workflow, an eval case or a step.</summary>
    public RunKind Kind { get; init; }

    /// <summary>
    /// Gets the name of the workflow. Populated only on
    /// <see cref="RunKind.Workflow"/> rows.
    /// </summary>
    public string? WorkflowName { get; init; }

    /// <summary>Gets the current status of the run.</summary>
    public required RunStatus Status { get; init; }

    /// <summary>Gets the start time (UTC).</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>Gets the completion time (UTC), or <see langword="null"/> while the run is in flight.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>Gets the tenant the run belongs to.</summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Gets the user the run belongs to, or <see langword="null"/> when it was
    /// not known.
    /// </summary>
    /// <remarks>
    /// The value is opaque and comes from
    /// <see cref="IRunAttributionContext"/>, never from the request body. Rows
    /// written before the column existed hold <see langword="null"/>; they are
    /// not backfilled.
    /// </remarks>
    public string? UserId { get; init; }

    /// <summary>
    /// Gets the labels the run carries, or <see langword="null"/> when it
    /// carries none.
    /// </summary>
    /// <remarks>
    /// A query dimension only. Labels never become metric tags — see
    /// <see cref="IRunAttributionContext.Labels"/>.
    /// </remarks>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>Gets the id of the session that was used.</summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Gets the model used by the run. Cost and per-model reports need it. It is
    /// <see langword="null"/> when the agent definition carries no model.
    /// </summary>
    public string? ModelId { get; init; }

    /// <summary>
    /// Gets the provider of <c>ModelId</c>, or <see langword="null"/> for
    /// a row written before this column existed. Rows written before are not
    /// backfilled — see <c>POST /api/stats/recalculate-costs</c>.
    /// </summary>
    public string? ModelProvider { get; init; }

    /// <summary>Gets whether the run streamed.</summary>
    public bool IsStreaming { get; init; }

    /// <summary>Gets the token usage, or <see langword="null"/> when the provider reported none.</summary>
    public RunUsage? Usage { get; init; }

    /// <summary>Gets the error information, or <see langword="null"/> when the run ended without one.</summary>
    /// <remarks>
    /// Always set for <see cref="RunStatus.Failed"/>. A <see cref="RunStatus.Canceled"/> run carries one when the stop
    /// was not asked for: the run's own timeout, the time limit of the job that ran it
    /// (<see cref="TraconErrorTypes.JobMaxDurationExceeded"/>), or, for a queued run, its host stopping or its job's lease
    /// going to another worker (<see cref="TraconErrorTypes.Interrupted"/>; the job may continue the work: a queued agent
    /// run's next attempt opens this row again under the same id, a queued workflow run is continued under a new id). A
    /// run somebody cancelled carries none and has <see cref="CancelRequestedAt"/> set instead.
    /// </remarks>
    public RunError? Error { get; init; }

    /// <summary>Gets the number of events written for this run.</summary>
    public long EventCount { get; init; }

    /// <summary>
    /// Gets the id of the run that started this one, or <see langword="null"/> for a
    /// root run.
    /// </summary>
    public Guid? ParentRunId { get; init; }

    /// <summary>
    /// Gets the id of the run at the root of the tree. <see langword="null"/> for a
    /// root run and always populated for a child run.
    /// </summary>
    /// <remarks>
    /// Denormalized on purpose: a whole tree is fetched with a single indexed query
    /// on this column, with no recursive CTE over <see cref="ParentRunId"/>.
    /// </remarks>
    public Guid? RootRunId { get; init; }

    /// <summary>Gets the depth in the tree. The root run is 0.</summary>
    public int Depth { get; init; }

    /// <summary>Gets the definition version this run measured, or <see langword="null"/> when unknown.</summary>
    public int? AgentVersion { get; init; }

    /// <summary>Gets the experiment this run belongs to, or <see langword="null"/> outside an experiment.</summary>
    public Guid? ExperimentId { get; init; }

    /// <summary>Gets the experiment variant this run was assigned to, or <see langword="null"/> outside an experiment.</summary>
    public string? Variant { get; init; }

    /// <summary>Gets the number of <em>direct</em> child runs.</summary>
    public int ChildRunCount { get; init; }

    /// <summary>
    /// Gets the total token usage of this run and every run below it.
    /// </summary>
    /// <remarks>
    /// This <strong>must not be added</strong> to <see cref="Usage"/>: the value
    /// already includes <see cref="Usage"/>. For a run without children the two are
    /// equal. The user interface shows them in separate columns, because "what did
    /// this run spend" and "what did this request spend in total" are different
    /// questions.
    /// </remarks>
    public RunUsage? TreeUsage { get; init; }

    /// <summary>
    /// Gets the run's own cost. <see langword="null"/> when the model is unknown;
    /// when the model is known the value is populated even if the price is not.
    /// </summary>
    /// <remarks>
    /// A stored run is priced when it carries a pricing source. Tracon writes the amounts and the source in one
    /// statement, so a row has both or neither; a row that holds amounts but no source (written by something
    /// other than Tracon) reads as <see langword="null"/> here.
    /// </remarks>
    public RunCost? Cost { get; init; }

    /// <summary>
    /// Gets the total cost of this run and every run below it.
    /// </summary>
    /// <remarks>
    /// This <strong>must not be added</strong> to <see cref="Cost"/>: the value
    /// already includes the run's own cost, for the same reason as
    /// <see cref="TreeUsage"/>. For a run without children the two are equivalent.
    /// </remarks>
    public RunTreeCost? TreeCost { get; init; }

    /// <summary>
    /// Gets what this run itself reported as spent that is not tokens — the amounts its
    /// workflow function nodes, tools and media service calls reported. <see langword="null"/> when it
    /// reported nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A snapshot written when the run closes. It is a total of its own and not a term
    /// of <see cref="RunCost.Total"/>; <see cref="RunSpend"/> adds the two.
    /// </para>
    /// <para>
    /// Rows written before the column existed hold <see langword="null"/>; they are not
    /// backfilled (nobody reported a number for them).
    /// </para>
    /// </remarks>
    public RunNonTokenCost? NonTokenCost { get; init; }

    /// <summary>
    /// Gets the reported non-token cost of this run and every run below it.
    /// </summary>
    /// <remarks>
    /// This <strong>must not be added</strong> to <see cref="NonTokenCost"/>: the value
    /// already includes the run's own share, for the same reason as
    /// <see cref="TreeCost"/>.
    /// </remarks>
    public RunNonTokenCost? TreeNonTokenCost { get; init; }

    /// <summary>
    /// Gets the source run id when this run is a replay, otherwise
    /// <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// The lineage is one-way: the source run is <strong>immutable</strong> and does
    /// not know which runs replay it. Every replay of a source is found through this
    /// column.
    /// </remarks>
    public Guid? ReplayOfRunId { get; init; }

    /// <summary>
    /// Gets the id of the run this one continues after an interruption, or
    /// <see langword="null"/> for a run that is not a continuation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A continuation is a NEW root run in the SAME session; it is not a child of
    /// the interrupted run (<see cref="Depth"/> does not increase for it).
    /// Orphaned-run reconciliation opens one for an agent run, and a queued
    /// workflow's job opens one when it resumes an interrupted workflow run.
    /// A workflow run that an operator resumes records the run it resumes the same way.
    /// A workflow run that answers a person's request does not: it names the run that
    /// waited in its own history.
    /// </para>
    /// <para>
    /// The link points back. To walk a chain forward, query
    /// <see cref="RunQuery.ContinuedFromRunId"/>
    /// (<c>GET /api/runs?continuedFromRunId=</c>).
    /// </para>
    /// </remarks>
    public Guid? ContinuedFromRunId { get; init; }

    /// <summary>
    /// Gets the time an operator first requested this run's cancellation, or
    /// <see langword="null"/> when none was requested.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The cancel endpoint writes it when the run is executing on ANOTHER instance
    /// (<see cref="IRunStore.RequestCancellationAsync"/>). The instance that owns the run
    /// reads it on its next heartbeat, so the run ends up to
    /// <see cref="RunReconciliationOptions.HeartbeatInterval"/> later. The value explains a
    /// run that is still <c>Running</c> after the cancel call returned <c>202</c>.
    /// </para>
    /// <para>
    /// Every cancellation through <see cref="IRunCancellationService"/> that reaches the run writes it too, whatever holds it: its
    /// queued job, this process, or nothing because the run waits for a person. It is written before the cancel reaches
    /// the run, so a sink or a reader of the closed run finds it (a store that could not write it is logged). It tells a
    /// cancellation somebody asked for from a stop nobody asked for, which carries <see cref="Error"/> instead. The value
    /// stays on the row after the run ends. Rows written before the column existed hold <see langword="null"/>.
    /// </para>
    /// </remarks>
    public DateTimeOffset? CancelRequestedAt { get; init; }

    /// <summary>
    /// Gets the culture the run was requested with, exactly as the caller wrote it (for example <c>"tr"</c> or
    /// <c>"tr-TR"</c>), or <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It selects the entry of <see cref="AgentDefinition.InstructionsByCulture"/> the run's instructions come from. A
    /// run that Tracon starts from this one — the continuation after an approval decision, an automatic continuation
    /// after a crash, and a replay — runs with the same culture. A sub-agent run stores the culture it inherited from
    /// the run that called it.
    /// </para>
    /// <para>
    /// <see langword="null"/> when no culture was requested, when the value was longer than the store holds, and on
    /// every row written before the column existed. A run Tracon starts from such a row runs on the default
    /// instructions.
    /// </para>
    /// </remarks>
    public string? Culture { get; init; }
}
