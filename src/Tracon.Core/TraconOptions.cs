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

/// <summary>Defines limits for skill content and agent attachment.</summary>
public sealed class TraconSkillOptions
{
    /// <summary>Gets or sets the largest skill count that can attach to one agent.</summary>
    public int MaxSkillsPerAgent { get; set; } = 10;

    /// <summary>Gets or sets the largest byte count for Markdown instructions.</summary>
    public int MaxInstructionsLength { get; set; } = 64 * 1024;

    /// <summary>Gets or sets the largest byte count for one resource's content.</summary>
    public int MaxResourceContentLength { get; set; } = 256 * 1024;

    /// <summary>Gets or sets the largest resource count that a skill can carry.</summary>
    public int MaxResourcesPerSkill { get; set; } = 20;

    /// <summary>Gets or sets script-execution options. They are disabled by default.</summary>
    public TraconSkillScriptOptions Scripts { get; set; } = new();
}

/// <summary>
/// Defines options that control server-side skill script execution.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Tracon does not provide operating-system isolation.</strong>
/// .NET cannot portably disable network access, isolate the file system, apply
/// CPU or memory quotas, or drop privileges. The host environment must provide
/// this. Run Tracon with script execution enabled <em>in a container, under
/// an unprivileged user, and with restricted network access</em>.
/// </para>
/// <para>
/// <see cref="PlatformIsolationAcknowledged"/> is the explicit acknowledgment
/// that this limit was read. <see cref="Enabled"/> cannot be enabled without it,
/// and the application fails during startup.
/// </para>
/// <para>
/// An approved script runs where the registered <see cref="ISkillScriptExecutor"/>
/// runs it. The built-in executor starts a local process; a custom one can run the
/// script in a container or a remote runner. The gates, the audit trail, the
/// concurrency limits, the timeout, and the output limit in these options apply
/// to every executor. The acknowledgment is required with a custom executor too:
/// Tracon cannot verify the isolation an executor provides.
/// </para>
/// </remarks>
public sealed class TraconSkillScriptOptions
{
    /// <summary>Gets or sets whether script execution is enabled. Defaults to <see langword="false"/>.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets whether the consumer acknowledges that Tracon does not
    /// provide operating-system isolation.
    /// </summary>
    public bool PlatformIsolationAcknowledged { get; set; }

    /// <summary>
    /// Gets or sets whether scripts stored in the database can run. Defaults to
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When enabled, anyone who can write skills (the Admin role, or an API key
    /// with <c>AgentsAdmin</c>) can store code that runs on the server. The same
    /// flag covers the scripts of a skill registered in code with <c>AddSkill</c>.
    /// </para>
    /// <para>
    /// Such a script runs only under a grant pinned to its exact content: a
    /// security administrator reads the content, grants its hash, and a later
    /// change stops the script until it is granted again. The interpreter
    /// allow-list (<see cref="Interpreters"/>) is a further gate.
    /// </para>
    /// <para>
    /// In a multi-tenant host, granting a stored script also needs platform
    /// authority: the script runs under the server's own operating-system
    /// identity and can read what that identity reads, including other tenants'
    /// secrets. A tenant's administrator therefore cannot grant one alone.
    /// </para>
    /// </remarks>
    public bool AllowStoredScripts { get; set; }

    /// <summary>
    /// Gets the roots used to search skill directories on disk.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Roots are supplied <strong>in code only</strong>. Configuration never binds them:
    /// a root widens what the server reads and runs, like
    /// <see cref="Interpreters"/> and <see cref="AllowStoredScripts"/>. The UI cannot
    /// change them either. The person who writes script content deploys the application.
    /// </para>
    /// <para>
    /// A script read from disk is not pinned to its content: its grant names the
    /// skill and the script only. Keep the roots read-only for the operating-system
    /// user Tracon runs as; anyone who can write to them changes what runs under
    /// an existing grant.
    /// </para>
    /// </remarks>
    public IList<string> SkillRoots { get; } = [];

    /// <summary>
    /// Gets the extension-to-interpreter-path allow list. Example:
    /// <c>["py"] = "/usr/bin/python3"</c>.
    /// </summary>
    /// <remarks>
    /// No script runs while the list is empty. Extensions are written without a
    /// leading dot and in lowercase. The built-in executor starts the value as the
    /// interpreter's path; a custom <see cref="ISkillScriptExecutor"/> receives it as
    /// <see cref="SkillScriptExecutionRequest.Interpreter"/> and can read it as a
    /// runtime name instead.
    /// </remarks>
    public IDictionary<string, string> Interpreters { get; }
        = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the allow list of environment variables passed to the script process.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The built-in executor reads this list. A custom <see cref="ISkillScriptExecutor"/>
    /// receives no environment value from Tracon and sets the script's environment itself.
    /// </para>
    /// <para>
    /// Variables outside the list are not inherited from Tracon's environment.
    /// This is not isolation: the script runs as the same operating-system user
    /// and can read whatever that user can read. On Linux that includes the
    /// environment Tracon started with, through <c>/proc/&lt;pid&gt;/environ</c>.
    /// </para>
    /// <para>
    /// A connection string or API key in an environment variable is therefore
    /// readable by a script. Keep secrets out of the process environment while
    /// scripts run, or run the scripts under a separate, unprivileged user.
    /// </para>
    /// </remarks>
    public IList<string> EnvironmentAllowList { get; } = ["PATH", "HOME"];

    /// <summary>Gets or sets the longest duration for one script to run.</summary>
    /// <remarks>
    /// <para>
    /// Must be from one millisecond to about 49.7 days minus five seconds while
    /// <see cref="Enabled"/> is on; any other value fails at startup.
    /// </para>
    /// <para>
    /// The value travels to the <see cref="ISkillScriptExecutor"/>, which stops the
    /// script at this time. Tracon waits five seconds longer; an executor that has
    /// not returned by then is no longer waited for, its slot in the concurrency
    /// limit is released, and the run is recorded as timed out. The executor may
    /// still be running the script.
    /// </para>
    /// </remarks>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets the largest byte count kept from each output stream of a script.</summary>
    /// <remarks>
    /// stdout and stderr are capped separately, each at this count, so one run can return up to
    /// twice this many bytes in total. Output past the cap is truncated and the result says so.
    /// Tracon applies the cap to whatever the <see cref="ISkillScriptExecutor"/> returns, so an
    /// executor cannot return more.
    /// </remarks>
    public int MaxOutputBytes { get; set; } = 256 * 1024;

    /// <summary>Gets or sets the largest byte count for JSON arguments supplied to a script.</summary>
    public int MaxArgumentBytes { get; set; } = 16 * 1024;

    /// <summary>Gets or sets the largest byte count for the content of one script.</summary>
    /// <remarks>
    /// One limit for every script. A stored script larger than this is refused
    /// when it is saved. A script file under <see cref="SkillRoots"/> larger than
    /// this, or empty, or not a regular file (a FIFO or a device), is refused
    /// before it runs, and the refusal is written to the audit trail.
    /// </remarks>
    public int MaxScriptContentLength { get; set; } = 64 * 1024;

    /// <summary>Gets or sets the largest script count that a skill can carry.</summary>
    public int MaxScriptsPerSkill { get; set; } = 10;

    /// <summary>Gets or sets the largest concurrent script count per tenant.</summary>
    public int MaxConcurrentPerTenant { get; set; } = 2;

    /// <summary>Gets or sets the largest total concurrent script count.</summary>
    public int MaxConcurrentTotal { get; set; } = 8;

    /// <summary>Gets or sets the largest directory depth traversed under skill roots.</summary>
    public int SearchDepth { get; set; } = 2;
}

/// <summary>
/// Defines attachment upload limits for size and media-type allow lists.
/// </summary>
/// <remarks>
/// Binary content lives in <c>attachments</c> and messages carry only a reference.
/// These options apply only during upload. Type validation reads the content's
/// leading bytes (its file signature), not the client-supplied <c>Content-Type</c>.
/// </remarks>
public sealed class TraconAttachmentOptions
{
    /// <summary>Gets or sets the largest byte count for one attachment. Defaults to 20 MB.</summary>
    public long MaxBytes { get; set; } = 20 * 1024 * 1024;

    /// <summary>
    /// Gets allowed MIME types. A subtype wildcard such as <c>"audio/*"</c> is
    /// accepted. Executable content types are deliberately excluded.
    /// </summary>
    public ISet<string> AllowedMediaTypes { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/webp",
        "image/gif",
        "application/pdf",
        "text/plain",
        "audio/*",
    };
}

/// <summary>
/// Declares the shape of the deployment: how many instances of the application run against one store.
/// </summary>
/// <remarks>
/// <para>
/// Tracon cannot see how many replicas an orchestrator starts, so the deployment says it. The number
/// changes nothing at run time. It decides what <c>RequireProductionProfile()</c> asks: with
/// <see cref="Instances"/> above one, the profile also refuses a host whose settings keep state or
/// work inside one process (<see cref="TraconProductionRisk.InstanceLocalState"/>,
/// <see cref="TraconProductionRisk.UnreconciledRuns"/>,
/// <see cref="TraconProductionRisk.UnelectedBackgroundWork"/>,
/// <see cref="TraconProductionRisk.InstanceLocalRateLimit"/> and
/// <see cref="TraconProductionRisk.InstanceLocalMcpTokens"/>).
/// </para>
/// <para>
/// Read from the <c>Tracon:Deployment</c> configuration section. Two instances are measured and
/// supported; a larger number is accepted and is not measured.
/// </para>
/// </remarks>
public sealed class TraconDeploymentOptions
{
    /// <summary>
    /// Gets or sets how many instances of the application run against the same store. The default is
    /// <c>1</c>.
    /// </summary>
    /// <remarks>
    /// Must be at least <c>1</c>; startup fails otherwise. With <c>1</c> the deployment-shape decisions
    /// of the production profile do not apply and the profile asks exactly what it asked before.
    /// </remarks>
    public int Instances { get; set; } = 1;
}

/// <summary>Defines options for audit-trail actor resolution.</summary>
public sealed class TraconAuditOptions
{
    /// <summary>
    /// Gets or sets the claim type used to read the actor. When <see langword="null"/>,
    /// the default order is used: <c>ClaimTypes.NameIdentifier</c> →
    /// <c>ClaimTypes.Name</c> → <c>sub</c>.
    /// </summary>
    public string? ActorClaimType { get; set; }

    /// <summary>
    /// Gets or sets the id of the key that signs the audit trail's hash chain. When <see langword="null"/>
    /// or empty, new entries are written without a key.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The key VALUE is not an option. It is read at host start from the configuration key
    /// <c>Tracon:AuditChainKeys:&lt;id&gt;</c>, as base64 that decodes to at least 32 bytes, and it is
    /// never written to the database, a log or a response. The id is 1 to 64 characters of lowercase
    /// letters, digits, <c>.</c>, <c>_</c> and <c>-</c>. A host whose id has no value does not start.
    /// </para>
    /// <para>
    /// To rotate, add the new key under a new id, set this option to that id and restart. Keep the old
    /// value in configuration: the entries it signed are checked with it for as long as they exist.
    /// </para>
    /// <para>
    /// The key protects against an actor who can write to the audit table but cannot read this host's
    /// configuration. An actor who can read both can still forge entries.
    /// </para>
    /// </remarks>
    public string? ChainKeyId { get; set; }
}

/// <summary>
/// Defines circuit-breaker options that temporarily stop requests after a model
/// provider returns consecutive failures.
/// </summary>
/// <remarks>
/// The circuit breaker decorates the <see cref="IChatClient"/> pipeline instead
/// of being embedded in a provider implementation. Every provider, including
/// OpenAI, compatible servers, and future Anthropic or Gemini providers, gets
/// the same protection.
/// </remarks>
public sealed class TraconCircuitBreakerOptions
{
    /// <summary>
    /// Gets or sets whether the circuit breaker is enabled. When disabled,
    /// requests always reach the provider and no consecutive-failure counter is kept.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the consecutive failure count required to open the circuit.
    /// </summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>
    /// Gets or sets the duration to wait after opening the circuit before one
    /// half-open retry.
    /// </summary>
    public TimeSpan BreakDuration { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>Defines model-provider health-check options.</summary>
/// <remarks>
/// The check calls <c>GET {endpoint}/models</c> and does not incur cost. Results
/// are cached, so <c>/api/models/health</c> does not call a provider on every request.
/// </remarks>
public sealed class TraconHealthOptions
{
    /// <summary>Gets or sets how long a health-check result remains fresh in cache.</summary>
    public TimeSpan CacheTtl { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets or sets the automatic background health-check interval. When
    /// <see langword="null"/>, the default, no background timer runs. The check
    /// is triggered only from the UI's "check now" action or <c>/api/models/health</c>.
    /// </summary>
    /// <remarks>
    /// This is intentionally empty because regular requests from an idle
    /// installation are an undesirable default.
    /// </remarks>
    public TimeSpan? BackgroundInterval { get; set; }
}

/// <summary>
/// Defines telemetry collection and persistence options.
/// </summary>
/// <remarks>
/// Tracon <strong>does not take over the pipeline</strong>: the consumer's
/// OTLP exporter continues to run. These options only control what Tracon
/// writes to its <em>own</em> span store.
/// </remarks>
public sealed class TraconObservabilityOptions
{
    /// <summary>
    /// Gets or sets whether span and metric creation is enabled. When disabled,
    /// no <c>Activity</c> starts and no measurement is recorded.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets whether spans are written to <see cref="ITraceStore"/>. When
    /// disabled, spans are still created and sent to the consumer exporter, but
    /// are not written to Tracon's own store.
    /// </summary>
    public bool PersistSpans { get; set; } = true;

    /// <summary>
    /// Gets or sets the fraction from 0 to 1 of successful run spans to persist.
    /// Defaults to 0.1, or one tenth. A value outside 0 to 1, or not a number, stops
    /// the application at start: 10 for ten percent would persist everything.
    /// </summary>
    /// <remarks>
    /// Persisting every span bottlenecks the database at high volume. Failed runs
    /// are valuable for debugging and are separately protected by
    /// <see cref="AlwaysPersistFailures"/>.
    /// </remarks>
    public double SuccessSampleRatio { get; set; } = 0.1;

    /// <summary>
    /// Gets or sets whether failed run spans are persisted regardless of sampling ratio.
    /// </summary>
    public bool AlwaysPersistFailures { get; set; } = true;

    /// <summary>
    /// Gets or sets the largest span count held in memory for one run. Excess
    /// spans are dropped and a warning is logged.
    /// </summary>
    /// <remarks>
    /// The sampling decision is made when a run <em>finishes</em>, when success
    /// or failure is known. Spans remain in memory until then. This limit bounds
    /// memory use by the concurrent run count.
    /// </remarks>
    public int MaxSpansPerRun { get; set; } = 200;

    /// <summary>
    /// Gets or sets whether request and response content is written to <see cref="ITraceStore"/>.
    /// <strong>Disabled by default</strong> because this content can contain personal data.
    /// </summary>
    /// <remarks>
    /// <para>
    /// While this is <see langword="false"/> the store drops the content keys the rings write from every span it keeps,
    /// whichever ring wrote the span: keys that carry <c>message</c>, <c>prompt</c> or <c>completion</c>, the system
    /// instructions (<c>gen_ai.system_instructions</c>), a tool call's arguments and result
    /// (<c>gen_ai.tool.call.arguments</c>, <c>gen_ai.tool.call.result</c>) and an executor's input and output
    /// (<c>executor.input</c>, <c>executor.output</c>). Token counts and other metadata stay. One channel is not closed:
    /// a ring whose content switch is on also copies the entries of a request's <c>AdditionalProperties</c> to tags
    /// under the names the caller chose, and the store cannot know those names. Keep user data out of
    /// <c>AdditionalProperties</c> when the content switch of a ring is on.
    /// </para>
    /// <para>
    /// This setting filters what Tracon writes. It is not the switch of the rings that produce the spans: the
    /// Microsoft.Extensions.AI rings read their own default (the
    /// <c>OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT</c> environment variable), and that decides what your own
    /// exporter receives. The workflow telemetry writes no payload at all since Agent Framework 1.28; its content option
    /// is obsolete and does nothing.
    /// </para>
    /// </remarks>
    public bool RecordSensitiveData { get; set; }

    /// <summary>
    /// Gets or sets whether the words a model provider gave for rejecting a call are written to the failed run's error message
    /// and to <see cref="ProviderInvocationException.ProviderErrorText"/>. <strong>Disabled by default</strong>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Off, a failed provider call is recorded as a sentence Tracon chose plus the provider, the fault type and the status
    /// (<c>HTTP 400</c>); the provider's own message stays in the log, where the call's key is replaced. Nothing changes for a
    /// host that leaves this off. On, the message of a rejected call (<c>thinking level minimal is not supported for this
    /// model</c>) is appended to the run's error message as <c>Provider said: "..."</c>, so the reason is readable where the run
    /// is read, without the log.
    /// </para>
    /// <para>
    /// <strong>The text goes everywhere the run record goes</strong>: the run row and so the runs API and the run page, the run
    /// events (the <c>RunFailed</c> event carries the same message), the workflow event stream, the MCP task status that is built from a run record,
    /// the <c>run.failed</c> webhook, an export, the run's span status, and the retention and deletion rules of a run record. It
    /// is cut to 200 characters, line breaks and other control characters become spaces, and the key of the call is replaced.
    /// That is all the filtering there is: a provider that quotes more than the key (an internal address, part of the prompt, a
    /// customer's text, a credential that is not the call's own) puts it in the record. Turn this on only for a provider whose
    /// messages you have read, and only where the people and systems that read run records may read them.
    /// </para>
    /// <para>
    /// <strong>What it never carries</strong>: the error message of a job (<c>jobs.error_message</c>) and of a batch item
    /// (<c>job_items.error</c>), a webhook delivery's error, the error frame of an agent stream, an HTTP problem response and
    /// an MCP tool error. The text is read only from a <c>4xx</c> answer of the provider: a refused connection, a name that did
    /// not resolve and a timeout carry the HTTP client's own words, which name the address of the call, and a <c>5xx</c> is
    /// written by a gateway or a proxy whose body names what it could not reach, so none of them adds text. A refusal of the
    /// caller's identity (<c>401</c>, <c>403</c>, <c>407</c>) adds none either: the sentence can quote part of the key, and the
    /// mask replaces only the whole key.
    /// </para>
    /// <para>
    /// The run's error class and fingerprint of the built-in classifier are computed without the text, so repeats of one fault
    /// still cluster. A classifier you register reads the whole message: the text starts at <c>Provider said: "</c> and ends at the
    /// closing quote, and it follows only Tracon's own sentence for a failed provider call (the error type is
    /// <c>upstream_error</c>); a rule that matches on words should check the type and read the message before the text.
    /// </para>
    /// <para>
    /// Independent of <see cref="RecordSensitiveData"/>, which governs prompts and answers in spans. Like every option, it is
    /// read when the host starts.
    /// </para>
    /// </remarks>
    public bool RecordProviderErrorText { get; set; }

    /// <summary>
    /// Gets or sets whether the <c>tracon.agent.version</c> tag is added to
    /// spans and the <c>tracon.runs</c> and <c>tracon.run.duration</c> metrics.
    /// </summary>
    /// <remarks>
    /// Defaults to <see langword="true"/>. A version number creates dozens of time
    /// series per agent over time, which is acceptable cardinality. Deployments
    /// that change versions very frequently can disable it.
    /// </remarks>
    public bool IncludeAgentVersionTag { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the <c>tracon.tenant.id</c> tag is added to the run, cost, judge, response-cache,
    /// audit-write-failure, run-recording-failure and job metrics.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Disabled by default.</strong> A tag per tenant multiplies every series of those metrics by the
    /// number of tenants, and a metric backend bills and slows down by series. Turn it on when the number of
    /// tenants is small and bounded and a dashboard or an alert has to split a metric by tenant.
    /// </para>
    /// <para>
    /// The setting leaves two things alone, because neither multiplies series: spans always carry
    /// <c>tracon.tenant.id</c>, and so do the <c>tracon.quota.usage</c> and <c>tracon.quota.limit</c> gauges
    /// (a quota is a per-tenant fact; a gauge without the tenant says nothing). The metrics read the value from
    /// the options at every measurement.
    /// </para>
    /// </remarks>
    public bool IncludeTenantTag { get; set; }

    /// <summary>
    /// Gets or sets whether the <c>tracon.quota.usage</c> and
    /// <c>tracon.quota.limit</c> observable gauges are enabled.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Disabled by default</strong> under the no-surprises rule because the gauge reads the
    /// database. Unlike the cost counter, this consumes additional resources and
    /// must be explicitly requested.
    /// </para>
    /// <para>
    /// When enabled, a background service reads the samples at startup and then
    /// every <see cref="QuotaUsageRefreshInterval"/>; a metrics collection only
    /// reads the last result and never waits for the database. The first
    /// collection after startup can therefore be empty. The setting is read at
    /// startup: turning the gauge on takes effect at the next start.
    /// </para>
    /// </remarks>
    public bool EnableQuotaUsageGauge { get; set; }

    /// <summary>
    /// Gets or sets how often the quota gauges' background refresh reads the
    /// database. A reported value can be up to one interval old.
    /// </summary>
    /// <remarks>
    /// Must be from one millisecond to about 49.7 days while <see cref="EnableQuotaUsageGauge"/>
    /// is on; startup validation rejects any other value.
    /// The value is read when the host starts; a later change takes effect at
    /// the next start.
    /// </remarks>
    public TimeSpan QuotaUsageRefreshInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets whether the <c>tracon.job.queue.depth</c> observable
    /// gauge publishes measurements.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Disabled by default</strong> under the no-surprises rule, for the same
    /// reason as <see cref="EnableQuotaUsageGauge"/>: the gauge reads the database.
    /// The <c>tracon.job.executions</c> counter and the
    /// <c>tracon.job.duration</c> histogram are NOT affected by this setting —
    /// they cost no extra query and are always written.
    /// </para>
    /// <para>
    /// When enabled, the depth is refreshed in the background the same way as
    /// the quota gauges: at startup, then every
    /// <see cref="JobQueueDepthRefreshInterval"/>. A scrape never waits for the
    /// database, and the first scrape after startup can be empty. The setting is
    /// read at startup: turning the gauge on takes effect at the next start.
    /// </para>
    /// </remarks>
    public bool EnableJobQueueDepthGauge { get; set; }

    /// <summary>
    /// Gets or sets how often the queue-depth gauge's background refresh reads
    /// the database. A reported depth can be up to one interval old.
    /// </summary>
    /// <remarks>
    /// Must be from one millisecond to about 49.7 days while <see cref="EnableJobQueueDepthGauge"/>
    /// is on; startup validation rejects any other value.
    /// The value is read when the host starts; a later change takes effect at
    /// the next start.
    /// </remarks>
    public TimeSpan JobQueueDepthRefreshInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets how many distinct job lanes may each get a metric series of
    /// their own before further lanes are folded into a single <c>other</c> series.
    /// </summary>
    /// <remarks>
    /// A lane name is chosen by the consumer (<see cref="JobLanes"/>) and its
    /// count is unbounded, so it is the one tag value Tracon does not
    /// control. This limit is a guard, not a design constraint: an installation
    /// with more than 64 meaningful lanes is an operator error rather than a
    /// use case. Lanes keep the name they were first seen under for the life of
    /// the process; the set never shrinks.
    /// </remarks>
    public int MaxJobLaneCardinality { get; set; } = 64;

    /// <summary>The value of <see cref="MaxTelemetryLaneCardinality"/> a new options object starts with.</summary>
    /// <remarks>
    /// The largest power of two whose worst case, one lane of each kind per identity, stays inside the memory the compiled
    /// agent cache is already allowed to hold: measured live (Release, .NET 10, a metrics and a trace provider listening)
    /// at about 9.4 KB for a model-call lane and 10.8 KB for an agent lane, 1024 of each is about 20 MiB where the cache of
    /// 4096 agents holds about 33 MiB. The next power of two is about 40 MiB.
    /// </remarks>
    internal const int DefaultMaxTelemetryLaneCardinality = 1024;

    /// <summary>
    /// Gets or sets how many distinct provider endpoints and models get telemetry of their own before every further one
    /// shares a single series and span shape for its provider.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A tenant administrator who writes a provider endpoint of their own chooses the host and the port of it, and an agent
    /// definition names the model: both are free text, and each new value makes a meter and an activity source that stay
    /// until the host stops. This limit is a memory budget, not a design constraint. It counts the model-call telemetry
    /// and the agent telemetry apart, so each accepts this many.
    /// </para>
    /// <para>
    /// An endpoint or a model that arrives after the limit is reached still writes its spans and its metrics. They name the
    /// provider and carry no <c>server.address</c> and no <c>server.port</c>; an agent span also carries no default
    /// <c>gen_ai.request.model</c>, while a model call's span still names the model of the call. They are summed with every
    /// other identity over the limit. One <c>Warning</c> for the model calls and one for the agents say so, without the host
    /// or the model. An identity that earned its own telemetry keeps it for the life of the process, so
    /// which identities carry their labels can differ from one start to the next: set the limit above the number of
    /// endpoints and models you expect. It is a separate limit from <see cref="TraconAgentCacheOptions.MaxEntries"/>,
    /// which bounds compiled agents and not the identities they report.
    /// </para>
    /// <para>
    /// <c>0</c> keys no identity: every call is written without an endpoint label, and every agent span without its default
    /// model. A negative value or one
    /// above 1 000 000 stops startup. The value is read when the host starts; a later change takes effect at the next start.
    /// </para>
    /// </remarks>
    public int MaxTelemetryLaneCardinality { get; set; } = DefaultMaxTelemetryLaneCardinality;
}

/// <summary>Defines how much detail run recording retains.</summary>
public sealed class TraconRunRecordingOptions
{
    /// <summary>Gets or sets whether run recording is enabled. When disabled, no event is written.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets whether every text chunk in streaming runs is written as a
    /// separate event. When disabled, only completed messages are recorded and
    /// event volume decreases substantially.
    /// </summary>
    public bool RecordMessageDeltas { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the text chunks of a streamed reply are written to the store behind the stream instead of
    /// before it continues. Default: <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A streamed chunk (a reasoning chunk too, when <see cref="RecordReasoningDeltas"/> is on) is numbered and
    /// handed to every <see cref="IRunEventSink"/> at once, but its store write is queued. The chunks that queue while
    /// the previous group is being written go out together, in one <see cref="IRunStore.AppendEventsAsync"/> call.
    /// The stream no longer waits for the store once for each chunk, and a store with a network in front of it pays one
    /// round trip for a group and not one for each chunk. There is no timer and nothing to tune: a slow store gets
    /// larger groups, a fast one smaller. At most 1 024 chunks (or 256 K characters) are waiting for the store at a time, the group being written included; past that the stream
    /// waits for the store, as it did for every chunk before.
    /// </para>
    /// <para>
    /// Every other event (a tool call, an approval, a custom event, the end of the run) is still written before the
    /// call that records it returns, and first writes whatever is queued, so the store holds the events in the order of
    /// their sequence numbers. The end of the run writes the queue too, whether the run completes, fails or is
    /// cancelled and whether or not the caller read the stream to its end.
    /// </para>
    /// <para>
    /// <strong>What it costs.</strong> The text of a reply is recorded in these chunks and nowhere else, and a
    /// process that dies while chunks are queued loses them: the group being written and what queued behind it, about
    /// one round trip of text. What the store holds afterwards is the start of the reply, with no gap in the
    /// sequence numbers, and the run is left for the orphan reconciliation to close. A store that is slow or fails loses its group and turns
    /// recording off for the run, as a failed write always did. Set this to <see langword="false"/> to write every chunk
    /// before the stream continues, when the record of a reply must be as complete as the reply the caller saw and the
    /// cost of one store call for each chunk is acceptable. It changes nothing when <see cref="RecordMessageDeltas"/> is off.
    /// </para>
    /// <para>
    /// A sink can see a chunk before the store holds it; see <see cref="IRunEventSink"/>.
    /// </para>
    /// </remarks>
    public bool WriteDeltasBehind { get; set; } = true;

    /// <summary>Gets or sets whether tool arguments and results are recorded.</summary>
    /// <remarks>
    /// Tool arguments can contain personal data. A data-retention policy can
    /// disable this flag.
    /// </remarks>
    public bool RecordToolPayloads { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the full address of a citation is recorded in its
    /// <see cref="RunEventCustomTypes.Citation"/> event. When <see langword="false"/> (the
    /// default), only the scheme and host are recorded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is a separate choice from <see cref="RecordToolPayloads"/> because of what an
    /// address can hold: a retrieval tool's citation can point at a signed address (a storage
    /// shared-access address, say) whose path or query is a credential. The host alone says which
    /// source was cited and cannot leak one. Turn this on when the page the model cited is what an
    /// audit needs and no source of yours signs its addresses.
    /// </para>
    /// <para>
    /// User information in an address (<c>user:password@host</c>) is never recorded, whatever this
    /// is. An address that is not an absolute <c>http</c> or <c>https</c> address, or is longer than
    /// 2 048 characters, is recorded as its scheme and host (or not at all when it has none).
    /// With <see cref="RecordToolPayloads"/> off no citation payload is recorded, so no address either.
    /// </para>
    /// </remarks>
    public bool RecordCitationUrls { get; set; }

    /// <summary>
    /// Gets or sets the upper character limit for one event payload. Excess
    /// payloads are truncated and receive a trailing marker.
    /// </summary>
    public int MaxPayloadLength { get; set; } = 8 * 1024;

    /// <summary>
    /// Gets or sets whether run input is written to <c>run_inputs</c>.
    /// Replay does not work when disabled.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This defaults to <strong>enabled</strong> and is not a "zero
    /// surprise" exception. Input does not introduce a new data class: the same
    /// messages already exist in <c>conversation_items</c> for a session run,
    /// and <see cref="RecordToolPayloads"/> currently defaults to
    /// <see langword="true"/>. If disabled, replay would be dead for every
    /// existing run.
    /// </para>
    /// <para>
    /// Input is not truncated. <see cref="MaxPayloadLength"/> applies to event
    /// payloads; a truncated input would silently produce incorrect replay.
    /// Growth is bounded by the <c>run_inputs</c> retention target.
    /// </para>
    /// </remarks>
    public bool RecordRunInput { get; set; } = true;

    /// <summary>
    /// Gets or sets whether a reasoning (thinking) delta from the model is written as a
    /// <see cref="RunEventType.ReasoningDelta"/> event.
    /// </summary>
    /// <remarks>
    /// Defaults to <see langword="false"/>, unlike <see cref="RecordMessageDeltas"/>, for
    /// three reasons: reasoning output can run far longer than the answer and its recorded
    /// volume was not measured; intermediate reasoning can repeat user data in forms the
    /// final answer never shows; and some providers restrict storing raw reasoning text,
    /// a restriction that has not been verified. Turning it on is a one-line change and
    /// does not conflict with the retention policy — reasoning shares
    /// <see cref="RecordMessageDeltas"/>'s retention bucket, it is not tracked separately.
    /// </remarks>
    public bool RecordReasoningDeltas { get; set; }

    /// <summary>
    /// Gets or sets how long the writer waits for one <see cref="IRunEventSink"/> to take one event. Default: 30 seconds.
    /// <see cref="Timeout.InfiniteTimeSpan"/> (or zero) waits for ever.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A sink is called while the writer holds the run's append gate, one event at a time, so a sink that never
    /// returns holds up every later event of that run, and with them the run. When the time is up the sink is
    /// dropped for that run, as for any other failure of a sink: the loss is logged and counted at the <c>sink</c>
    /// stage, the store and the other sinks are not affected, and the run goes on. Its call is left to finish on
    /// its own; the sink is not told to stop.
    /// </para>
    /// <para>
    /// The time is for one event, not for the run. A sink that needs longer than this for each event is slower
    /// than the run and should queue the events itself.
    /// </para>
    /// </remarks>
    public TimeSpan SinkTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Defines a run-cost price source. It is a secondary source for a model that
/// has no price in the <see cref="ModelDescriptor"/> catalog.
/// </summary>
/// <remarks>
/// Tracon does <strong>not invent prices</strong>. This stores only
/// values supplied by the consumer in configuration. Configuration paths:
/// <list type="bullet">
///   <item><c>Tracon:Pricing:Currency</c></item>
///   <item><c>Tracon:Pricing:{provider}:{model}:Input|Output|CachedInput|CacheWrite|CacheWriteLong</c></item>
///   <item><c>Tracon:Pricing:Voice:{provider}:{model}:PerMillionCharacters|PerMinute</c></item>
///   <item><c>Tracon:Pricing:Images:{provider}:{model}:PerImage|OutputCostPerMillionTokens</c></item>
///   <item><c>Tracon:Pricing:HostedTools:{provider}:{kind}:PerCall</c> (kind: <c>WebSearch</c>, <c>CodeInterpreter</c>, <c>FileSearch</c>)</item>
/// </list>
/// Wildcards are not supported.
/// <para>
/// The section is bound manually for AOT. Every child of <c>Pricing</c> is
/// treated as a provider name, so the <c>Currency</c>, <c>Voice</c>, <c>Images</c> and
/// <c>HostedTools</c> keys are reserved and cannot be provider names. When adding a reserved key, also update
/// the skip list in <c>BindPricing</c>.
/// </para>
/// <para>
/// A model's rates are the five short keys above, written without case. A key under a model that is none of them (a
/// <c>CacheRead</c>, or the code property name <c>CachedInputCostPerMillionTokens</c>) is not read: the host still starts
/// and a startup warning names the key and the one it most likely meant. A model with neither <c>Input</c> nor
/// <c>Output</c> stops the start.
/// </para>
/// </remarks>
public sealed class TraconPricingOptions
{
    /// <summary>Gets or sets the currency label displayed in reports. No conversion occurs.</summary>
    public string? Currency { get; set; }

    /// <summary>
    /// Gets price overrides per model, keyed by provider name.
    /// </summary>
    public IDictionary<string, IDictionary<string, ModelPriceOverride>> Providers { get; }
        = new Dictionary<string, IDictionary<string, ModelPriceOverride>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets voice prices per model, keyed by voice provider name.
    /// </summary>
    /// <remarks>
    /// Voice pricing uses characters or duration rather than tokens, so it cannot
    /// share a dictionary with <see cref="Providers"/>. The two sections are not
    /// combined because their units differ;
    /// </remarks>
    public IDictionary<string, IDictionary<string, VoicePriceOverride>> Voice { get; }
        = new Dictionary<string, IDictionary<string, VoicePriceOverride>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets image-generation prices per model, keyed by provider name.</summary>
    /// <remarks>
    /// A model is priced either per generated image or per output token. The two
    /// modes are deliberately separate from <see cref="Providers"/>, which prices
    /// chat-model input and output tokens.
    /// </remarks>
    public IDictionary<string, IDictionary<string, ImagePriceOverride>> Images { get; }
        = new Dictionary<string, IDictionary<string, ImagePriceOverride>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets hosted tool prices per kind, keyed by model provider name and then by the name of a
    /// <see cref="HostedToolKind"/>.
    /// </summary>
    /// <remarks>
    /// A hosted tool (<c>AddHostedTool</c>, or the web search of a harness agent) is billed by the
    /// call, not by token, so it has a dictionary of its own. The provider is the one that ran the
    /// call (<c>openai-responses</c>, <c>anthropic</c>), not a model: the providers bill a search per
    /// call whatever the model. A kind with no price here adds nothing to the run's total and is counted
    /// as an item the total does not cover; it is never priced at zero.
    /// </remarks>
    public IDictionary<string, IDictionary<string, HostedToolPriceOverride>> HostedTools { get; }
        = new Dictionary<string, IDictionary<string, HostedToolPriceOverride>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the keys under a model of <c>Tracon:Pricing:{provider}:{model}</c> that the binder does not read, as the binder
    /// found them. Filled by the configuration binder only; the startup check names them.
    /// </summary>
    internal IList<UnrecognizedPricingKey> UnrecognizedKeys { get; } = [];
}

/// <summary>Defines the configured price of one hosted tool kind at one provider.</summary>
public sealed class HostedToolPriceOverride
{
    /// <summary>Gets or sets the cost of one call of the tool.</summary>
    /// <remarks>
    /// One call is one search, one code interpreter call or one file search call the provider reports
    /// in its response. A provider that bills a code interpreter by container session makes the amount an
    /// estimate; the run's record says so.
    /// </remarks>
    public decimal? PerCall { get; set; }
}

/// <summary>Defines the configured price for one voice model.</summary>
/// <remarks>
/// The fields are mutually exclusive. A model either produces speech from text,
/// billed by character, or transcribes speech to text, billed by duration. When
/// both are set, a tool selects the field matching its own unit.
/// </remarks>
public sealed class VoicePriceOverride
{
    /// <summary>Gets or sets cost per million characters for text-to-speech.</summary>
    /// <remarks>
    /// The price is multiplied by <see cref="SpeechAudio.CharactersBilled"/> of each request: the quantity the provider reported
    /// for it, in the provider's own unit (the ElevenLabs client reads its <c>character-cost</c> response header), or the length
    /// of the text sent when the provider reported none. Quote the price per million of that unit. Tracon does not convert a
    /// provider's unit into characters and does not promise that the sum of the values matches the provider's own counter for the
    /// subscription; <see cref="SpeechAudio.CharactersSent"/> is the count of characters Tracon sent, for comparison.
    /// </remarks>
    public decimal? PerMillionCharacters { get; set; }

    /// <summary>Gets or sets cost per minute for speech-to-text.</summary>
    public decimal? PerMinute { get; set; }
}

/// <summary>Defines the configured price for one image-generation model.</summary>
public sealed class ImagePriceOverride
{
    /// <summary>Gets or sets the cost per generated image.</summary>
    public decimal? PerImage { get; set; }

    /// <summary>Gets image-size multipliers, keyed by the provider's size string.</summary>
    /// <remarks>
    /// Keys are not normalized. A provider can add a size without a library release;
    /// retaining the provider string avoids a stale built-in image-size catalogue.
    /// </remarks>
    public IDictionary<string, decimal> SizeMultipliers { get; }
        = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets the cost per million output tokens.</summary>
    public decimal? OutputCostPerMillionTokens { get; set; }
}

/// <summary>Defines a configured price override for one model.</summary>
public sealed class ModelPriceOverride
{
    /// <summary>Gets or sets cost per million input tokens. Configuration key: <c>Input</c>.</summary>
    public decimal? InputCostPerMillionTokens { get; set; }

    /// <summary>Gets or sets cost per million output tokens. Configuration key: <c>Output</c>.</summary>
    public decimal? OutputCostPerMillionTokens { get; set; }

    /// <summary>
    /// Gets or sets cost per million input tokens served from the prompt cache. Configuration key: <c>CachedInput</c>.
    /// </summary>
    /// <remarks>
    /// Configuration reads the short key <c>CachedInput</c>; a key named after this property or after the provider's
    /// "cache read" is not read, and a startup warning names it. Leaving it unset prices cached tokens at
    /// <see cref="InputCostPerMillionTokens"/>; it never makes the price
    /// unknown. See <see cref="ModelDescriptor.CachedInputCostPerMillionTokens"/>.
    /// </remarks>
    public decimal? CachedInputCostPerMillionTokens { get; set; }

    /// <summary>
    /// Gets or sets cost per million input tokens written into the prompt cache with the
    /// SHORT time to live. Configuration key: <c>CacheWrite</c>.
    /// </summary>
    /// <remarks>
    /// Leaving it unset keeps the written tokens at <see cref="InputCostPerMillionTokens"/>;
    /// it never makes the price unknown. See
    /// <see cref="ModelDescriptor.CacheWriteCostPerMillionTokens"/>.
    /// </remarks>
    public decimal? CacheWriteCostPerMillionTokens { get; set; }

    /// <summary>
    /// Gets or sets cost per million input tokens written into the prompt cache with the
    /// LONG time to live. Configuration key: <c>CacheWriteLong</c>.
    /// </summary>
    /// <remarks>
    /// Independent of <see cref="CacheWriteCostPerMillionTokens"/>. See
    /// <see cref="ModelDescriptor.CacheWriteLongCostPerMillionTokens"/>.
    /// </remarks>
    public decimal? CacheWriteLongCostPerMillionTokens { get; set; }
}
