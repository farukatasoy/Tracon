using Microsoft.Extensions.AI;

namespace Tracon;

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

    /// <summary>
    /// Gets or sets how an attachment is kept in a model provider's Files API and named there instead of being sent
    /// with every call. Off by default.
    /// </summary>
    public TraconProviderFileOptions ProviderFiles { get; set; } = new();
}

/// <summary>
/// Keeps a large attachment in the model provider's Files API: it is uploaded once, and every later model call names
/// the copy instead of carrying the bytes. Read from <c>Tracon:Attachments:ProviderFiles</c>.
/// </summary>
/// <remarks>
/// <para>
/// Two shipped providers keep files: OpenAI (<c>openai</c> takes PDF files, <c>openai-responses</c> PDF files and
/// images) and Anthropic (PDF files, images and plain text). Every other provider, an OpenAI-compatible server and a
/// provider the application wrote keep receiving the bytes.
/// </para>
/// <para>
/// A copy is bound to the tenant, the provider, the credential and the address it was uploaded with. It is deleted
/// when the attachment is deleted, and the provider deletes it on its own after 30 days.
/// </para>
/// <para>
/// Turning the feature off stops new uploads and new references; the copies that exist are still deleted.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// builder.Services.Configure&lt;TraconOptions&gt;(options =&gt;
/// {
///     options.Attachments.ProviderFiles.Enabled = true;
///     options.Attachments.ProviderFiles.Providers.Add("openai-responses");
/// });
/// </code>
/// </example>
public sealed class TraconProviderFileOptions
{
    /// <summary>Gets or sets a value indicating whether attachments are uploaded to the provider. Defaults to off.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets the smallest attachment, in bytes, that is uploaded. A smaller one is sent with the call. Defaults
    /// to 1 MiB.
    /// </summary>
    public long MinimumBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// Gets the names of the providers that may keep files. Empty, the default, means every provider that can.
    /// </summary>
    public ISet<string> Providers { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets how many times deleting a copy is tried before it is left for an operator. Defaults to 10, spread
    /// over about four hours.
    /// </summary>
    public int MaxDeleteAttempts { get; set; } = 10;

    /// <summary>
    /// Gets or sets how often copies of deleted attachments are looked for. A delete through the HTTP API looks at
    /// once. Defaults to five minutes.
    /// </summary>
    public TimeSpan ReapInterval { get; set; } = TimeSpan.FromMinutes(5);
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
