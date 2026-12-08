using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>Defines Tracon run-time options.</summary>
/// <remarks>
/// <para>
/// <see cref="TraconOptionsValidator"/> performs validation manually.
/// </para>
/// <para>
/// Every Tracon options type is read when the host starts. Tracon binds its sections by hand and registers
/// no <c>IOptionsChangeTokenSource&lt;T&gt;</c>, so a configuration provider that reloads (a file with <c>reloadOnChange</c>,
/// a vault, a configuration server) changes <c>IConfiguration</c> and not the options: a change needs a restart. Many readers
/// look a value up on every call, which can look like live reconfiguration, and it is not supported. A host that adds a change
/// token source of its own gets a part of it (a reader that built something from the old value keeps it) and a new value that
/// fails validation makes every later read of that options type throw. The options of the packages (workflows included) hold
/// the same rule.
/// </para>
/// </remarks>
public sealed class TraconOptions
{
    /// <summary>Gets the default configuration section name.</summary>
    public const string SectionName = "Tracon";

    /// <summary>
    /// Gets or sets the tenant identifier used when a request cannot resolve one.
    /// A single-tenant installation always uses this value. It holds only ASCII letters, digits, <c>_</c>,
    /// <c>.</c> and <c>-</c>, in lower case; startup refuses anything else.
    /// </summary>
    public string DefaultTenantId { get; set; } = "default";

    /// <summary>Gets or sets run-recording options.</summary>
    public TraconRunRecordingOptions RunRecording { get; set; } = new();

    /// <summary>Gets or sets telemetry options.</summary>
    public TraconObservabilityOptions Observability { get; set; } = new();

    /// <summary>Gets or sets model-provider circuit-breaker options.</summary>
    public TraconCircuitBreakerOptions CircuitBreaker { get; set; } = new();

    /// <summary>Gets or sets model-provider health-check options.</summary>
    public TraconHealthOptions Health { get; set; } = new();

    /// <summary>Gets or sets audit-trail options.</summary>
    public TraconAuditOptions Audit { get; set; } = new();

    /// <summary>Gets or sets the declaration of how many instances run against one store.</summary>
    public TraconDeploymentOptions Deployment { get; set; } = new();

    /// <summary>Gets or sets skill-loading limits.</summary>
    public TraconSkillOptions Skills { get; set; } = new();

    /// <summary>Gets or sets limits for agent-to-agent calls.</summary>
    public TraconAgentGraphOptions AgentGraph { get; set; } = new();

    /// <summary>Gets or sets attachment upload limits for images, audio, and documents.</summary>
    public TraconAttachmentOptions Attachments { get; set; } = new();

    /// <summary>Gets or sets the run-cost price source.</summary>
    public TraconPricingOptions Pricing { get; set; } = new();

    /// <summary>
    /// Gets or sets the name the installation shows on the wire (<c>Tracon:Identity</c>): header names, the webhook
    /// user agent, the API key prefix, the voice sub-protocols and the MCP implementation names.
    /// </summary>
    public TraconIdentityOptions Identity { get; set; } = new();

    /// <summary>
    /// Gets or sets the default model for context-compaction summarization.
    /// </summary>
    /// <remarks>
    /// This value applies when an agent definition does not provide its own
    /// <c>CompactionSettings.SummarizationModel</c>. When this is also empty,
    /// the agent's own model performs summarization. This avoids using an
    /// expensive model for a low-cost task such as summarization.
    /// </remarks>
    public ModelBinding? UtilityModel { get; set; }

    /// <summary>Gets or sets definition-validation endpoint options.</summary>
    public TraconValidationOptions Validation { get; set; } = new();

    /// <summary>Gets or sets the pre-flight context-window check options.</summary>
    public TraconPreflightOptions Preflight { get; set; } = new();

    /// <summary>Gets or sets the per-provider outgoing concurrency limit.</summary>
    public TraconModelConcurrencyOptions ModelConcurrency { get; set; } = new();

    /// <summary>Gets or sets tool execution options.</summary>
    public TraconToolOptions Tools { get; set; } = new();

    /// <summary>Gets or sets the bounds of the compiled agent cache.</summary>
    public TraconAgentCacheOptions AgentCache { get; set; } = new();

    /// <summary>
    /// Gets or sets the largest byte count (UTF-8) for one <c>AgentParameter</c> value.
    /// </summary>
    /// <remarks>
    /// A single limit for every parameter, not one per parameter: a per-parameter
    /// limit would have to live in <see cref="AgentParameter"/> itself and grow the
    /// schema for a concern that is really about the request, not the definition.
    /// Applies to a value from <c>AgentRunRequest.Parameters</c> and to an eval
    /// case's own <c>EvalCase.Parameters</c> alike - both feed the same binder.
    /// <para>
    /// The default is <c>4096</c> bytes. The smallest valid value is <c>1</c>; a smaller one fails the options
    /// check when the options are validated (at host start for a host that runs the options start-up
    /// validation, otherwise on first use). There is no upper bound: the value is held in the run record when
    /// <c>RunRecording:RecordRunInput</c> is on and is sent to the model whole, so the practical limits are the
    /// model's context window and the storage of the run input, and over HTTP the web server's request size.
    /// </para>
    /// <para>
    /// Every entry that binds values checks it: the run endpoint, a queued run, a batch item, an eval case, a
    /// workflow run, a replay, and <see cref="IAgentCatalog.ResolveAsync"/> with
    /// <see cref="AgentResolveOptions.Parameters"/>. <c>AgentDefinitionCompiler.CompileParameterizedAsync</c> does
    /// not: it binds what it is given.
    /// </para>
    /// </remarks>
    public int MaxParameterValueLength { get; set; } = 4 * 1024;
}

/// <summary>Defines tool execution options.</summary>
public sealed class TraconToolOptions
{
    /// <summary>Gets or sets whether a consumer-provided registry may bypass Tracon's tool pipeline.</summary>
    /// <remarks>The default is <see langword="false"/>.</remarks>
    public bool AllowUnverifiedToolRegistry { get; set; }

    /// <summary>
    /// Gets or sets the longest duration one tool call may run when its own
    /// registration does not set <see cref="ToolDescriptor.Timeout"/>.
    /// </summary>
    /// <remarks>
    /// 30 seconds matches the skill-script default
    /// (<see cref="TraconSkillScriptOptions.Timeout"/>); this value was
    /// not measured against production traffic and should be revisited after
    /// the first real run.
    /// <para>Must be from one millisecond to about 49.7 days; any other value fails at startup.</para>
    /// </remarks>
    public TimeSpan DefaultTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the default byte limit for a tool result. The default is 1 MiB
    /// (1048576 bytes); <see langword="null"/> means unlimited.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Used when a tool's own registration does not set
    /// <see cref="ToolDescriptor.MaxOutputBytes"/>. Bounding output inside the
    /// tool's own body is always better; this is the installation-wide last
    /// defence for the day that bound is forgotten.
    /// </para>
    /// <para>
    /// A result over the limit is trimmed into an envelope and a
    /// <see cref="RunEventType.ToolOutputTruncated"/> event is written. The limit is not a
    /// formality: a result reaches the model, the run record and the session state in full, and
    /// a 20 MB result from a tool server cost about 1.6 GB of memory. Set a larger value for a
    /// tool that must return more, or <see langword="null"/> in code to remove the limit; a
    /// configuration key cannot be <see langword="null"/>, so write a large number there.
    /// </para>
    /// </remarks>
    public int? DefaultMaxOutputBytes { get; set; } = 1024 * 1024;

    /// <summary>The default of <see cref="MaxToolsPerAgent"/>: 128, the most tools OpenAI accepts in one request.</summary>
    public const int DefaultMaxToolsPerAgent = 128;

    /// <summary>
    /// Gets or sets the most tools one agent may carry. The default is 128.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every tool's definition goes into every model request: 5 000 tools put about 690 KB of definitions into each one,
    /// and OpenAI refuses a request with more than 128. An agent over the limit does not compile, and the error names
    /// this option. The count is what the model would be sent: the tools the definition selects, the vector search tool
    /// and the sub-agent tools. Raise it for a provider that accepts more. Must be at least 1.
    /// </para>
    /// </remarks>
    public int MaxToolsPerAgent { get; set; } = DefaultMaxToolsPerAgent;

    /// <summary>
    /// Gets or sets the longest an <see cref="IToolApprovalPresenter"/> may run before an
    /// approval request is published without its presentation.
    /// </summary>
    /// <remarks>
    /// 2 seconds: unlike <see cref="DefaultTimeout"/>, this runs on the path that
    /// publishes <see cref="RunStatus.AwaitingApproval"/> — the presenter is expected to
    /// do a single fast, read-only lookup (a point read by primary key), not real work.
    /// A slow presenter never blocks the approval itself; it only loses its own
    /// presentation, so a short default costs nothing but a resolved entity name.
    /// <para>Must be from one millisecond to about 49.7 days; any other value fails at startup.</para>
    /// </remarks>
    public TimeSpan ApprovalPresentationTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets or sets whether a tenant with no tool policy may run no tool at all. Default <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Off</strong>, a tenant with no tool policy row is not restricted by the policy gate: it runs every
    /// tool the agent has, subject to <see cref="IToolAuthorizationHandler"/> as before. That is the right default
    /// for a single-tenant setup, and a deployment that separates tenants answers
    /// <see cref="TraconProductionRisk.UncheckedToolCalls"/> with this switch or with its own handler.
    /// </para>
    /// <para>
    /// <strong>On</strong>, a call to a tool the policy gate covers (the tools <see cref="IToolAuthorizationHandler"/>
    /// is asked about) is refused until the tenant has a policy. The default tenant is a tenant too: with this on,
    /// it needs its own policy row. A policy that lists nothing refuses every tool, so it is not the same as having
    /// no policy. Saving a policy is never blocked by this switch.
    /// </para>
    /// <para>
    /// Configuration key: <c>Tracon:Tools:RequireTenantPolicy</c>. It is read when the host starts; changing it
    /// afterwards does not apply to the running process.
    /// </para>
    /// </remarks>
    public bool RequireTenantPolicy { get; set; }
}

/// <summary>Defines options for the <c>POST /api/agents/validate</c> endpoint.</summary>
public sealed class TraconValidationOptions
{
    /// <summary>
    /// Gets or sets the maximum duration for fetching a fresh tool list from an MCP server.
    /// </summary>
    /// <remarks>
    /// This is triggered only for a missing tool name when <c>Tracon.Mcp</c>
    /// is registered. A slow MCP server must not overrun the validation endpoint.
    /// On timeout, the result is <c>Inconclusive</c>, not <c>Valid</c>.
    /// <para>Must be from one millisecond to about 49.7 days; any other value fails at startup.</para>
    /// </remarks>
    public TimeSpan McpTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Defines limits that apply when an agent calls another agent.
/// </summary>
/// <remarks>
/// <para>
/// Child-agent calls <strong>multiply</strong> cost because every layer makes its
/// own model calls. Without limits, one incorrectly written definition can start
/// dozens of runs for one request. Depth, token, and count limits therefore have defaults.
/// </para>
/// <para>
/// Limits apply <em>per tree</em>: the root run creates an
/// <see cref="AgentRunBudget"/>, and every run in the tree shares it.
/// </para>
/// <para>
/// For a workflow, the tree is the <em>logical run</em>: a run that continues an earlier
/// one (a person's answer to a request, an operator's resume, a recovery after an
/// interruption) starts from what the earlier runs of the chain spent, and from the time
/// they were executing. A workflow with a human approval loop does not get the whole
/// limit again with every answer. The time a workflow waited for a person does not count
/// against <see cref="MaxDuration"/>. A chain that cannot be read does not start with a
/// budget of zero: the run ends <c>Failed</c> before its first node.
/// </para>
/// </remarks>
public sealed class TraconAgentGraphOptions
{
    /// <summary>
    /// Gets or sets the largest allowed call depth. The root run has depth zero,
    /// so the default allows a three-layer tree.
    /// </summary>
    public int MaxDepth { get; set; } = 3;

    /// <summary>
    /// Gets or sets the largest token count that a tree can spend. Zero or a
    /// negative value removes the limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The default intentionally <em>exists</em>. An unlimited installation learns
    /// about its first invalid definition from the bill.
    /// </para>
    /// <para>
    /// Once the tree has spent this many tokens, the next model call is refused, and so is
    /// every tool call that has not started: the tool's result would be read only by a model
    /// call that is refused. The result of a refused call is a sentence that says the call
    /// did not start, and the run ends <c>Failed</c> with <c>run_budget_exceeded</c> at its
    /// next model call. A workflow
    /// function node is not stopped by this limit, since it spends no tokens.
    /// </para>
    /// </remarks>
    public long MaxTotalTokens { get; set; } = 200_000;

    /// <summary>
    /// Gets or sets the largest amount a tree can spend. Zero or a negative
    /// value removes the limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unlike <see cref="MaxTotalTokens"/>, this has no default: pricing is not
    /// always known (<see cref="PricingSource.Unknown"/>), so a cost cap must
    /// be an explicit opt-in, not a value every installation is silently held to.
    /// </para>
    /// <para>
    /// Once the tree has spent this amount, the next model call is refused and so is the
    /// next workflow function node: it does not start, and the run ends <c>Failed</c> with
    /// <c>run_budget_exceeded</c>. A node that is already running is not stopped, so the
    /// tree can pass the ceiling by as much as its last node spends. What a node reported
    /// beyond tokens counts. A node that must still run after the ceiling is passed sets
    /// <c>WorkflowFunctionOptions.StartsWhenBudgetIsSpent</c>.
    /// </para>
    /// <para>
    /// A tool call does not start either. When one model turn asks for two paid tools and
    /// the first passes the ceiling, the second is not run: its result would be read only by
    /// a model call that is refused. The result of a refused call is a sentence that says the
    /// call did not start, and a streaming run records the call as failed. A tool that has
    /// started is never stopped, and what it
    /// reported through <see cref="TraconToolUsage"/> counts the moment it is reported, so
    /// the call that crosses the ceiling is the last one that starts. Tool calls that start
    /// together (<see cref="ToolLoopSettings.AllowConcurrentToolCalls"/>) all start before
    /// any of them reports; an installation that needs the ceiling to hold turns concurrent
    /// calls off.
    /// </para>
    /// </remarks>
    public decimal MaxTotalCost { get; set; }

    /// <summary>
    /// Gets or sets the largest number of <em>child</em> runs a tree can start.
    /// The root run does not count. Zero or a negative value removes the limit.
    /// </summary>
    public int MaxTotalRuns { get; set; } = 25;

    /// <summary>
    /// Gets or sets the wall-clock time the whole tree may take, counted from
    /// the root run's start. Zero or a negative value removes the limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unlike the other three dimensions, this has no non-zero default: an
    /// eval run and a chat turn do not run on the same time scale, so there is
    /// no one duration every installation should be silently held to.
    /// </para>
    /// <para>
    /// The cutoff always lands between two model turns; a tool call already in
    /// progress when the deadline passes is <strong>not</strong> interrupted
    /// and runs to completion. The same holds for a workflow function node: once the
    /// deadline has passed, the next node does not start, and one that is already
    /// running is not stopped. A tool call that has not started when the deadline has
    /// passed does not start either. See <see cref="AgentRunBudget"/>.
    /// </para>
    /// </remarks>
    public TimeSpan MaxDuration { get; set; }

    /// <summary>
    /// The fixed pad <see cref="WaitTimeout"/> adds on top of
    /// <see cref="ChildDeadline"/> when it was not set explicitly.
    /// </summary>
    internal static readonly TimeSpan WaitTimeoutPad = TimeSpan.FromSeconds(30);

    private TimeSpan? _waitTimeout;

    /// <summary>
    /// Gets or sets the deadline applied to a single sub-agent call (the
    /// cooperative layer). Overridable per agent with <see cref="SubAgentSettings.ChildDeadline"/>.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="MaxDuration"/>, this default intentionally
    /// <em>exists</em> and is non-zero, the same reasoning as <see cref="MaxDepth"/>
    /// and <see cref="MaxTotalTokens"/>: an unlimited installation learns about
    /// its first hanging sub-agent call from a stuck tree, not from a setting.
    /// <para>Must be from one millisecond to about 49.7 days; any other value fails at startup.</para>
    /// </remarks>
    public TimeSpan ChildDeadline { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Gets or sets the hard wait cutoff for a sub-agent call that ignores
    /// cancellation (the hard-cutoff layer). Must be greater than
    /// <see cref="ChildDeadline"/>; overridable per agent with
    /// <see cref="SubAgentSettings.WaitTimeout"/>.
    /// </summary>
    /// <remarks>
    /// When never set explicitly, this tracks <see cref="ChildDeadline"/> plus
    /// a fixed 30-second pad — raising <see cref="ChildDeadline"/> alone keeps
    /// the hard cutoff strictly after the cooperative one by construction,
    /// exactly the guarantee <see cref="TraconOptionsValidator"/> checks.
    /// Setting this property pins it to that value instead. A
    /// <see cref="ChildDeadline"/> within <see cref="WaitTimeoutPad"/> of
    /// <see cref="TimeSpan.MaxValue"/> clamps the derived value to
    /// <see cref="TimeSpan.MaxValue"/> rather than overflowing — the same
    /// "an absurd duration behaves as practically unlimited, not a crash"
    /// convention <see cref="AgentRunBudget"/> uses for its own deadline.
    /// <para>Must be from one millisecond to about 49.7 days; any other value fails at startup.</para>
    /// </remarks>
    public TimeSpan WaitTimeout
    {
        get => _waitTimeout ?? (ChildDeadline <= TimeSpan.MaxValue - WaitTimeoutPad
            ? ChildDeadline + WaitTimeoutPad
            : TimeSpan.MaxValue);
        set => _waitTimeout = value;
    }

    /// <summary>Creates a tree budget from these options.</summary>
    /// <param name="timeProvider">
    /// The time source <see cref="AgentRunBudget.Deadline"/> is computed from.
    /// </param>
    /// <returns>The budget that the root run shares through its tree.</returns>
    public AgentRunBudget CreateBudget(TimeProvider timeProvider)
        => CreateBudget(timeProvider, BudgetCarryOver.None);

    /// <summary>Creates the budget of a run that continues earlier runs of the same workflow.</summary>
    /// <param name="timeProvider">The time source the deadline is computed from.</param>
    /// <param name="carryOver">What the earlier runs spent and how long they were executing.</param>
    /// <returns>The budget, which starts from what the chain already spent.</returns>
    internal AgentRunBudget CreateBudget(TimeProvider timeProvider, BudgetCarryOver carryOver)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        return new(MaxDuration > TimeSpan.Zero ? MaxDuration : null, timeProvider, carryOver)
        {
            MaxDepth = Math.Max(MaxDepth, 0),
            MaxTotalTokens = MaxTotalTokens > 0 ? MaxTotalTokens : null,
            MaxTotalCost = MaxTotalCost > 0 ? MaxTotalCost : null,
            MaxTotalRuns = MaxTotalRuns > 0 ? MaxTotalRuns : null,
        };
    }
}
