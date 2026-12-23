using Microsoft.Extensions.AI;

namespace Tracon;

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
    /// disable this flag. It empties the <c>Payload</c> of the run events, with the
    /// exceptions <see cref="RunEventType"/> lists: payloads a client acts on. One of
    /// them, <see cref="RunEventType.WorkflowRequest"/>, carries what the request asks
    /// (its prompt or data), so turning this off does not keep that content out of the
    /// store.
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
    /// <para>
    /// The same time bounds each live signal the native run stream sends while the run goes on (a citation, hosted
    /// content, context or tool progress frame): a client that stops reading gets no more of them for that run. The
    /// AG-UI stream holds a bounded number of them instead and drops the oldest.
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
