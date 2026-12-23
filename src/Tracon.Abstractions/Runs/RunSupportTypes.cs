using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Tracon;

/// <summary>Token usage of a run.</summary>
/// <remarks>
/// <para>
/// The breakdown fields are counted <strong>inside</strong> the three
/// totals, never beside them — the contract is inherited verbatim from
/// <c>Microsoft.Extensions.AI.UsageDetails</c>, whose documentation states that
/// cached input tokens are part of the input token count. Adding
/// <see cref="CachedInputTokens"/> to <c>InputTokens</c> therefore
/// counts the same tokens twice. The two cache-write counters
/// (<see cref="CacheWriteInputTokens"/>, <see cref="CacheWriteLongInputTokens"/>) follow the
/// same rule.
/// </para>
/// <para>
/// A field a provider does not report stays <see langword="null"/>; it is
/// never written as zero. Zero is the claim "this was measured and it was
/// none", which is a different statement from "this was not measured".
/// </para>
/// </remarks>
public sealed record RunUsage
{
    /// <summary>Gets the number of input tokens.</summary>
    public long? InputTokens { get; init; }

    /// <summary>Gets the number of output tokens.</summary>
    public long? OutputTokens { get; init; }

    /// <summary>Gets the total number of tokens.</summary>
    public long? TotalTokens { get; init; }

    /// <summary>
    /// Gets the input tokens that were served from the provider's prompt
    /// cache. Counted INSIDE <c>InputTokens</c>.
    /// </summary>
    /// <remarks>
    /// <see langword="null"/> when the provider does not report it. While it is
    /// <see langword="null"/> the whole input is priced at the full input rate,
    /// which is what Tracon did before this field existed.
    /// </remarks>
    public long? CachedInputTokens { get; init; }

    /// <summary>
    /// Gets the tokens the model spent on reasoning. Counted INSIDE
    /// <c>OutputTokens</c>.
    /// </summary>
    /// <remarks>
    /// Recorded for reporting. It is priced at the output rate, because
    /// providers do not currently bill it separately; a separate rate would be
    /// an unmeasured distinction baked into the price schema.
    /// </remarks>
    public long? ReasoningTokens { get; init; }

    /// <summary>Gets the audio input tokens. Counted INSIDE <c>InputTokens</c>.</summary>
    /// <remarks>Recorded for reporting; it carries no separate rate yet.</remarks>
    public long? AudioInputTokens { get; init; }

    /// <summary>Gets the audio output tokens. Counted INSIDE <c>OutputTokens</c>.</summary>
    /// <remarks>Recorded for reporting; it carries no separate rate yet.</remarks>
    public long? AudioOutputTokens { get; init; }

    /// <summary>
    /// Gets the input tokens the provider wrote into its prompt cache with the SHORT time to
    /// live (Anthropic: five minutes). Counted INSIDE <c>InputTokens</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A provider that bills the write apart from plain input (Anthropic) charges more for it
    /// than for input; <see cref="ModelDescriptor.CacheWriteCostPerMillionTokens"/> is the
    /// price of these tokens. While no price is defined they stay in the full-priced input,
    /// which is what Tracon did before this field existed.
    /// </para>
    /// <para>
    /// <see langword="null"/> when the provider reports no cache write for the call, including
    /// a call that wrote nothing.
    /// </para>
    /// </remarks>
    public long? CacheWriteInputTokens { get; init; }

    /// <summary>
    /// Gets the input tokens the provider wrote into its prompt cache with the LONG time to
    /// live (Anthropic: one hour). Counted INSIDE <c>InputTokens</c>.
    /// </summary>
    /// <remarks>
    /// The price is <see cref="ModelDescriptor.CacheWriteLongCostPerMillionTokens"/>. Same
    /// rules as <see cref="CacheWriteInputTokens"/>.
    /// </remarks>
    public long? CacheWriteLongInputTokens { get; init; }
}

/// <summary>Error information for a failed run.</summary>
public sealed record RunError
{
    /// <summary>Gets the name of the exception type.</summary>
    public required string Type { get; init; }

    /// <summary>Gets the error message.</summary>
    public required string Message { get; init; }

    /// <summary>
    /// Gets the class chosen by <see cref="IRunErrorClassifier"/>. Rows written
    /// BEFORE the error class was introduced hold <see langword="null"/>, which
    /// the user interface shows in the <c>Unknown</c> bucket.
    /// </summary>
    public RunErrorClass? Class { get; init; }

    /// <summary>
    /// Gets the digest of the normalized message, used to cluster repetitions of
    /// the same fault. <see langword="null"/> when no classifier ran, as for
    /// <c>Class</c>.
    /// </summary>
    public string? Fingerprint { get; init; }
}

/// <summary>
/// Cost of a run. It is computed and written once when the run ends (a price
/// snapshot) — a later change to the price list does not change past values.
/// </summary>
/// <remarks>
/// A run can spend tokens on more than one model: the context compaction
/// summarizer and the <c>aiJudge</c> loop criterion's judge can run on models
/// of their own. Each model's share is then priced at that model and the cost
/// terms are the sum of the shares. The <c>*PricePerMillionTokens</c>
/// rate fields are <see langword="null"/> on such a cost — one rate cannot
/// describe a total that several rates produced. A share whose model has no
/// price adds nothing; <see cref="Source"/> is <see cref="PricingSource.Unknown"/>
/// only when no share is priced.
/// </remarks>
public sealed record RunCost
{
    /// <summary>Gets the input token cost, or <see langword="null"/> when the price is unknown.</summary>
    public decimal? InputCost { get; init; }

    /// <summary>
    /// Gets the input price, per million tokens, that produced
    /// <c>InputCost</c>. <see langword="null"/> when the price is unknown, or
    /// when the run's tokens were priced at more than one model.
    /// </summary>
    /// <remarks>
    /// This is not an addend of <see cref="Total"/>: it is the rate, not
    /// an amount. Adding it to the cost total would double-count the same charge
    /// on a different scale — <see cref="Total"/> sums only <see cref="InputCost"/>,
    /// <see cref="OutputCost"/>, <see cref="CachedInputCost"/> and <see cref="CacheWriteCost"/>.
    /// </remarks>
    public decimal? InputPricePerMillionTokens { get; init; }

    /// <summary>Gets the output token cost, or <see langword="null"/> when the price is unknown.</summary>
    public decimal? OutputCost { get; init; }

    /// <summary>
    /// Gets the output price, per million tokens, that produced
    /// <c>OutputCost</c>. <see langword="null"/> when the price is unknown, or
    /// when the run's tokens were priced at more than one model.
    /// </summary>
    /// <remarks>Not a cost addend — see <see cref="InputPricePerMillionTokens"/>.</remarks>
    public decimal? OutputPricePerMillionTokens { get; init; }

    /// <summary>
    /// Gets the cost of the input tokens that were served from the prompt
    /// cache, or <see langword="null"/> when no cache read was priced.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The cached tokens are <strong>subtracted</strong> from
    /// <see cref="InputCost"/> and charged here instead, so the two fields
    /// still add up to the run's input spend and must not be double counted.
    /// </para>
    /// <para>
    /// An undefined cache rate does NOT push the run to
    /// <see cref="PricingSource.Unknown"/>: the cached tokens are then priced
    /// at the normal input rate and the total stays exactly what it was before
    /// this field existed. <see cref="PricingSource.Unknown"/> means the MODEL
    /// price is missing, which is a different fault.
    /// </para>
    /// </remarks>
    public decimal? CachedInputCost { get; init; }

    /// <summary>
    /// Gets the cache-read price, per million tokens, that produced
    /// <c>CachedInputCost</c>. <see langword="null"/> when no cache rate
    /// was applied — either the cache rate is undefined, or the provider
    /// reported no cache read at all — or when the run's tokens were priced at
    /// more than one model.
    /// </summary>
    /// <remarks>Not a cost addend — see <see cref="InputPricePerMillionTokens"/>.</remarks>
    public decimal? CachedInputPricePerMillionTokens { get; init; }

    /// <summary>
    /// Gets the cost of the input tokens that were written into the provider's prompt cache,
    /// both time-to-live classes together, or <see langword="null"/> when no cache write was
    /// priced.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The priced tokens are <strong>subtracted</strong> from <see cref="InputCost"/> and
    /// charged here instead, like the cache read in <see cref="CachedInputCost"/>: the fields
    /// still add up to the run's input spend and must not be double counted. This is a FOURTH
    /// addend of <see cref="Total"/>, not a subset of <see cref="InputCost"/>.
    /// </para>
    /// <para>
    /// A time-to-live class whose price is undefined does NOT push the run to
    /// <see cref="PricingSource.Unknown"/> and is not subtracted: its tokens stay in
    /// <see cref="InputCost"/> at the plain input rate, and the cost is exactly what it was
    /// before cache writes were priced.
    /// </para>
    /// </remarks>
    public decimal? CacheWriteCost { get; init; }

    /// <summary>
    /// Gets the price, per million tokens, of a cache write with the SHORT time to live that
    /// produced part of <c>CacheWriteCost</c>. <see langword="null"/> when no such price
    /// was applied — it is undefined, or the provider reported no short-lived write — or when
    /// the run's tokens were priced at more than one model.
    /// </summary>
    /// <remarks>Not a cost addend — see <see cref="InputPricePerMillionTokens"/>.</remarks>
    public decimal? CacheWritePricePerMillionTokens { get; init; }

    /// <summary>
    /// Gets the price, per million tokens, of a cache write with the LONG time to live that
    /// produced part of <c>CacheWriteCost</c>. Same rules as <c>CacheWritePricePerMillionTokens</c>.
    /// </summary>
    /// <remarks>Not a cost addend — see <see cref="InputPricePerMillionTokens"/>.</remarks>
    public decimal? CacheWriteLongPricePerMillionTokens { get; init; }

    /// <summary>Gets the currency, taken from <c>Tracon:Pricing:Currency</c>.</summary>
    /// <remarks>
    /// Required whenever <see cref="Source"/> is not <see cref="PricingSource.Unknown"/>:
    /// a known price with no currency label is a resolver defect, not a legitimate state.
    /// </remarks>
    public string? Currency { get; init; }

    /// <summary>Gets where the price came from.</summary>
    public required PricingSource Source { get; init; }

    /// <summary>
    /// Gets whether the run's usage includes tokens spent on a model other than the run's own
    /// (the run's <c>modelId</c>), each share priced at the model that spent it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see langword="true"/> when another model spent part of the usage: a context compaction
    /// summarizer or an <c>aiJudge</c> loop judge on a model of its own, or the embedding of a
    /// <c>search_knowledge</c> query. The rate fields are then <see langword="null"/>, and a run
    /// whose models were all unpriced is <see cref="PricingSource.Unknown"/> with this marker set.
    /// <see langword="false"/> when the run's own model spent all of it.
    /// </para>
    /// <para>
    /// <see langword="null"/> when this is not known: a row written before this field existed, or a
    /// cost an <see cref="IRunPricingResolver"/> returned for one model, which knows nothing of the
    /// run's other models. Recalculating past costs never re-prices a row whose marker is
    /// <see langword="true"/>: its usage cannot be priced whole at the run's own model. A row with no
    /// marker is re-priced as one model's usage, so an unpriced row written before this field existed
    /// that also spent on another model is still priced whole at the run's own model.
    /// </para>
    /// <para>
    /// This is not an amount and is never added to <see cref="Total"/>.
    /// </para>
    /// </remarks>
    public bool? IncludesOtherModels { get; init; }

    /// <summary>
    /// Gets the run's total cost — input, output, cache read and cache write together.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> when the run was never priced at all. Zero would
    /// say "it cost nothing", which is a different claim.
    /// </returns>
    /// <remarks>
    /// Every caller that needs "what did this run cost" must use THIS, never
    /// <c>InputCost + OutputCost</c>. <see cref="CachedInputCost"/> and
    /// <see cref="CacheWriteCost"/> are a third and a fourth addend, not subsets of
    /// <see cref="InputCost"/>: the resolver subtracts the cached and the written tokens out
    /// of the input charge and bills them here. A hand written two-term sum under-reports
    /// every run that used the prompt cache — and a quota ceiling computed that way can be
    /// exceeded.
    /// <see cref="InputPricePerMillionTokens"/>, <see cref="OutputPricePerMillionTokens"/>,
    /// <see cref="CachedInputPricePerMillionTokens"/>, <see cref="CacheWritePricePerMillionTokens"/>
    /// and <see cref="CacheWriteLongPricePerMillionTokens"/> are rates, not amounts —
    /// they must never be added here.
    /// </remarks>
    public decimal? Total()
        => this is { InputCost: null, OutputCost: null, CachedInputCost: null, CacheWriteCost: null }
            ? null
            : (InputCost ?? 0m) + (OutputCost ?? 0m) + (CachedInputCost ?? 0m) + (CacheWriteCost ?? 0m);
}

/// <summary>
/// Total cost of a run tree (the root plus every child run).
/// </summary>
/// <remarks>
/// This <strong>must not be added</strong> to <see cref="RunRecord.Cost"/>: the
/// value already includes the root's own cost, for the same reason as
/// <see cref="RunRecord.TreeUsage"/>. The user interface shows the two in
/// separate columns.
/// </remarks>
public sealed record RunTreeCost
{
    /// <summary>Gets the total input cost across the tree.</summary>
    public decimal? InputCost { get; init; }

    /// <summary>Gets the total output cost across the tree.</summary>
    public decimal? OutputCost { get; init; }

    /// <summary>Gets the total cached-input cost across the tree.</summary>
    /// <remarks>
    /// This is a THIRD addend of the tree's total, not a subset of
    /// <see cref="InputCost"/>: every run's own <see cref="RunCost.InputCost"/>
    /// already has its cached tokens subtracted out. A total that adds only
    /// input and output under-reports every tree that hit the prompt cache.
    /// </remarks>
    public decimal? CachedInputCost { get; init; }

    /// <summary>Gets the total cache-write cost across the tree.</summary>
    /// <remarks>
    /// This is a FOURTH addend of the tree's total, not a subset of
    /// <see cref="InputCost"/>: every run's own <see cref="RunCost.InputCost"/>
    /// already has its priced cache-write tokens subtracted out. A total that leaves it out
    /// under-reports every tree that wrote to the prompt cache.
    /// </remarks>
    public decimal? CacheWriteCost { get; init; }

    /// <summary>Gets the currency.</summary>
    /// <remarks><see langword="null"/> when the tree's runs are priced in more than one (<see cref="CurrencyCount"/>).</remarks>
    public string? Currency { get; init; }

    /// <summary>Gets how many runs in the tree have an unknown price.</summary>
    public long RunsWithUnknownPricing { get; init; }

    /// <summary>Gets how many currencies the tree's runs are priced in.</summary>
    /// <remarks>
    /// <para>
    /// Amounts in two currencies are never added: a sum across currencies is not an
    /// amount. Above one, <see cref="InputCost"/>, <see cref="OutputCost"/>,
    /// <see cref="CachedInputCost"/>, <see cref="CacheWriteCost"/> and <see cref="Currency"/> are <see langword="null"/>,
    /// and so is <see cref="Total"/>; the runs keep their own costs
    /// (<see cref="RunRecord.Cost"/>). Zero when no run in the tree carries a currency.
    /// </para>
    /// <para>
    /// Currencies are compared without regard to letter case. The built-in pricing
    /// prices every run in <c>Tracon:Pricing:Currency</c>, so more than one comes from
    /// a custom <see cref="IRunPricingResolver"/> or from a currency setting changed
    /// while the tree was running.
    /// </para>
    /// </remarks>
    public int CurrencyCount { get; init; }

    /// <summary>Gets the tree's total cost — input, output, cache read and cache write together.</summary>
    /// <returns><see langword="null"/> when no run in the tree was ever priced.</returns>
    /// <remarks>Same rule as <see cref="RunCost.Total"/>: never add only some of the four.</remarks>
    public decimal? Total()
        => this is { InputCost: null, OutputCost: null, CachedInputCost: null, CacheWriteCost: null }
            ? null
            : (InputCost ?? 0m) + (OutputCost ?? 0m) + (CachedInputCost ?? 0m) + (CacheWriteCost ?? 0m);
}

/// <summary>Everything needed to open a new run.</summary>
public sealed record RunStartInfo
{
    /// <summary>Gets the run id. The caller produces it, so it knows the id straight away.</summary>
    public required Guid RunId { get; init; }

    /// <summary>
    /// Gets the name of the agent that runs. For workflow runs the workflow name
    /// is written instead, and for step runs the step's name; the rationale is on
    /// <see cref="RunRecord.AgentName"/>.
    /// </summary>
    public required string AgentName { get; init; }

    /// <summary>Gets whether this row records an agent, a workflow, an eval case or a step.</summary>
    public RunKind Kind { get; init; }

    /// <summary>Gets the name of the workflow, or <see langword="null"/> for agent runs.</summary>
    public string? WorkflowName { get; init; }

    /// <summary>Gets the start time (UTC).</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>
    /// Gets the initial status of the opened row. Defaults to <see cref="RunStatus.Running"/>.
    /// </summary>
    /// <remarks>
    /// A queued run opens as <see cref="RunStatus.Queued"/>. When
    /// <c>StartRunAsync</c> is called a SECOND time with the same
    /// <see cref="RunId"/> — once the worker actually runs the job, or once a workflow run that
    /// waited in its process for a concurrency slot has its slots — the store
    /// treats it as an upsert: no new row is opened, the existing row is updated
    /// with this field, normally to <see cref="RunStatus.Running"/>.
    /// </remarks>
    public RunStatus Status { get; init; } = RunStatus.Running;

    /// <summary>Gets the tenant id.</summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Gets the user the run belongs to, resolved from
    /// <see cref="IRunAttributionContext"/>, or <see langword="null"/> when it
    /// is unknown.
    /// </summary>
    /// <remarks>
    /// The value never comes from the request body. See
    /// <see cref="IRunAttributionContext.UserId"/>.
    /// </remarks>
    public string? UserId { get; init; }

    /// <summary>
    /// Gets the labels of the run, resolved from
    /// <see cref="IRunAttributionContext"/>, or <see langword="null"/> when
    /// there are none.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>Gets the session id.</summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Gets the model to use, resolved from the agent definition, or
    /// <see langword="null"/> when it is unknown.
    /// </summary>
    public string? ModelId { get; init; }

    /// <summary>
    /// Gets the provider of <c>ModelId</c>, resolved from the agent's
    /// primary <c>ModelBinding</c>, or <see langword="null"/> when it is
    /// unknown.
    /// </summary>
    public string? ModelProvider { get; init; }

    /// <summary>Gets whether the run streams.</summary>
    public bool IsStreaming { get; init; }

    /// <summary>Gets the id of the run that started this one, or <see langword="null"/> at the root.</summary>
    public Guid? ParentRunId { get; init; }

    /// <summary>Gets the id of the run at the root of the tree, or <see langword="null"/> at the root.</summary>
    public Guid? RootRunId { get; init; }

    /// <summary>Gets the depth in the tree. The root run is 0.</summary>
    public int Depth { get; init; }

    /// <summary>Gets the definition version this run measured, or <see langword="null"/> when unknown.</summary>
    public int? AgentVersion { get; init; }

    /// <summary>Gets the experiment this run belongs to, or <see langword="null"/> outside an experiment.</summary>
    public Guid? ExperimentId { get; init; }

    /// <summary>Gets the experiment variant this run was assigned to, or <see langword="null"/> outside an experiment.</summary>
    public string? Variant { get; init; }

    /// <summary>
    /// Gets the source run id when this run is a replay, or
    /// <see langword="null"/> for a normal run.
    /// </summary>
    public Guid? ReplayOfRunId { get; init; }

    /// <summary>
    /// Gets the id of the run this one continues after an interruption or a resume, or
    /// <see langword="null"/> for a run that is not a continuation.
    /// </summary>
    /// <remarks>
    /// Like <see cref="UserId"/> and <see cref="Labels"/>, the link survives a
    /// second <c>StartRunAsync</c> with the same <see cref="RunId"/> that carries
    /// none: the store keeps the value the first write stored. The party that
    /// opens a continuation writes its row first, with the link; the engine that
    /// runs it then writes the row again and does not know the link.
    /// </remarks>
    public Guid? ContinuedFromRunId { get; init; }

    /// <summary>
    /// Gets the culture the run was requested with, exactly as the caller wrote it (for example <c>"tr"</c> or
    /// <c>"tr-TR"</c>), or <see langword="null"/> when none was requested.
    /// </summary>
    /// <remarks>
    /// See <see cref="RunRecord.Culture"/>. Like <see cref="UserId"/> and <see cref="ContinuedFromRunId"/>, the value
    /// survives a second <c>StartRunAsync</c> with the same <see cref="RunId"/> that carries none: the store keeps the
    /// value the first write stored. At most 85 UTF-16 code units; SQL Server refuses a longer value.
    /// </remarks>
    public string? Culture { get; init; }
}

/// <summary>Everything needed to close a run.</summary>
public sealed record RunCompletion
{
    /// <summary>Gets the run id.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Gets the final status.</summary>
    public required RunStatus Status { get; init; }

    /// <summary>Gets the completion time (UTC).</summary>
    public required DateTimeOffset CompletedAt { get; init; }

    /// <summary>Gets the total number of events written.</summary>
    public long EventCount { get; init; }

    /// <summary>Gets the token usage.</summary>
    public RunUsage? Usage { get; init; }

    /// <summary>Gets the error information. Only populated for <see cref="RunStatus.Failed"/>.</summary>
    public RunError? Error { get; init; }

    /// <summary>
    /// Gets the computed cost. <see langword="null"/> when the model is unknown
    /// (a code agent, for example); when the model is known the value is populated
    /// even if the price is not (see <see cref="RunCost"/>).
    /// </summary>
    public RunCost? Cost { get; init; }

    /// <summary>
    /// Gets the non-token cost the run reported (<see cref="RunNonTokenCost"/>), or
    /// <see langword="null"/> when it reported none.
    /// </summary>
    /// <remarks>
    /// Written with the rest of the completion and never again: an item reported after
    /// the run closed is kept in the run's detail only.
    /// </remarks>
    public RunNonTokenCost? NonTokenCost { get; init; }

    /// <summary>
    /// Gets the model that actually answered, overriding <c>runs.model_id</c>
    /// when it differs from the value written at <c>RunStarted</c>.
    /// <see langword="null"/> leaves the stored value unchanged.
    /// </summary>
    /// <remarks>
    /// The row is written once, at run start, from the agent's primary
    /// <see cref="ModelBinding"/> — before it is known whether a
    /// <see cref="ModelBinding.Fallbacks"/> link will answer instead. This
    /// field lets completion correct the record so
    /// <c>IRunStore.GetStatisticsAsync</c>'s <c>ByModel</c> breakdown groups by
    /// the model that really ran. <see langword="null"/> is the
    /// overwhelmingly common case (no fallback happened) and is a deliberate
    /// no-op, not an omission.
    /// </remarks>
    public string? ModelId { get; init; }

    /// <summary>
    /// Gets the provider of the model that actually answered, overriding
    /// <c>runs.model_provider</c> the same way <c>ModelId</c> overrides
    /// <c>runs.model_id</c>. <see langword="null"/> leaves the stored value
    /// unchanged — the overwhelmingly common case (no fallback happened).
    /// </summary>
    public string? ModelProvider { get; init; }

    /// <summary>
    /// Gets the EXPECTED tenant of the run being closed. Defence in depth; when <see
    /// langword="null"/> no tenant check is made.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For the rationale, and why the ambient tenant is not used, see <c>RunEvent.TenantId</c>.
    /// </para>
    /// <para>
    /// The field is WRITE-side only and is removed from the transport contract with
    /// <see cref="JsonIgnoreAttribute"/>.
    /// </para>
    /// </remarks>
    [JsonIgnore]
    public string? TenantId { get; init; }
}

/// <summary>Query used to filter the run list.</summary>
/// <remarks>
/// Every filter is optional and the filters are combined with AND. <see cref="Statuses"/> and the values of a
/// <see cref="RunLabelFilter"/> are alternatives of one condition (<c>IN</c>); the filters of <see cref="Labels"/> are
/// conditions of their own. To ask for the newest run of each value of a label instead of every matching run, see
/// <see cref="IRunStore.ListLatestByLabelAsync"/>.
/// </remarks>
/// <example>
/// The queued, running or failed runs of four content items, in one call:
/// <code>
/// public sealed class ContentRunQueries(IRunStore store)
/// {
///     public ValueTask&lt;IReadOnlyList&lt;RunRecord&gt;&gt; ListAsync(CancellationToken cancellationToken)
///         =&gt; store.QueryRunsAsync(
///             new RunQuery
///             {
///                 Statuses = [RunStatus.Queued, RunStatus.Running, RunStatus.Failed],
///                 Labels = [new RunLabelFilter { Key = "contentId", Values = ["c-1", "c-2", "c-3", "c-4"] }],
///             },
///             cancellationToken);
/// }
/// </code>
/// </example>
public sealed record RunQuery
{
    /// <summary>Gets the agent whose runs are returned.</summary>
    public string? AgentName { get; init; }

    /// <summary>
    /// Gets the statuses whose runs are returned. <see langword="null"/> or an empty list applies no status filter.
    /// </summary>
    /// <remarks>
    /// A run matches when its status is any one of the listed ones (<c>status IN (...)</c>). A repeated entry is harmless.
    /// </remarks>
    public IReadOnlyList<RunStatus>? Statuses { get; init; }

    /// <summary>Gets the tenant whose runs are returned.</summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Gets the user whose runs are returned. <see langword="null"/> includes
    /// every user, including runs that carry no user at all.
    /// </summary>
    public string? UserId { get; init; }

    /// <summary>
    /// Gets the label conditions a returned run must satisfy, or <see langword="null"/> or an empty list to apply no
    /// label filter.
    /// </summary>
    /// <exception cref="ArgumentException">The list holds more than <see cref="RunLabels.MaxCount"/> filters.</exception>
    /// <remarks>
    /// <para>
    /// The filters are combined with AND: a run must satisfy every one of them. One filter asks for a key
    /// (<see cref="RunLabelFilter.Values"/> empty), or for a key with one of several values
    /// (<c>key IN (values)</c>). To ask for <c>team=payments</c> and <c>team=billing</c> as alternatives, list both
    /// values in ONE filter; two filters on the same key are an AND and no run satisfies both values.
    /// </para>
    /// <para>
    /// The condition is a key AND a value together: asking for <c>team=payments</c> must not also return
    /// <c>team=billing</c>.
    /// </para>
    /// </remarks>
    public IReadOnlyList<RunLabelFilter>? Labels
    {
        get;
        init
        {
            if (value is null)
            {
                field = null;
                return;
            }

            if (RunLabelFilter.CheckList(value) is { } problem)
            {
                throw new ArgumentException(problem, nameof(value));
            }

            field = value.ToArray();
        }
    }

    /// <summary>Gets the session whose runs are returned.</summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Gets the error type (<see cref="RunError.Type"/>) whose runs are returned.
    /// <see langword="null"/> includes every error type.
    /// </summary>
    public string? ErrorType { get; init; }

    /// <summary>
    /// Gets the error class (<see cref="RunError.Class"/>) whose runs are returned.
    /// <see langword="null"/> includes every run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A named class matches the runs that carry that class, whatever their status.
    /// </para>
    /// <para>
    /// <see cref="RunErrorClass.Unknown"/> is different: it matches only <see cref="RunStatus.Failed"/> runs, and also the
    /// failed runs that carry no class (written before error classification, or completed without an error). Those are
    /// the runs <see cref="IRunStore.GetStatisticsAsync"/> counts as <see cref="RunErrorClass.Unknown"/>.
    /// </para>
    /// </remarks>
    public RunErrorClass? ErrorClass { get; init; }

    /// <summary>Gets the lower bound on start time (UTC). The bound is exclusive.</summary>
    public DateTimeOffset? StartedAfter { get; init; }

    /// <summary>Gets the upper bound on start time (UTC). The bound is exclusive.</summary>
    public DateTimeOffset? StartedBefore { get; init; }

    /// <summary>
    /// Gets whether only root runs are returned. Defaults to <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// The default is deliberately <see langword="true"/>: when an agent calls other
    /// agents, every child call produces its own <c>runs</c> row and the list fills
    /// with runs the user never started. Child runs appear as a tree inside their
    /// own root's detail view; set this to <see langword="false"/> for the full list.
    /// </remarks>
    public bool OnlyRootRuns { get; init; } = true;

    /// <summary>
    /// Gets the run whose direct children are returned.
    /// </summary>
    /// <remarks>
    /// When a value is given, <see cref="OnlyRootRuns"/> is ignored: asking for
    /// child runs and filtering to roots contradict each other, and silently
    /// returning an empty list is hard to debug.
    /// </remarks>
    public Guid? ParentRunId { get; init; }

    /// <summary>Gets the tree whose runs are returned, including the root.</summary>
    public Guid? RootRunId { get; init; }

    /// <summary>Gets the number of records to skip.</summary>
    public int Skip { get; init; }

    /// <summary>Gets the maximum number of records to return.</summary>
    public int Take { get; init; } = 50;

    /// <summary>
    /// Gets the kind whose runs are returned. <see langword="null"/> includes
    /// every kind.
    /// </summary>
    /// <remarks>
    /// Judge runs are <see cref="RunKind.Eval"/> and do not appear in
    /// the default list (see <see cref="IRunStore.GetStatisticsAsync"/>); to see
    /// their cost, call <c>GET /api/runs?kind=Eval</c>.
    /// </remarks>
    public RunKind? Kind { get; init; }

    /// <summary>
    /// Gets the run whose continuations are returned: the runs whose
    /// <see cref="RunRecord.ContinuedFromRunId"/> is this value.
    /// <see langword="null"/> applies no filter.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A continuation points back at the run it continues, so this is how a
    /// chain is walked forward: ask for the continuations of the first run, then
    /// for those of the newest one returned, until none is left. Interrupted-run
    /// continuation (agent runs), workflow recovery and an operator's resume of a
    /// workflow run all write the link.
    /// </para>
    /// <para>
    /// The filter is combined with the others. A continuation is a root run, so
    /// the default <see cref="OnlyRootRuns"/> keeps it in the list.
    /// </para>
    /// </remarks>
    public Guid? ContinuedFromRunId { get; init; }
}

/// <summary>Filter for a time-series query.</summary>
public sealed record RunTimeSeriesQuery
{
    /// <summary>Gets the start of the range (UTC, inclusive).</summary>
    public required DateTimeOffset From { get; init; }

    /// <summary>Gets the end of the range (UTC, exclusive).</summary>
    public required DateTimeOffset To { get; init; }

    /// <summary>Gets the bucket width. Defaults to hourly.</summary>
    public TimeSeriesBucket Bucket { get; init; } = TimeSeriesBucket.Hour;

    /// <summary>Gets the agent whose runs are counted.</summary>
    public string? AgentName { get; init; }

    /// <summary>Gets the model whose runs are counted.</summary>
    public string? ModelId { get; init; }

    /// <summary>
    /// Gets the kind whose runs are counted. <see langword="null"/> includes every
    /// kind — unlike <see cref="IRunStore.GetStatisticsAsync"/>, this query does
    /// not exclude eval and workflow runs by default.
    /// </summary>
    public RunKind? Kind { get; init; }

    /// <summary>Gets the tenant filter. When empty, the current tenant is used.</summary>
    public string? TenantId { get; init; }
}

/// <remarks>
/// A run's price is a snapshot (<see cref="RunCost"/>): once a run carries a
/// known price (<see cref="PricingSource.Catalog"/> or
/// <see cref="PricingSource.Configuration"/>), recalculation never touches it
/// again. Only rows with <see cref="PricingSource.Unknown"/> — or no cost at
/// all, from before cost tracking existed — are candidates. A run whose usage
/// includes another model's tokens (<see cref="RunCost.IncludesOtherModels"/>)
/// is skipped too, even when it is unpriced: its usage cannot be priced whole at
/// the run's own model.
/// </remarks>
[Description("Result of a cost recalculation.")]
internal sealed record RunCostRecalculationResult
{
    [Description(
        "Gets the number of runs considered, that is those with a model and usage\n" +
        "AND an unpriced (`PricingSource.Unknown` or absent) cost.")]
    public required long RunsConsidered { get; init; }

    [Description("Gets the number of runs whose price resolved and was updated.")]
    public required long RunsUpdated { get; init; }

    [Description("Gets the number of runs whose price is still unknown afterwards.")]
    public required long RunsStillUnknown { get; init; }

    [Description(
        "Gets the number of runs skipped because they already carried a known\n" +
        "price, or because their usage includes tokens another model spent\n" +
        "(`includesOtherModels`). A priced run's cost is a snapshot and is never\n" +
        "rewritten; a run priced at several models cannot be priced whole at its own model.")]
    public required long RunsSkipped { get; init; }
}
