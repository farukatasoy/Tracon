namespace Tracon;

/// <summary>Batch and scheduled run settings.</summary>
/// <remarks>
/// <para>
/// Read from the <c>Tracon:Scheduling</c> configuration section. See
/// <c>TraconBuilderExtensions.UseScheduling</c>.
/// </para>
/// <para>
/// <strong>Nothing has to be configured for the worker to run.</strong> The section may be absent: every
/// setting then has the default its own documentation names, and the job worker is on. A process that
/// connects to a shared SQL database without a <c>Tracon:Scheduling</c> section therefore joins that
/// database's job queue and leases jobs from it. To keep a process out of the queue (a process that only
/// takes requests) set <see cref="RunWorker"/> to <see langword="false"/>. <c>GET /api/meta</c> reports
/// whether the worker runs in <c>storage.jobWorkerEnabled</c>, and the worker logs one line when it starts.
/// </para>
/// </remarks>
public sealed class TraconSchedulingOptions
{
    /// <summary>The configuration section name.</summary>
    public const string SectionName = "Tracon:Scheduling";

    /// <summary>Whether the scheduling subsystem is enabled. Defaults to <see langword="true"/>.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Whether the background worker runs in this process. Defaults to
    /// <see langword="true"/>. If set to <see langword="false"/>, the queue and
    /// schedule stores keep working, but no job is leased or executed in this
    /// process — distribution is left to another process.
    /// </summary>
    public bool RunWorker { get; set; } = true;

    /// <summary>The maximum number of jobs that may run concurrently in this process. Defaults to 2.</summary>
    public int MaxConcurrentJobs { get; set; } = 2;

    /// <summary>How often new jobs and due schedules are looked for. Defaults to 10 seconds.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A job's lease duration. If the worker does not finish within this time, the job may be re-leased.
    /// Defaults to 5 minutes.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The maximum number of attempts a job may make before becoming <see cref="JobStatus.Failed"/>.
    /// Defaults to 3.
    /// </summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>
    /// How long a job cannot be leased after an attempt fails without asking for a delay. The time doubles with each failed
    /// attempt. <see langword="null"/> — the default — adds none: the job can be leased again at the worker's next poll.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With the setting off, an exception a handler did not classify runs again at the next poll
    /// (<see cref="PollInterval"/>), and the attempts of a job can be spent within seconds on a failure that lasts a minute,
    /// such as a database restart. With it on, the job cannot be leased until <c>RetryDelay * 2^(n-1)</c> has passed after
    /// failed attempt <c>n</c>, at most <see cref="MaxRetryDelay"/>: 2 seconds, 4, 8, 16 for a value of 2 seconds. There is
    /// no jitter, so the time is the same on every worker.
    /// </para>
    /// <para>
    /// <strong>It is a floor, not an exact wait.</strong> A job whose time has passed is leased at the first poll after it, so
    /// the real wait is the time plus up to one <see cref="PollInterval"/> (ten seconds by default): with the default, a
    /// <c>RetryDelay</c> of 2 seconds retries about 10 seconds after a failure, not 2, because no poll falls in between.
    /// Set it well above <see cref="PollInterval"/>, or lower <see cref="PollInterval"/>; the worker logs a warning at start
    /// when it is below.
    /// </para>
    /// <para>
    /// A delay the handler asks for wins: <see cref="JobRetryException.RetryAfter"/> is used as given, whatever this
    /// setting says. The setting does not apply to a job whose lease ran out (a worker that crashed): that job is leased
    /// again once the lease has lapsed, and the lease counts as an attempt. Must be greater than zero when set.
    /// </para>
    /// <example>
    /// <code language="json">
    /// "Tracon": {
    ///   "Scheduling": {
    ///     "RetryDelay": "00:00:30",
    ///     "MaxRetryDelay": "00:05:00"
    ///   }
    /// }
    /// </code>
    /// </example>
    /// </remarks>
    public TimeSpan? RetryDelay { get; set; }

    /// <summary>
    /// The longest wait <see cref="RetryDelay"/> grows to. Defaults to 5 minutes. <see langword="null"/> sets no ceiling of
    /// its own: only the longest delay a store accepts (a little over 68 years) applies.
    /// </summary>
    /// <remarks>
    /// Has no effect while <see cref="RetryDelay"/> is <see langword="null"/>. Must be at least <see cref="RetryDelay"/>
    /// when both are set: a <see cref="RetryDelay"/> above the default of 5 minutes needs a <see cref="MaxRetryDelay"/> of
    /// its own.
    /// </remarks>
    public TimeSpan? MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The maximum number of items allowed in a single job. Defaults to 1000.</summary>
    public int MaxItemsPerJob { get; set; } = 1000;

    /// <summary>
    /// The lanes this worker leases from. <see langword="null"/> (the
    /// default) leases from every lane — the same behavior as before lanes
    /// existed.
    /// </summary>
    /// <remarks>
    /// A worker that only wants to run a specific lane's jobs in a dedicated
    /// process sets this instead of registering a second
    /// <c>JobWorkerBackgroundService</c>: the background service is a single
    /// <c>TryAddEnumerable</c> registration keyed by implementation type, so a
    /// second host process with its own <see cref="Lanes"/> value is the
    /// supported way to dedicate capacity, not a second in-process worker.
    /// </remarks>
    public IReadOnlyList<string>? Lanes { get; set; }

    /// <summary>
    /// Per-lane concurrency limits. A lane not listed here shares the common
    /// <see cref="MaxConcurrentJobs"/> budget.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The sum of these values is allowed to exceed <see cref="MaxConcurrentJobs"/>:
    /// each listed lane gets its own dedicated budget, on top of the shared
    /// one that unlisted lanes still draw from. There is no combined cap.
    /// </para>
    /// <para>
    /// If <see cref="Lanes"/> is left <see langword="null"/> (unrestricted)
    /// while this dictionary is non-empty, the worker's effective coverage
    /// narrows to <see cref="JobLanes.Default"/> plus the lanes listed here —
    /// it does <strong>not</strong> also lease from an arbitrary lane nobody
    /// configured a budget for. This keeps the "which lanes get how much
    /// capacity" question answerable from this dictionary alone; a job queued
    /// under an unlisted, non-default lane simply is not leased by this
    /// worker (it stays visible in <c>GET /api/jobs?lane=</c> and the jobs
    /// screen). Set <see cref="Lanes"/> explicitly to include such a lane.
    /// </para>
    /// </remarks>
    public IDictionary<string, int> MaxConcurrentJobsPerLane { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>
    /// Maps a handler key to the lane its jobs are queued under, when the
    /// caller did not set <see cref="JobRecord.Lane"/>/<see cref="JobSchedule.Lane"/>
    /// explicitly. Empty by default: every job is queued under <see cref="JobLanes.Default"/>.
    /// </summary>
    /// <remarks>
    /// Applied once, inside <see cref="IJobStore.EnqueueAsync"/>: a job whose
    /// <c>Lane</c> is still <see cref="JobLanes.Default"/> at enqueue time is
    /// routed through this map by its <see cref="JobRecord.HandlerKey"/>. This
    /// lets an operator isolate one kind of work (for example
    /// <see cref="JobHandlerKeys.Retention"/>, or a consumer's own key) into
    /// its own lane without changing any call site that creates those jobs.
    /// </remarks>
    public IDictionary<string, string> LaneByHandlerKey { get; }
        = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Maps a handler key to the longest time one attempt of its jobs may run, when
    /// the job sets no <see cref="JobRecord.MaxDuration"/> of its own. Empty — the
    /// default — means no job has a time limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The worker reads the map when it leases a job, so it covers every job of the
    /// key: one queued from code, from a schedule, from a trigger, or by another
    /// store. The job's own value wins over the map.
    /// </para>
    /// <para>
    /// When the time is up the handler's token is cancelled and the attempt fails
    /// with <see cref="JobErrorCodes.MaxDurationExceeded"/>; see
    /// <see cref="JobRecord.MaxDuration"/>. The limit is per attempt. A handler that
    /// ignores its token is not stopped: give a handler that calls out to the network
    /// its own timeout as well.
    /// </para>
    /// <para>
    /// Each value must be from one millisecond to about 49.7 days, and each key a
    /// valid handler key; any other entry fails at startup.
    /// </para>
    /// <example>
    /// <code language="json">
    /// "Tracon": {
    ///   "Scheduling": {
    ///     "MaxDurationByHandlerKey": { "tracon.workflow": "00:30:00" }
    ///   }
    /// }
    /// </code>
    /// </example>
    /// </remarks>
    public IDictionary<string, TimeSpan> MaxDurationByHandlerKey { get; }
        = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);

    /// <summary>
    /// The handler keys <c>PUT /api/schedules/{name}</c> accepts. Empty — the
    /// default — means the built-in keys only (<see cref="JobHandlerKeys.BuiltIn"/>),
    /// except <see cref="JobHandlerKeys.WorkflowRun"/>, which no list can allow, and
    /// <see cref="JobHandlerKeys.RetentionFanOut"/>, which a host has to name itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A handler key is a dispatch identity, so an unrestricted schedule
    /// endpoint would turn <strong>every registered handler</strong> — including
    /// internal ones a consumer registered for its own background work — into
    /// an externally callable surface. This list is the opt-in: a consumer that
    /// wants its own key schedulable over HTTP names that key here, explicitly.
    /// </para>
    /// <para>
    /// A non-empty list <strong>replaces</strong> the built-in default, it
    /// does not extend it. This is deliberate — narrowing the surface (allowing
    /// only <see cref="JobHandlerKeys.AgentBatch"/>, say) is a thing an
    /// allow-list has to be able to express. The consequence is that a list
    /// naming only a consumer key turns <em>every</em> built-in key off; a
    /// consumer that wants both adds the built-in keys it needs alongside its
    /// own, for example
    /// <c>[.. JobHandlerKeys.BuiltIn, "contoso.nightly-report"]</c>.
    /// </para>
    /// <para>
    /// <see cref="JobHandlerKeys.RetentionFanOut"/> queues a retention job for every
    /// tenant, so it is the one built-in key the default list leaves out. A host that
    /// wants to schedule it over HTTP names it here (a list that spreads
    /// <see cref="JobHandlerKeys.BuiltIn"/> names it too); the endpoint then accepts it
    /// from the default tenant only. Scheduling it from code
    /// (<c>IJobScheduleStore</c>) needs no entry.
    /// </para>
    /// <para>
    /// <see cref="JobHandlerKeys.WorkflowRun"/>, <see cref="JobHandlerKeys.AgentRun"/>,
    /// <see cref="JobHandlerKeys.ApprovalResume"/> and <see cref="JobHandlerKeys.RunContinuation"/> are never
    /// schedulable, whatever this list names: each carries ONE run that was checked when it was queued, and a schedule
    /// would run it again past those checks, under the identity of whoever owned it. A list that names them (one built
    /// from <see cref="JobHandlerKeys.BuiltIn"/> does) is accepted at startup; the endpoint still refuses the four keys,
    /// the key list leaves them out, and the worker queues no job from a schedule row that names one, however that row
    /// was written. To run an agent on a schedule, schedule <see cref="JobHandlerKeys.AgentBatch"/>.
    /// </para>
    /// <para>
    /// It restricts only the HTTP schedule endpoint. Code paths inside the
    /// process (<see cref="IJobDispatcher"/>, the built-in producers) are not
    /// affected, and neither is reading: <c>GET /api/jobs?handlerKey=</c>
    /// still returns jobs of any key the caller's tenant owns.
    /// </para>
    /// </remarks>
    public IList<string> HttpSchedulableHandlerKeys { get; } = [];

    /// <summary>
    /// The per-tenant ceilings on how many jobs one tenant may hold leased at the same time, so that one tenant's burst
    /// of work does not fill every worker slot of a lane and delay the other tenants' jobs. Empty — the default — sets
    /// no ceiling: the oldest ready job is leased whichever tenant it belongs to.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each entry names a set of handler keys (<see cref="JobTenantCap.HandlerKeys"/>) and the most jobs of those keys one
    /// tenant may hold leased (<see cref="JobTenantCap.MaxLeasedPerTenant"/>, at least 1). Every key must belong to a
    /// registered handler: one added with <c>AddJobHandler</c>, or one of <see cref="JobHandlerKeys.BuiltIn"/>. A tenant
    /// at a ceiling has its jobs of those keys skipped, and the oldest job that is still eligible is leased instead; a job
    /// of another key, or of another tenant, is never affected. The count is shared by every worker that uses the same
    /// store.
    /// </para>
    /// <para>
    /// <strong>Ceilings are counted one by one.</strong> Two entries answer two separate questions (how many media jobs
    /// of a tenant, how many of its report jobs), and a tenant at one of them is still served under the other. The key
    /// sets must not overlap: a job belongs to at most one ceiling, and a key named twice stops the host at start. The
    /// workflow engine's own ceiling (<c>Tracon:Workflows:MaxConcurrentRunsPerTenant</c>, over the keys that carry a
    /// workflow run) is one more ceiling of the same list at run time, so an entry here must not name
    /// <see cref="JobHandlerKeys.Workflow"/> or <see cref="JobHandlerKeys.WorkflowRun"/> while that setting is on.
    /// </para>
    /// <para>
    /// <strong>A ceiling is soft.</strong> Workers that lease at the same moment can each read a count below the ceiling,
    /// so a tenant can exceed it by up to the number of workers leasing at once. It is a fairness limit, not a quota. The
    /// ceilings are read once, when the process starts.
    /// </para>
    /// <example>
    /// <code language="json">
    /// "Tracon": {
    ///   "Scheduling": {
    ///     "TenantCaps": [
    ///       { "HandlerKeys": [ "contoso.podcast" ], "MaxLeasedPerTenant": 2 },
    ///       { "HandlerKeys": [ "contoso.report", "contoso.export" ], "MaxLeasedPerTenant": 5 }
    ///     ]
    ///   }
    /// }
    /// </code>
    /// </example>
    /// </remarks>
    public IList<JobTenantCap> TenantCaps { get; } = [];
}
