using System.Diagnostics.CodeAnalysis;

namespace Tracon;

/// <summary>
/// Single-run lookup, filtered queries, tenant ownership and tree totals.
/// </summary>
internal sealed partial class InMemoryRunStore
{
    /// <inheritdoc />
    public ValueTask<RunRecord?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        TryGetOwnedRun(runId, out var record);

        return new ValueTask<RunRecord?>(record is null ? null : WithTreeTotals(record));
    }

    /// <summary>
    /// Says whether a record satisfies a label filter.
    /// </summary>
    /// <remarks>
    /// A <see langword="null"/> key applies no filter. A key with no value
    /// matches any value of that key; the value alone is meaningless without a
    /// key and is ignored, which mirrors the SQL providers.
    /// </remarks>
    private static bool MatchesLabel(RunRecord record, string? labelKey, string? labelValue)
    {
        if (labelKey is not { Length: > 0 })
        {
            return true;
        }

        if (record.Labels is not { } labels || !labels.TryGetValue(labelKey, out var actual))
        {
            return false;
        }

        return labelValue is null || string.Equals(actual, labelValue, StringComparison.Ordinal);
    }

    /// <summary>
    /// Says whether a record satisfies every label filter of a query.
    /// </summary>
    /// <remarks>
    /// The filters are combined with AND. A filter without values asks only for the key; a filter with values asks for the
    /// key with one of them, compared ordinally like the SQL providers.
    /// </remarks>
    private static bool MatchesLabelFilters(RunRecord record, IReadOnlyList<RunLabelFilter>? filters)
    {
        if (filters is not { Count: > 0 })
        {
            return true;
        }

        foreach (var filter in filters)
        {
            if (record.Labels is not { } labels || !labels.TryGetValue(filter.Key, out var actual))
            {
                return false;
            }

            if (filter.Values is { Count: > 0 } values && !ContainsOrdinal(values, actual))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsOrdinal(IReadOnlyList<string> values, string candidate)
    {
        for (var index = 0; index < values.Count; index++)
        {
            if (string.Equals(values[index], candidate, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Adds an optional counter, staying <see langword="null"/> while NEITHER side reported one.</summary>
    private static long? Accumulate(long? running, long? value)
        => value is null ? running : (running ?? 0) + value.Value;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RunRecord>> QueryRunsAsync(RunQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveTenantId = AmbientTenantScope.NormalizeOrNull(query.TenantId) ?? _tenantContext.TenantId;

        // SessionId is set only on the ROOT run; a child
        // run's own SessionId is always null. A direct equality check would
        // therefore never match any child run when given together with
        // "includeChildren=true". First collect the identities of the ROOT
        // runs belonging to this session, then match each record against its
        // own tree's ROOT (RootRunId ?? Id).
        HashSet<Guid>? sessionRootIds = null;

        if (query.SessionId is { } sessionId)
        {
            sessionRootIds = [];

            foreach (var candidate in _runs.Values)
            {
                if (string.Equals(candidate.SessionId, sessionId, StringComparison.Ordinal)
                    && string.Equals(candidate.TenantId, effectiveTenantId, StringComparison.Ordinal))
                {
                    sessionRootIds.Add(candidate.Id);
                }
            }
        }

        var matches = new List<RunRecord>();

        foreach (var record in _runs.Values)
        {
            if (query.AgentName is { } agentName && !string.Equals(record.AgentName, agentName, StringComparison.Ordinal))
            {
                continue;
            }

            if (query.Statuses is { Count: > 0 } statuses && !statuses.Contains(record.Status))
            {
                continue;
            }

            if (query.Kind is { } kind && record.Kind != kind)
            {
                continue;
            }

            if (query.UserId is { } userId && !string.Equals(record.UserId, userId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!MatchesLabelFilters(record, query.Labels))
            {
                continue;
            }

            if (!string.Equals(record.TenantId, effectiveTenantId, StringComparison.Ordinal))
            {
                continue;
            }

            if (sessionRootIds is not null && !sessionRootIds.Contains(record.RootRunId ?? record.Id))
            {
                continue;
            }

            if (query.ErrorType is { } errorType && !string.Equals(record.Error?.Type, errorType, StringComparison.Ordinal))
            {
                continue;
            }

            if (query.StartedAfter is { } after && record.StartedAt <= after)
            {
                continue;
            }

            if (query.StartedBefore is { } before && record.StartedAt >= before)
            {
                continue;
            }

            if (query.ErrorClass is { } errorClass && !MatchesErrorClass(record, errorClass))
            {
                continue;
            }

            if (query.ContinuedFromRunId is { } continuedFrom && record.ContinuedFromRunId != continuedFrom)
            {
                continue;
            }

            if (query.RootRunId is { } rootRunId
                && record.RootRunId != rootRunId
                && record.Id != rootRunId)
            {
                continue;
            }

            // The parent filter deliberately overrides the root filter: the
            // two are logically contradictory, and silently returning an
            // empty list is a hard-to-debug behavior.
            if (query.ParentRunId is { } parentRunId)
            {
                if (record.ParentRunId != parentRunId)
                {
                    continue;
                }
            }
            else if (query.OnlyRootRuns && record.ParentRunId is not null)
            {
                continue;
            }

            matches.Add(record);
        }

        matches.Sort(static (left, right) => right.StartedAt.CompareTo(left.StartedAt));

        var start = Math.Clamp(query.Skip, 0, matches.Count);
        var count = Math.Clamp(query.Take, 0, matches.Count - start);
        var page = matches.GetRange(start, count);

        for (var index = 0; index < page.Count; index++)
        {
            page[index] = WithTreeTotals(page[index]);
        }

        return new ValueTask<IReadOnlyList<RunRecord>>(page);
    }

    /// <summary>
    /// Says whether a run belongs to an error class. <see cref="RunErrorClass.Unknown"/> takes failed runs only, with or
    /// without a recorded class, as the statistics count them; a named class takes the rows that carry it.
    /// </summary>
    private static bool MatchesErrorClass(RunRecord record, RunErrorClass errorClass)
        => errorClass == RunErrorClass.Unknown
            ? record.Status == RunStatus.Failed && (record.Error?.Class ?? RunErrorClass.Unknown) == RunErrorClass.Unknown
            : record.Error?.Class == errorClass;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RunRecord>> ListLatestByLabelAsync(
        LatestRunQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveTenantId = AmbientTenantScope.NormalizeOrNull(query.TenantId) ?? _tenantContext.TenantId;
        var wantedValues = query.LabelValues is { Count: > 0 } values ? new HashSet<string>(values, StringComparer.Ordinal) : null;

        // The filters narrow first; the newest run of each value is chosen among what is left; the status filter looks at
        // the run that was chosen. A status filter applied before the choice would bring back an old failure that a newer
        // run has already replaced.
        var newest = new Dictionary<string, RunRecord>(StringComparer.Ordinal);

        foreach (var record in _runs.Values)
        {
            if (!string.Equals(record.TenantId, effectiveTenantId, StringComparison.Ordinal))
            {
                continue;
            }

            if (record.Labels is not { } labels || !labels.TryGetValue(query.LabelKey, out var labelValue))
            {
                continue;
            }

            if (wantedValues is not null && !wantedValues.Contains(labelValue))
            {
                continue;
            }

            if (query.AgentName is { } agentName && !string.Equals(record.AgentName, agentName, StringComparison.Ordinal))
            {
                continue;
            }

            if (query.Kind is { } kind && record.Kind != kind)
            {
                continue;
            }

            if (query.UserId is { } userId && !string.Equals(record.UserId, userId, StringComparison.Ordinal))
            {
                continue;
            }

            if (query.OnlyRootRuns && record.ParentRunId is not null)
            {
                continue;
            }

            if (!newest.TryGetValue(labelValue, out var kept) || IsNewer(record, kept))
            {
                newest[labelValue] = record;
            }
        }

        var chosen = new List<RunRecord>(newest.Count);

        foreach (var record in newest.Values)
        {
            if (query.LatestStatuses is { Count: > 0 } statuses && !statuses.Contains(record.Status))
            {
                continue;
            }

            chosen.Add(record);
        }

        chosen.Sort(static (left, right) => IsNewer(left, right) ? -1 : IsNewer(right, left) ? 1 : 0);

        var start = Math.Clamp(query.Skip, 0, chosen.Count);
        var count = Math.Clamp(query.Take, 0, chosen.Count - start);
        var page = chosen.GetRange(start, count);

        for (var index = 0; index < page.Count; index++)
        {
            page[index] = WithTreeTotals(page[index]);
        }

        return new ValueTask<IReadOnlyList<RunRecord>>(page);
    }

    /// <summary>Says whether a run is newer than another: the later start wins, and the larger identity breaks a tie.</summary>
    private static bool IsNewer(RunRecord candidate, RunRecord other)
        => candidate.StartedAt > other.StartedAt
           || (candidate.StartedAt == other.StartedAt && candidate.Id.CompareTo(other.Id) > 0);

    /// <summary>
    /// Adds the child run count and tree total to the record.
    /// </summary>
    /// <remarks>
    /// Values are not stored; they are computed at read time. If stored,
    /// every child run's completion would have to update every record above
    /// it, and the write path would grow more expensive with depth.
    /// </remarks>
    /// <summary>Whether the run belongs to the current tenant.</summary>
    /// <param name="runId">The run's identity.</param>
    /// <returns><see langword="true"/> if the record exists and the tenant matches.</returns>
    private bool IsOwnedByCurrentTenant(Guid runId) => TryGetOwnedRun(runId, out _);

    /// <summary>Returns the run only if it belongs to the current tenant.</summary>
    /// <param name="runId">The run's identity.</param>
    /// <param name="record">The record found; <see langword="null"/> if not owned.</param>
    /// <returns><see langword="true"/> if the record was found.</returns>
    private bool TryGetOwnedRun(Guid runId, [NotNullWhen(true)] out RunRecord? record)
    {
        if (_runs.TryGetValue(runId, out var found)
            && string.Equals(found.TenantId, _tenantContext.TenantId, StringComparison.Ordinal))
        {
            record = found;
            return true;
        }

        record = null;
        return false;
    }

    private RunRecord WithTreeTotals(RunRecord record)
    {
        var children = 0;
        long input = 0, output = 0, total = 0;
        var sawUsage = record.Usage is not null;

        // 🚨 The breakdown counters stay NULL-PRESERVING while the three
        // totals above sum from zero: a tree in which no provider ever reported
        // cache usage must report "not measured", not "measured zero".
        long? cachedInput = null, reasoning = null, audioInput = null, audioOutput = null;
        long? cacheWrite = null, cacheWriteLong = null;

        void AccumulateUsage(RunUsage usage)
        {
            input += usage.InputTokens ?? 0;
            output += usage.OutputTokens ?? 0;
            total += usage.TotalTokens ?? 0;

            cachedInput = Accumulate(cachedInput, usage.CachedInputTokens);
            reasoning = Accumulate(reasoning, usage.ReasoningTokens);
            audioInput = Accumulate(audioInput, usage.AudioInputTokens);
            audioOutput = Accumulate(audioOutput, usage.AudioOutputTokens);
            cacheWrite = Accumulate(cacheWrite, usage.CacheWriteInputTokens);
            cacheWriteLong = Accumulate(cacheWriteLong, usage.CacheWriteLongInputTokens);
        }

        if (record.Usage is { } ownUsage)
        {
            AccumulateUsage(ownUsage);
        }

        var sawCost = false;
        decimal? inputCost = null;
        decimal? outputCost = null;
        decimal? cachedInputCost = null;
        decimal? cacheWriteCost = null;
        string? costCurrency = null;
        long unknownPricing = 0;

        // Amounts in two currencies are never added. Only a run that carries an
        // amount counts, and letter case is not a second currency; the SQL stores count
        // the same way (CurrencyTotals).
        var costCurrencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? pricedCurrency = null;

        void AccumulateCost(RunCost? cost)
        {
            if (cost is null)
            {
                return;
            }

            sawCost = true;
            costCurrency ??= cost.Currency;

            if (cost.Currency is { Length: > 0 } currency && cost.Total() is not null)
            {
                costCurrencies.Add(currency);
                pricedCurrency ??= currency;
            }

            if (cost.Source == PricingSource.Unknown)
            {
                unknownPricing++;
            }

            if (cost.InputCost is { } ic)
            {
                inputCost = (inputCost ?? 0) + ic;
            }

            if (cost.OutputCost is { } oc)
            {
                outputCost = (outputCost ?? 0) + oc;
            }

            // 🚨 A THIRD addend of the tree total, not a subset of InputCost: each
            // run's own InputCost already excludes its cached tokens. Leaving it
            // out under-reports every tree that hit the prompt cache.
            if (cost.CachedInputCost is { } cc)
            {
                cachedInputCost = (cachedInputCost ?? 0) + cc;
            }

            // 🚨 The FOURTH addend, for the same reason: each run's InputCost excludes the
            // cache-written tokens it priced at their own rate.
            if (cost.CacheWriteCost is { } cwc)
            {
                cacheWriteCost = (cacheWriteCost ?? 0) + cwc;
            }
        }

        AccumulateCost(record.Cost);

        // The reported (non-token) cost is a total of its own, never a term of the
        // token cost above. A tree "saw" it when any run in it closed with a snapshot.
        var sawNonToken = false;
        decimal? nonTokenAmount = null;
        string? nonTokenCurrency = null;
        var nonTokenEstimated = false;
        var nonTokenUnsummed = 0;
        var nonTokenCurrencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? reportedCurrency = null;

        void AccumulateNonToken(RunNonTokenCost? nonToken)
        {
            if (nonToken is null)
            {
                return;
            }

            sawNonToken = true;
            nonTokenCurrency ??= nonToken.Currency;

            if (nonToken.Currency is { Length: > 0 } currency && nonToken.Amount is not null)
            {
                nonTokenCurrencies.Add(currency);
                reportedCurrency ??= currency;
            }
            nonTokenEstimated |= nonToken.IsEstimated;
            nonTokenUnsummed += nonToken.UnsummedItemCount;

            if (nonToken.Amount is { } amount)
            {
                nonTokenAmount = (nonTokenAmount ?? 0) + amount;
            }
        }

        AccumulateNonToken(record.NonTokenCost);

        // 🚨 Walk the table itself, not `_runs.Values`: `Values` copies every reference into a new collection on each
        // access, and this method runs once for each row of a page. A page of 50 over the 1,000-run limit allocated about
        // 444 KB for the copies alone. Each record is immutable, so a walk that is not a point-in-time snapshot still sees
        // every run as it was either before or after a concurrent write, never half of one.
        foreach (var (_, candidate) in _runs)
        {
            if (candidate.ParentRunId == record.Id)
            {
                children++;
            }

            if (candidate.RootRunId != record.Id)
            {
                continue;
            }

            if (candidate.Usage is { } usage)
            {
                sawUsage = true;
                AccumulateUsage(usage);
            }

            AccumulateCost(candidate.Cost);
            AccumulateNonToken(candidate.NonTokenCost);
        }

        return record with
        {
            ChildRunCount = children,
            TreeUsage = sawUsage
                ? new RunUsage
                {
                    InputTokens = input,
                    OutputTokens = output,
                    TotalTokens = total,
                    CachedInputTokens = cachedInput,
                    ReasoningTokens = reasoning,
                    AudioInputTokens = audioInput,
                    AudioOutputTokens = audioOutput,
                    CacheWriteInputTokens = cacheWrite,
                    CacheWriteLongInputTokens = cacheWriteLong,
                }
                : null,
            TreeCost = sawCost
                ? CurrencyTotals.Tree(
                    inputCost,
                    outputCost,
                    cachedInputCost,
                    cacheWriteCost,
                    pricedCurrency ?? costCurrency,
                    costCurrencies.Count,
                    unknownPricing)
                : null,
            TreeNonTokenCost = sawNonToken
                ? CurrencyTotals.NonToken(
                    nonTokenAmount,
                    reportedCurrency ?? nonTokenCurrency,
                    nonTokenCurrencies.Count,
                    nonTokenEstimated,
                    nonTokenUnsummed)
                : null,
        };
    }
}
