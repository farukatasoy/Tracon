using System.ComponentModel;
using System.Text.Json;

namespace Tracon;

/// <remarks>
/// <see cref="WorkflowFunctionDescriptor"/> carries <see cref="Type"/>
/// properties, and <c>System.Text.Json</c> refuses to serialize a
/// <see cref="Type"/> instance (measured: <c>NotSupportedException</c>) - the
/// HTTP layer projects the CLR type down to its display name instead.
/// </remarks>
[Description("Wire-safe view of a registered function node.")]
internal sealed record WorkflowFunctionResponse
{
    [Description("The function's unique name.")]
    public required string Name { get; init; }

    [Description("The short description of what the function does.")]
    public string? Description { get; init; }

    [Description("The display name of the CLR type the function accepts.")]
    public required string InputType { get; init; }

    [Description("The display name of the CLR type the function returns.")]
    public required string OutputType { get; init; }

    /// <remarks>
    /// For display: it lists the member names, their types and which are required,
    /// so a form or an operator can write a valid object. The save endpoint does the
    /// checking, by reading the object into the function's settings type. A settings
    /// type whose schema could not be produced is the bare <c>{"type":"object"}</c>,
    /// never <see langword="null"/>.
    /// </remarks>
    [Description(
        "The JSON schema of the settings a node of this function takes, or\n" +
        "`null` when the function takes none (a node of it must carry\n" +
        "no `settings`).")]
    public JsonElement? SettingsSchema { get; init; }

    [Description(
        "The timeout the function was registered with: the longest one call may take when\n" +
        "its node sets no `timeout` of its own. `null` when the\n" +
        "function has no time limit of its own.")]
    public TimeSpan? Timeout { get; init; }

    /// <summary>Projects a descriptor into its wire-safe view.</summary>
    /// <param name="descriptor">The descriptor to project.</param>
    public static WorkflowFunctionResponse From(WorkflowFunctionDescriptor descriptor)
        => new()
        {
            Name = descriptor.Name,
            Description = descriptor.Description,
            InputType = descriptor.InputType.FullName ?? descriptor.InputType.Name,
            OutputType = descriptor.OutputType.FullName ?? descriptor.OutputType.Name,

            // An unset element is the one kind System.Text.Json cannot write, and one
            // descriptor carrying it would fail the whole function list.
            SettingsSchema = descriptor.SettingsSchema is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } schema
                ? schema
                : null,
            Timeout = descriptor.Timeout,
        };
}

/// <remarks>
/// The name comes from the <em>path</em>, not the body. Having two sources
/// would raise the question of which one wins when they conflict.
/// </remarks>
[Description("Request to save a workflow definition.")]
internal sealed record WorkflowSaveRequest
{
    [Description("Name shown in the UI.")]
    public string? DisplayName { get; init; }

    [Description("Short description of what the workflow does.")]
    public string? Description { get; init; }

    [Description("Built-in pattern to use.")]
    public WorkflowKind Kind { get; init; }

    [Description("Names of agents to add to the graph.")]
    public IReadOnlyList<string>? AgentNames { get; init; }

    [Description(
        "Ordered agent/function node list for a Sequential workflow that mixes\n" +
        "function nodes in with agents. Mutually exclusive with\n" +
        "AgentNames; leave both empty or set only one.")]
    public IReadOnlyList<WorkflowNodeReference>? Nodes { get; init; }

    [Description("Name of the manager agent. Only for WorkflowKind.Magentic.")]
    public string? ManagerAgentName { get; init; }

    [Description("Maximum number of turns.")]
    public int? MaxIterations { get; init; }

    [Description("Handoff instructions. Only for WorkflowKind.Handoff.")]
    public string? HandoffInstructions { get; init; }

    /// <remarks>
    /// Replaced as a whole on every save, like every other field: a client that does not send the list
    /// resets the workflow to the star.
    /// </remarks>
    [Description(
        "Who may hand off to whom. Only for WorkflowKind.Handoff. Each entry is an edge: the `from` agent\n" +
        "may hand off to the `to` agent, with an optional `reason` the model reads. Leave it empty and the\n" +
        "first agent hands off to every other agent and none of them hands off. A list replaces the star:\n" +
        "only the listed edges exist. Both names must be in `agentNames`, a pair may appear once, the first\n" +
        "agent needs an edge out of it, and every agent must be reachable from the first one.")]
    public IReadOnlyList<WorkflowHandoff>? Handoffs { get; init; }

    [Description(
        "The most handoffs one run may make. Only for WorkflowKind.Handoff. Leave it out for 10. The\n" +
        "handoff that would go past the limit ends the run as failed with the error type\n" +
        "`handoff_limit_exceeded`.")]
    public int? MaxHandoffs { get; init; }

    [Description(
        "How many rounds without progress the manager tolerates before it replans, from 1. Only for\n" +
        "WorkflowKind.Magentic. Leave it out for the framework's own value (3).")]
    public int? MaxStalls { get; init; }

    [Description(
        "How many times the manager may replan before the orchestration stops, from 1. Only for\n" +
        "WorkflowKind.Magentic. Leave it out for no limit. The task ends as completed, with a final message\n" +
        "that says it stopped at the reset limit, at the first round after the last replan.")]
    public int? MaxResets { get; init; }

    [Description(
        "Whether the manager agent's plan must be approved by a human. Only for\n" +
        "WorkflowKind.Magentic.")]
    public bool RequirePlanApproval { get; init; }

    [Description(
        "The run parameters the workflow accepts. Leave empty for a workflow that\n" +
        "takes none. Replaced as a whole on every save, like every other field.")]
    public IReadOnlyList<AgentParameter>? Parameters { get; init; }

    /// <remarks>
    /// A value above the installation's run timeout is refused unless the host sets a
    /// higher ceiling (<c>Tracon:Workflows:MaxRunTimeout</c>); see
    /// <see cref="WorkflowDefinition.RunTimeout"/>.
    /// </remarks>
    [Description(
        "The longest time one run of this workflow may take, as `hh:mm:ss`. Leave it\n" +
        "out to use the installation's `Tracon:Workflows:RunTimeout`.")]
    public TimeSpan? RunTimeout { get; init; }

    /// <remarks>
    /// Replaced on every save like every other field, so a client that does not send it resets
    /// the workflow to <see cref="WorkflowResponseMode.Branch"/>. A run that is waiting keeps the
    /// mode of the version it recorded.
    /// </remarks>
    [Description(
        "How the workflow treats more than one answer to the same pending human request.\n" +
        "Leave it out for WorkflowResponseMode.Branch, where every answer opens a\n" +
        "new run; WorkflowResponseMode.SingleAnswer allows one answer per request.")]
    public WorkflowResponseMode ResponseMode { get; init; }

    /// <remarks>
    /// When the time passes the run that waits is closed and its stored rows can be released by
    /// retention; see <see cref="WorkflowDefinition.RequestTimeout"/>. Replaced on every save like
    /// every other field, so a client that does not send it removes the limit. A run that is
    /// waiting keeps the limit of the version it recorded.
    /// </remarks>
    [Description(
        "How long a human request of this workflow may wait for an answer, as `d.hh:mm:ss`,\n" +
        "from one minute to 365 days. Leave it out and a request waits without limit.")]
    public TimeSpan? RequestTimeout { get; init; }

    /// <summary>Converts the request into a persistable definition.</summary>
    /// <param name="name">The workflow name, taken from the path.</param>
    /// <returns>A definition ready to be validated and saved.</returns>
    public WorkflowDefinition ToDefinition(string name)
        => new()
        {
            Name = name,
            DisplayName = DisplayName,
            Description = Description,
            Kind = Kind,
            AgentNames = AgentNames ?? [],
            Nodes = Nodes ?? [],
            ManagerAgentName = ManagerAgentName,
            MaxIterations = MaxIterations,
            HandoffInstructions = HandoffInstructions,
            Handoffs = Handoffs ?? [],
            MaxHandoffs = MaxHandoffs,
            MaxStalls = MaxStalls,
            MaxResets = MaxResets,
            RequirePlanApproval = RequirePlanApproval,
            Parameters = Parameters ?? [],
            RunTimeout = RunTimeout,
            ResponseMode = ResponseMode,
            RequestTimeout = RequestTimeout,
        };
}

[Description("Request to run a workflow.")]
internal sealed record WorkflowRunHttpRequest
{
    [Description("User message to feed into the graph.")]
    public string? Message { get; init; }

    [Description(
        "Identifier of the execution session. If left empty, one is generated.\n" +
        "Checkpoints are grouped under this value.")]
    public string? SessionId { get; init; }

    [Description(
        "Values for the parameters the workflow declares, by name. A missing\n" +
        "required value, an undeclared name or an over-long value is refused with\n" +
        "`400` before the stream starts. Every agent step receives the values\n" +
        "its own schema declares.")]
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }
}

/// <remarks>
/// The list never reads a checkpoint's state (<see cref="IWorkflowCheckpointStore.ListByRunAsync"/>),
/// so the response does not carry the store's empty placeholder for it either.
/// </remarks>
[Description("One checkpoint of a workflow run: a point the run can be resumed from. It carries no state.")]
internal sealed record WorkflowCheckpointSummary
{
    [Description("Identifier of the checkpoint. A resume and an answer take it as `checkpointId`.")]
    public required string CheckpointId { get; init; }

    [Description("Identifier of the checkpoint before this one, or `null` for the first one.")]
    public string? ParentCheckpointId { get; init; }

    [Description("When the checkpoint was written (UTC).")]
    public required DateTimeOffset CreatedAt { get; init; }

    [Description(
        "The Microsoft Agent Framework package version that wrote the checkpoint, or `null` for\n" +
        "a checkpoint that recorded none.")]
    public string? StateMafVersion { get; init; }

    /// <summary>Projects a stored checkpoint into what a caller chooses it by.</summary>
    /// <param name="record">The stored checkpoint.</param>
    public static WorkflowCheckpointSummary From(WorkflowCheckpointRecord record)
        => new()
        {
            CheckpointId = record.CheckpointId,
            ParentCheckpointId = record.ParentCheckpointId,
            CreatedAt = record.CreatedAt,
            StateMafVersion = record.StateMafVersion,
        };
}

[Description("Request to resume a workflow from a checkpoint.")]
internal sealed record WorkflowResumeHttpRequest
{
    [Description(
        "Identifier of the checkpoint to resume from. If left empty, the run's\n" +
        "most recent checkpoint is used.")]
    public string? CheckpointId { get; init; }

    /// <remarks>
    /// A version the workflow does not have is refused with <c>400</c>; the run never
    /// falls back to the current definition. A version whose graph differs from the one the
    /// checkpoint was written with fails the run with "the graph's structure differs".
    /// </remarks>
    [Description(
        "The version of the workflow's stored definition to resume with. Leave it out to\n" +
        "resume with the version the run recorded, so an edit made while the run waited does\n" +
        "not change what resumes.")]
    public int? DefinitionVersion { get; init; }
}

/// <remarks>
/// Which field is read is determined by the port's response type; the server
/// reports this in the <see cref="WorkflowPendingRequest.Form"/> field. A
/// response that cannot be translated is rejected with <c>400</c> — silently
/// accepting a response of the wrong type would break execution at a point
/// that is hard to understand.
/// </remarks>
[Description("Response to a pending human input request.")]
internal sealed record WorkflowRespondHttpRequest
{
    [Description("Identifier of the request being answered.")]
    public required string RequestId { get; init; }

    [Description(
        "Yes/no response. In a plan approval, `true` approves\n" +
        "the plan; `false` sends it back with the correction in\n" +
        "the `Text` field. In a tool approval it approves or refuses the tool call.")]
    public bool? Approved { get; init; }

    [Description(
        "Text response; in a plan approval this is the correction instruction, in a tool approval the\n" +
        "reason the model reads.")]
    public string? Text { get; init; }

    [Description("Free-form response body. Resolved against the port's response type. A tool approval takes none.")]
    public JsonElement? Data { get; init; }

    [Description(
        "Only for a tool approval answered with `approved: true`: also saves the approval as a rule, so the\n" +
        "same agent is not asked again for this tool. Any other use is refused with `400`.")]
    public bool? Remember { get; init; }

    [Description(
        "Identifier of the checkpoint to resume. If left empty, the run's most\n" +
        "recent checkpoint is used.")]
    public string? CheckpointId { get; init; }

    [Description(
        "The version of the workflow's stored definition to continue with. Leave it out to\n" +
        "continue with the version the waiting run recorded. It behaves like\n" +
        "`definitionVersion` on a resume.")]
    public int? DefinitionVersion { get; init; }
}

[Description("Request to release a locked answer of a workflow request.")]
internal sealed record WorkflowResponseAbandonHttpRequest
{
    [Description(
        "Why the answer is released. It is written to the audit entry, so do not put a secret or\n" +
        "personal data in it. At most 256 characters.")]
    public string? Reason { get; init; }
}

[Description("Request to roll a workflow definition back to a previous version.")]
internal sealed record WorkflowRollbackRequest
{
    [Description("Version number to roll back to.")]
    public required int Version { get; init; }
}

[Description(
    "Raw JSON response for comparing two workflow definition versions. The diff is not\n" +
    "computed on the server; the client compares the two definitions field by field.")]
internal sealed record WorkflowVersionDiffResponse
{
    [Description("Left (usually older) side of the comparison.")]
    public required WorkflowDefinition Left { get; init; }

    [Description("Right (usually newer) side of the comparison.")]
    public required WorkflowDefinition Right { get; init; }
}
