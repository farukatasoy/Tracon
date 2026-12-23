namespace Tracon;

/// <summary>
/// One declarative stop criterion of the harness loop (see <c>LoopSettings</c>).
/// </summary>
/// <remarks>
/// <para>
/// A criterion carries <strong>data only</strong>, never code. That is the same
/// boundary tools and eval checks live behind: a definition can arrive from the
/// management API, and an interface-authored definition must never be able to
/// define behavior. A criterion whose logic is written in code is registered
/// with <c>ITraconBuilder.AddLoopEvaluator(kind, evaluator)</c> and is
/// referenced here by its registered <c>Kind</c> name alone.
/// </para>
/// <para>
/// Five kinds are built in. Each reads only the fields listed for it, and
/// ignores the rest:
/// </para>
/// <list type="table">
///   <listheader><term>Kind</term><description>Fields it reads</description></listheader>
///   <item>
///     <term><c>completionMarker</c></term>
///     <description>
///     <c>Marker</c> (required). The loop stops once the agent's answer
///     contains that text.
///     </description>
///   </item>
///   <item>
///     <term><c>todoCompletion</c></term>
///     <description>
///     <c>Modes</c> (optional). The loop stops once the agent's todo list
///     has no open item left. The agent needs its todo provider
///     (<c>HarnessSettings.DisableTodoProvider</c> off).
///     </description>
///   </item>
///   <item>
///     <term><c>aiJudge</c></term>
///     <description>
///     <c>JudgeCriteria</c> (required) and <c>JudgeInstructions</c>
///     (optional). A judge model decides whether the work is finished.
///     </description>
///   </item>
///   <item>
///     <term><c>backgroundTaskCompletion</c></term>
///     <description>
///     None. The loop stops once no background task is still running. The
///     agent needs a callable agent it runs in the background.
///     </description>
///   </item>
///   <item>
///     <term><c>agentReview</c></term>
///     <description>
///     <c>ReviewerAgent</c> (required) and <c>ReviewerAgentVersion</c>
///     (optional). Another agent of the catalog reads the draft and approves it
///     or sends feedback back. It runs as a child run of the run being evaluated.
///     </description>
///   </item>
/// </list>
/// <para>
/// A <c>todoCompletion</c> or <c>backgroundTaskCompletion</c> criterion on an agent without the provider it reads
/// fails on every iteration. Saving such a definition is refused with the code <c>loop_criterion_unavailable</c>;
/// when the definition names an agent extension, which may add the provider, the report warns instead. A definition
/// that is already stored, or written in code, still compiles and logs a warning.
/// </para>
/// <para>
/// An unknown <c>Kind</c> is <strong>rejected</strong> when the agent is
/// built, with <c>TraconCompilationException</c>; it is never ignored.
/// A silently ignored stop criterion is a loop with no stop criterion.
/// </para>
/// </remarks>
public sealed record LoopCriterion
{
    /// <summary>
    /// Gets the criterion kind: <c>completionMarker</c>, <c>todoCompletion</c>,
    /// <c>aiJudge</c>, <c>backgroundTaskCompletion</c>, <c>agentReview</c>, or a kind
    /// registered in code with <c>AddLoopEvaluator</c>.
    /// </summary>
    public required string Kind { get; init; }

    /// <summary>
    /// Gets the completion marker text. Read by <c>completionMarker</c> only,
    /// where it is required.
    /// </summary>
    public string? Marker { get; init; }

    /// <summary>
    /// Gets the criteria the judge model scores the answer against. Read by
    /// <c>aiJudge</c> only, where at least one entry is required.
    /// </summary>
    public IReadOnlyList<string> JudgeCriteria { get => field ?? []; init; }

    /// <summary>
    /// Gets the extra instructions handed to the judge model. Read by
    /// <c>aiJudge</c> only.
    /// </summary>
    public string? JudgeInstructions { get; init; }

    /// <summary>
    /// Gets the agent modes the criterion applies to. Read by
    /// <c>todoCompletion</c> only.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The names of the harness's modes: those of <c>HarnessSettings.Modes</c>, or the framework's
    /// <c>plan</c> and <c>execute</c> when the definition names none. Empty applies the criterion in every mode.
    /// </para>
    /// <para>
    /// Names are matched with exact case. Saving a definition that names a mode the agent does not have, or any
    /// mode while <c>HarnessSettings.DisableAgentModeProvider</c> is set and the definition names no extension, is
    /// refused with the code <c>loop_criterion_mode_unknown</c>. A definition that is already stored, or written in
    /// code, still compiles and logs a warning.
    /// </para>
    /// <para>
    /// An agent extension may set the modes of a definition that names none, or add a mode provider of its own when
    /// the harness's one is off. Such a definition is not refused at save: the validation report warns for a name
    /// other than <c>plan</c> and <c>execute</c>, or for every name when the harness's provider is off, and the
    /// compiled agent logs a warning for a name that is not one of its modes.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> Modes { get => field ?? []; init; }

    /// <summary>
    /// Gets the name of the reviewer agent. Read by <c>agentReview</c> only, where it is required.
    /// </summary>
    /// <remarks>
    /// The reviewer is an agent of the catalog, resolved on every iteration. It answers with a
    /// JSON object, <c>{"approved": true|false, "feedback": "..."}</c>; give the reviewer that
    /// answer shape as its own response format.
    /// </remarks>
    public string? ReviewerAgent { get; init; }

    /// <summary>
    /// Gets the version of the reviewer agent. Read by <c>agentReview</c> only;
    /// <see langword="null"/> runs the reviewer's current version.
    /// </summary>
    /// <remarks>
    /// The same meaning as <c>WorkflowNodeReference.AgentVersion</c>: a number of 1 or more. An agent
    /// defined in code keeps no version history, so a version for one is refused.
    /// </remarks>
    public int? ReviewerAgentVersion { get; init; }
}
