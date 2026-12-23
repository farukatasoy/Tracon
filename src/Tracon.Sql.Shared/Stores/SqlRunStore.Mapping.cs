using System.Data.Common;
using System.Globalization;

namespace Tracon;

// Maps data reader rows to records and binds nullable command parameters.
internal sealed partial class SqlRunStore
{
    private DbCommand CreateCommand(string sql) => _context.CreateCommand(sql);

    private RunEvent ReadEvent(DbDataReader reader)
        => new()
        {
            RunId = reader.GetGuid(0),
            Sequence = reader.GetInt64(1),
            Type = (RunEventType)reader.GetInt16(2),
            Text = ProtectedValue.Read(_context, DbHelpers.GetNullableString(reader, 3)),
            ToolName = DbHelpers.GetNullableString(reader, 4),
            ToolCallId = DbHelpers.GetNullableString(reader, 5),
            Payload = ProtectedValue.Read(_context, DbHelpers.GetNullableString(reader, 6)),
            Timestamp = DbHelpers.GetTimestamp(reader, 7),
            CustomType = DbHelpers.GetNullableString(reader, 8),
        };

    /// <summary>
    /// Reads the RETURNING/OUTPUT columns of <c>ClaimOrphanedRuns</c>. Deliberately
    /// SEPARATE from <see cref="ReadRun"/>: that one relies on a LATERAL/OUTER
    /// APPLY join for tree totals, which orphan reclamation does not need to
    /// pay for -- a run that has never completed has neither usage nor cost
    /// to aggregate.
    /// </summary>
    private static RunRecord ReadOrphanedRun(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            TenantId = reader.GetString(1),
            AgentName = reader.GetString(2),
            SessionId = DbHelpers.GetNullableString(reader, 3),
            Status = (RunStatus)reader.GetInt16(4),
            StartedAt = DbHelpers.GetTimestamp(reader, 5),
            CompletedAt = reader.IsDBNull(6) ? null : DbHelpers.GetTimestamp(reader, 6),
            IsStreaming = reader.GetBoolean(7),
            ModelId = DbHelpers.GetNullableString(reader, 8),
            Kind = (RunKind)reader.GetInt16(9),
            WorkflowName = DbHelpers.GetNullableString(reader, 10),
            AgentVersion = reader.IsDBNull(11) ? null : reader.GetInt32(11),
            ExperimentId = reader.IsDBNull(12) ? null : reader.GetGuid(12),
            Variant = DbHelpers.GetNullableString(reader, 13),
            ReplayOfRunId = reader.IsDBNull(14) ? null : reader.GetGuid(14),
            ParentRunId = reader.IsDBNull(15) ? null : reader.GetGuid(15),
            RootRunId = reader.IsDBNull(16) ? null : reader.GetGuid(16),
            Depth = reader.GetInt16(17),
            EventCount = reader.GetInt64(18),
            Error = new RunError
            {
                Type = reader.GetString(19),
                Message = DbHelpers.GetNullableString(reader, 20) ?? string.Empty,
                Class = reader.IsDBNull(21) ? null : (RunErrorClass)reader.GetInt16(21),
                Fingerprint = DbHelpers.GetNullableString(reader, 22),
            },

            // 🚨 23: NULL on every row written
            // before the column existed, and on every run that is not a continuation.
            ContinuedFromRunId = reader.IsDBNull(23) ? null : reader.GetGuid(23),

            // 🚨 24: Reconciliation reads it to leave a
            // run the operator asked to cancel closed instead of opening a continuation.
            CancelRequestedAt = DbHelpers.GetNullableTimestamp(reader, 24),

            // 25: the continuation the reconciler opens writes it on its queued row.
            Culture = DbHelpers.GetNullableString(reader, 25),
        };

    private static RunRecord ReadRun(DbDataReader reader)
    {
        var errorType = DbHelpers.GetNullableString(reader, RunOrdinals.ErrorType);
        var ownUsage = ReadUsage(reader);
        var ownCost = ReadCost(reader);
        var ownNonTokenCost = ReadNonTokenCost(reader);

        return new RunRecord
        {
            Id = reader.GetGuid(RunOrdinals.Id),
            TenantId = reader.GetString(RunOrdinals.TenantId),
            AgentName = reader.GetString(RunOrdinals.AgentName),
            SessionId = DbHelpers.GetNullableString(reader, RunOrdinals.SessionId),
            Status = (RunStatus)reader.GetInt16(RunOrdinals.Status),
            StartedAt = DbHelpers.GetTimestamp(reader, RunOrdinals.StartedAt),
            CompletedAt = reader.IsDBNull(RunOrdinals.CompletedAt) ? null : DbHelpers.GetTimestamp(reader, RunOrdinals.CompletedAt),
            IsStreaming = reader.GetBoolean(RunOrdinals.IsStreaming),
            Usage = ownUsage,
            EventCount = reader.GetInt64(RunOrdinals.EventCount),
            ModelId = DbHelpers.GetNullableString(reader, RunOrdinals.ModelId),
            ModelProvider = DbHelpers.GetNullableString(reader, RunOrdinals.ModelProvider),
            ParentRunId = reader.IsDBNull(RunOrdinals.ParentRunId) ? null : reader.GetGuid(RunOrdinals.ParentRunId),
            RootRunId = reader.IsDBNull(RunOrdinals.RootRunId) ? null : reader.GetGuid(RunOrdinals.RootRunId),
            Depth = reader.GetInt16(RunOrdinals.Depth),
            ChildRunCount = reader.IsDBNull(RunOrdinals.ChildCount) ? 0 : reader.GetInt32(RunOrdinals.ChildCount),
            TreeUsage = ReadTreeUsage(reader, ownUsage),
            Kind = (RunKind)reader.GetInt16(RunOrdinals.Kind),
            WorkflowName = DbHelpers.GetNullableString(reader, RunOrdinals.WorkflowName),
            AgentVersion = reader.IsDBNull(RunOrdinals.AgentVersion) ? null : reader.GetInt32(RunOrdinals.AgentVersion),
            ExperimentId = reader.IsDBNull(RunOrdinals.ExperimentId) ? null : reader.GetGuid(RunOrdinals.ExperimentId),
            Variant = DbHelpers.GetNullableString(reader, RunOrdinals.Variant),
            Cost = ownCost,
            TreeCost = ReadTreeCost(reader, ownCost),

            // NULL on old rows; that means
            // the row is not a replay.
            ReplayOfRunId = reader.IsDBNull(RunOrdinals.ReplayOfRunId) ? null : reader.GetGuid(RunOrdinals.ReplayOfRunId),

            // Appended at the END. NULL on every row
            // written before the columns existed, and on every run of an
            // application that registers no IRunAttributionContext (no
            // backfill).
            UserId = DbHelpers.GetNullableString(reader, RunOrdinals.UserId),
            Labels = JsonStringMapCodec.Deserialize(DbHelpers.GetNullableString(reader, RunOrdinals.Labels)),

            // Columns ALWAYS appended at the end. On old
            // rows error_class is NULL -- it falls into the Unknown bucket
            // (RunStatistics.ByErrorClass; no backfill).
            Error = errorType is null
                ? null
                : new RunError
                {
                    Type = errorType,
                    Message = DbHelpers.GetNullableString(reader, RunOrdinals.ErrorMessage) ?? string.Empty,
                    Class = reader.IsDBNull(RunOrdinals.ErrorClass) ? null : (RunErrorClass)reader.GetInt16(RunOrdinals.ErrorClass),
                    Fingerprint = DbHelpers.GetNullableString(reader, RunOrdinals.ErrorFingerprint),
                },

            // Added at the END (after tree.cost_cached_input,
            // the last column appended). NULL on every row written
            // before the column existed, and on every run that is not a continuation.
            ContinuedFromRunId = reader.IsDBNull(RunOrdinals.ContinuedFromRunId) ? null : reader.GetGuid(RunOrdinals.ContinuedFromRunId),

            // Appended at the END. NULL on every row written before the
            // columns existed and on every run that reported nothing beyond tokens.
            NonTokenCost = ownNonTokenCost,
            TreeNonTokenCost = ReadTreeNonTokenCost(reader, ownNonTokenCost),

            // Appended at the END. NULL on every row written before the
            // column existed and on every run no operator asked to cancel from another instance.
            CancelRequestedAt = DbHelpers.GetNullableTimestamp(reader, RunOrdinals.CancelRequestedAt),

            // Appended at the END. NULL on a run that asked for no culture and on every row written before the column.
            Culture = DbHelpers.GetNullableString(reader, RunOrdinals.Culture),
        };
    }

    /// <summary>Combines the tree's token total with the record's own usage.</summary>
    /// <remarks>
    /// The subquery only aggregates <em>descendant</em> runs; the record's own
    /// usage is added here. If neither the record nor the tree has usage, the
    /// value stays <see langword="null"/>: writing zero would make "the
    /// provider reported no tokens" indistinguishable from "no tokens were
    /// spent at all".
    /// </remarks>
    private static RunUsage? ReadTreeUsage(DbDataReader reader, RunUsage? ownUsage)
    {
        var descendantRows = reader.IsDBNull(RunOrdinals.UsageRows) ? 0 : reader.GetInt64(RunOrdinals.UsageRows);

        if (descendantRows == 0 && ownUsage is null)
        {
            return null;
        }

        return new RunUsage
        {
            InputTokens = (reader.IsDBNull(RunOrdinals.TreeInputTokens) ? 0 : reader.GetInt64(RunOrdinals.TreeInputTokens)) + (ownUsage?.InputTokens ?? 0),
            OutputTokens = (reader.IsDBNull(RunOrdinals.TreeOutputTokens) ? 0 : reader.GetInt64(RunOrdinals.TreeOutputTokens)) + (ownUsage?.OutputTokens ?? 0),
            TotalTokens = (reader.IsDBNull(RunOrdinals.TreeTotalTokens) ? 0 : reader.GetInt64(RunOrdinals.TreeTotalTokens)) + (ownUsage?.TotalTokens ?? 0),

            // 🚨 The tree cache/reasoning/audio ordinals use a NULL-PRESERVING
            // sum, unlike the three totals above: the SQL text deliberately
            // does NOT COALESCE them to zero, so "nobody in this tree reported
            // cache usage" survives as null instead of becoming an observed zero.
            CachedInputTokens = AddTreeCounter(reader, RunOrdinals.TreeCachedInputTokens, ownUsage?.CachedInputTokens),
            ReasoningTokens = AddTreeCounter(reader, RunOrdinals.TreeReasoningTokens, ownUsage?.ReasoningTokens),
            AudioInputTokens = AddTreeCounter(reader, RunOrdinals.TreeAudioInputTokens, ownUsage?.AudioInputTokens),
            AudioOutputTokens = AddTreeCounter(reader, RunOrdinals.TreeAudioOutputTokens, ownUsage?.AudioOutputTokens),
            CacheWriteInputTokens = AddTreeCounter(reader, RunOrdinals.TreeCacheWriteInputTokens, ownUsage?.CacheWriteInputTokens),
            CacheWriteLongInputTokens = AddTreeCounter(reader, RunOrdinals.TreeCacheWriteLongInputTokens, ownUsage?.CacheWriteLongInputTokens),
        };
    }

    /// <summary>Adds a descendant total to the record's own counter, staying null when NEITHER exists.</summary>
    private static long? AddTreeCounter(DbDataReader reader, int ordinal, long? own)
    {
        var descendants = reader.IsDBNull(ordinal) ? (long?)null : reader.GetInt64(ordinal);

        return descendants is null && own is null ? null : (descendants ?? 0) + (own ?? 0);
    }

    /// <remarks>
    /// The token breakdown ordinals participate in the "did the provider report
    /// anything at all" test below: a provider that reports ONLY a cache count
    /// still measured something, and returning <see langword="null"/> would
    /// throw that measurement away.
    /// </remarks>
    private static RunUsage? ReadUsage(DbDataReader reader)
    {
        if (reader.IsDBNull(RunOrdinals.InputTokens) && reader.IsDBNull(RunOrdinals.OutputTokens) && reader.IsDBNull(RunOrdinals.TotalTokens)
            && reader.IsDBNull(RunOrdinals.CachedInputTokens) && reader.IsDBNull(RunOrdinals.ReasoningTokens)
            && reader.IsDBNull(RunOrdinals.AudioInputTokens) && reader.IsDBNull(RunOrdinals.AudioOutputTokens)
            && reader.IsDBNull(RunOrdinals.CacheWriteInputTokens) && reader.IsDBNull(RunOrdinals.CacheWriteLongInputTokens))
        {
            return null;
        }

        return new RunUsage
        {
            InputTokens = reader.IsDBNull(RunOrdinals.InputTokens) ? null : reader.GetInt64(RunOrdinals.InputTokens),
            OutputTokens = reader.IsDBNull(RunOrdinals.OutputTokens) ? null : reader.GetInt64(RunOrdinals.OutputTokens),
            TotalTokens = reader.IsDBNull(RunOrdinals.TotalTokens) ? null : reader.GetInt64(RunOrdinals.TotalTokens),
            CachedInputTokens = reader.IsDBNull(RunOrdinals.CachedInputTokens) ? null : reader.GetInt64(RunOrdinals.CachedInputTokens),
            ReasoningTokens = reader.IsDBNull(RunOrdinals.ReasoningTokens) ? null : reader.GetInt64(RunOrdinals.ReasoningTokens),
            AudioInputTokens = reader.IsDBNull(RunOrdinals.AudioInputTokens) ? null : reader.GetInt64(RunOrdinals.AudioInputTokens),
            AudioOutputTokens = reader.IsDBNull(RunOrdinals.AudioOutputTokens) ? null : reader.GetInt64(RunOrdinals.AudioOutputTokens),
            CacheWriteInputTokens = reader.IsDBNull(RunOrdinals.CacheWriteInputTokens) ? null : reader.GetInt64(RunOrdinals.CacheWriteInputTokens),
            CacheWriteLongInputTokens = reader.IsDBNull(RunOrdinals.CacheWriteLongInputTokens) ? null : reader.GetInt64(RunOrdinals.CacheWriteLongInputTokens),
        };
    }

    /// <summary>
    /// Reads the record's own cost. A NULL <c>pricing_source</c> means the
    /// model was never known at all (different from
    /// <see cref="PricingSource.Unknown"/>): in that case it returns
    /// <see langword="null"/>.
    /// </summary>
    private static RunCost? ReadCost(DbDataReader reader)
    {
        if (reader.IsDBNull(RunOrdinals.PricingSource))
        {
            return null;
        }

        return new RunCost
        {
            InputCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.InputCost),
            InputPricePerMillionTokens = DbHelpers.GetNullableDecimal(reader, RunOrdinals.InputPricePerMillionTokens),
            OutputCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.OutputCost),
            OutputPricePerMillionTokens = DbHelpers.GetNullableDecimal(reader, RunOrdinals.OutputPricePerMillionTokens),

            // Appended. NULL when no cache rate was
            // configured -- which is NOT the same as PricingSource.Unknown.
            CachedInputCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.CachedInputCost),
            CachedInputPricePerMillionTokens = DbHelpers.GetNullableDecimal(reader, RunOrdinals.CachedInputPricePerMillionTokens),

            // Appended. NULL on every row written before the columns existed,
            // and on every run whose write was not priced (no rate, or none reported).
            CacheWriteCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.CacheWriteCost),
            CacheWritePricePerMillionTokens = DbHelpers.GetNullableDecimal(reader, RunOrdinals.CacheWritePricePerMillionTokens),
            CacheWriteLongPricePerMillionTokens = DbHelpers.GetNullableDecimal(reader, RunOrdinals.CacheWriteLongPricePerMillionTokens),

            // Appended. NULL on every row written before the column existed: not known.
            IncludesOtherModels = reader.IsDBNull(RunOrdinals.CostIncludesOtherModels)
                ? null
                : DbHelpers.ToBoolean(reader.GetValue(RunOrdinals.CostIncludesOtherModels)),
            Currency = DbHelpers.GetNullableString(reader, RunOrdinals.CostCurrency),
            Source = (PricingSource)reader.GetInt16(RunOrdinals.PricingSource),
        };
    }

    /// <summary>Combines the tree's cost total with the record's own cost.</summary>
    /// <remarks>Same rationale as <see cref="ReadTreeUsage"/>.</remarks>
    private static RunTreeCost? ReadTreeCost(DbDataReader reader, RunCost? ownCost)
    {
        var pricedDescendants = reader.IsDBNull(RunOrdinals.PricingRows) ? 0 : reader.GetInt64(RunOrdinals.PricingRows);

        if (pricedDescendants == 0 && ownCost is null)
        {
            return null;
        }

        var inputCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.TreeCostInput);
        var outputCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.TreeCostOutput);

        if (ownCost?.InputCost is { } ownInput)
        {
            inputCost = (inputCost ?? 0) + ownInput;
        }

        if (ownCost?.OutputCost is { } ownOutput)
        {
            outputCost = (outputCost ?? 0) + ownOutput;
        }

        var unknownPricing = (reader.IsDBNull(RunOrdinals.UnknownPricingRows) ? 0 : reader.GetInt64(RunOrdinals.UnknownPricingRows))
            + (ownCost?.Source == PricingSource.Unknown ? 1 : 0);

        // The descendants' cache charge: a THIRD addend of the tree total, not
        // a subset of InputCost -- every run's own InputCost already excludes
        // its cached tokens.
        var cachedInputCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.TreeCostCachedInput);

        if (ownCost?.CachedInputCost is { } ownCached)
        {
            cachedInputCost = (cachedInputCost ?? 0) + ownCached;
        }

        // The descendants' cache write: a FOURTH addend, for the same reason.
        var cacheWriteCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.TreeCostCacheWrite);

        if (ownCost?.CacheWriteCost is { } ownWritten)
        {
            cacheWriteCost = (cacheWriteCost ?? 0) + ownWritten;
        }

        // The query counts the descendants' currencies the own row does not carry,
        // so the own one, when it carries an amount, adds exactly one.
        var currencies = ToCurrencyCount(reader, RunOrdinals.TreeCostCurrencies)
            + (ownCost is { Currency.Length: > 0 } && ownCost.Total() is not null ? 1 : 0);

        return CurrencyTotals.Tree(
            inputCost,
            outputCost,
            cachedInputCost,
            cacheWriteCost,
            DbHelpers.GetNullableString(reader, RunOrdinals.TreeCostCurrency) ?? ownCost?.Currency,
            currencies,
            unknownPricing);
    }

    /// <summary>Reads the run's own reported non-token total.</summary>
    /// <remarks>
    /// <c>non_token_unsummed</c> is the presence marker: NULL means the run reported
    /// nothing (every row written before the column existed included), so no object is constructed --
    /// an empty <see cref="RunNonTokenCost"/> would say "reported, and it was nothing".
    /// </remarks>
    private static RunNonTokenCost? ReadNonTokenCost(DbDataReader reader)
    {
        if (reader.IsDBNull(RunOrdinals.NonTokenUnsummed))
        {
            return null;
        }

        var amount = DbHelpers.GetNullableDecimal(reader, RunOrdinals.NonTokenCost);
        var currency = DbHelpers.GetNullableString(reader, RunOrdinals.NonTokenCurrency);

        return new RunNonTokenCost
        {
            Amount = amount,
            Currency = currency,
            CurrencyCount = amount is null ? 0 : CurrencyTotals.Of(currency),
            IsEstimated = !reader.IsDBNull(RunOrdinals.NonTokenEstimated) &&
                          DbHelpers.ToBoolean(reader.GetValue(RunOrdinals.NonTokenEstimated)),
            UnsummedItemCount = ToCount(reader, RunOrdinals.NonTokenUnsummed),
        };
    }

    /// <summary>Combines the descendants' reported non-token total with the record's own.</summary>
    /// <remarks>
    /// Same rationale as <see cref="ReadTreeCost"/>: the aggregate covers only
    /// <em>descendant</em> runs and the record's own share is added here. A tree in which
    /// nobody reported anything stays <see langword="null"/>.
    /// </remarks>
    private static RunNonTokenCost? ReadTreeNonTokenCost(DbDataReader reader, RunNonTokenCost? ownNonTokenCost)
    {
        var anyDescendantReported = !reader.IsDBNull(RunOrdinals.TreeNonTokenUnsummed);

        if (!anyDescendantReported && ownNonTokenCost is null)
        {
            return null;
        }

        var amount = DbHelpers.GetNullableDecimal(reader, RunOrdinals.TreeNonTokenCost);

        if (ownNonTokenCost?.Amount is { } ownAmount)
        {
            amount = (amount ?? 0m) + ownAmount;
        }

        var unsummed = (anyDescendantReported ? ToCount(reader, RunOrdinals.TreeNonTokenUnsummed) : 0)
            + (ownNonTokenCost?.UnsummedItemCount ?? 0);

        return CurrencyTotals.NonToken(
            amount,
            DbHelpers.GetNullableString(reader, RunOrdinals.TreeNonTokenCurrency) ?? ownNonTokenCost?.Currency,
            ToCurrencyCount(reader, RunOrdinals.TreeNonTokenCurrencies) + (ownNonTokenCost?.CurrencyCount ?? 0),
            ownNonTokenCost?.IsEstimated == true
                || (!reader.IsDBNull(RunOrdinals.TreeNonTokenEstimatedRows)
                    && ToCount(reader, RunOrdinals.TreeNonTokenEstimatedRows) > 0),
            unsummed);
    }

    /// <summary>Reads a currency count, which every dialect returns as a 64-bit integer.</summary>
    /// <remarks>
    /// <c>GetInt64</c>, not <see cref="ToCount"/>: the run list reads it for every row, and
    /// <c>GetValue</c> boxes (measured: +1.5 KB on the 50-row <c>QueryRuns</c> benchmark).
    /// </remarks>
    private static int ToCurrencyCount(DbDataReader reader, int ordinal)
        => (int)Math.Min(reader.GetInt64(ordinal), int.MaxValue);

    /// <summary>Reads an integer count whatever width the provider returned it in.</summary>
    private static int ToCount(DbDataReader reader, int ordinal)
        => (int)Math.Min(Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture), int.MaxValue);

    private static NonTokenUsageRecord ReadNonTokenUsage(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            RunId = reader.GetGuid(1),
            NodeName = DbHelpers.GetNullableString(reader, 2),
            Usage = new ToolCallUsage
            {
                Unit = reader.GetString(3),
                Quantity = reader.GetDecimal(4),
                Cost = DbHelpers.GetNullableDecimal(reader, 5),
                Currency = DbHelpers.GetNullableString(reader, 6),
                IsEstimated = DbHelpers.ToBoolean(reader.GetValue(7)),
                Provider = DbHelpers.GetNullableString(reader, 8),
                Model = DbHelpers.GetNullableString(reader, 9),
            },
            CreatedAt = DbHelpers.GetTimestamp(reader, 10),
        };

    private ToolInvocationRecord ReadToolInvocation(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            RunId = reader.GetGuid(1),
            ToolName = reader.GetString(2),
            ToolCallId = DbHelpers.GetNullableString(reader, 3),
            Source = DbHelpers.GetNullableString(reader, 4),
            Arguments = ProtectedValue.Read(_context, DbHelpers.GetNullableString(reader, 5)),
            Result = ProtectedValue.Read(_context, DbHelpers.GetNullableString(reader, 6)),
            Duration = reader.IsDBNull(7) ? null : TimeSpan.FromMilliseconds(reader.GetInt32(7)),
            Error = DbHelpers.GetNullableString(reader, 8),
            CreatedAt = DbHelpers.GetTimestamp(reader, 9),
            Usage = ReadToolCallUsage(reader),

            // Indexes 15-16. SQLite has no boolean type and
            // returns long (0/1) instead, the same reason
            // ReadToolCallUsage below reads `usage_estimated` through
            // DbHelpers.ToBoolean rather than reader.GetBoolean.
            AuthorizationDenied = DbHelpers.ToBoolean(reader.GetValue(15)),
            TimedOut = DbHelpers.ToBoolean(reader.GetValue(16)),

            // Index 17: set only for a call that outlived its timeout and then
            // settled anyway; NULL for every ordinary call.
            LateCompletedAt = reader.IsDBNull(17) ? null : DbHelpers.GetTimestamp(reader, 17),
        };

    /// <summary>
    /// Reads the non-token measurement columns (indexes 10-14, and 18-19).
    /// </summary>
    /// <remarks>
    /// If the unit is empty, the call reported no measurement at all and no
    /// object is constructed — returning an empty <see cref="ToolCallUsage"/>
    /// would mean "measured, but zero". The boolean value is read with
    /// <c>DbHelpers.ToBoolean</c>: SQLite has no boolean type and returns
    /// <c>long</c> (0/1) instead.
    /// </remarks>
    private static ToolCallUsage? ReadToolCallUsage(DbDataReader reader)
    {
        if (DbHelpers.GetNullableString(reader, 10) is not { Length: > 0 } unit)
        {
            return null;
        }

        return new ToolCallUsage
        {
            Unit = unit,
            Quantity = DbHelpers.GetNullableDecimal(reader, 11) ?? 0m,
            IsEstimated = !reader.IsDBNull(12) && DbHelpers.ToBoolean(reader.GetValue(12)),
            Cost = DbHelpers.GetNullableDecimal(reader, 13),
            Currency = DbHelpers.GetNullableString(reader, 14),

            // Indexes 18-19, appended: who did the work. NULL on every
            // measurement written before the columns existed.
            Provider = DbHelpers.GetNullableString(reader, 18),
            Model = DbHelpers.GetNullableString(reader, 19),
        };
    }

    private static ToolUsage ReadToolUsage(DbDataReader reader)
        => new()
        {
            ToolName = reader.GetString(0),
            TotalCalls = reader.GetInt64(1),
            FailedCalls = reader.GetInt64(2),
            AverageDurationMs = reader.IsDBNull(3) ? null : reader.GetDouble(3),
            LastCalledAt = reader.IsDBNull(4) ? null : DbHelpers.GetTimestamp(reader, 4),
        };

    private static TimeSeriesPoint ReadTimeSeriesPoint(DbDataReader reader)
    {
        // The series' currency count is the same on every row (CurrencyTotals).
        var currencies = ToCurrencyCount(reader, 7);

        return new TimeSeriesPoint
        {
            Bucket = DbHelpers.GetTimestamp(reader, 0),
            Runs = reader.GetInt64(1),
            FailedRuns = reader.GetInt64(2),
            InputTokens = reader.GetInt64(3),
            OutputTokens = reader.GetInt64(4),
            Cost = CurrencyTotals.IsMixed(currencies) ? null : DbHelpers.GetNullableDecimal(reader, 5),
            CurrencyCount = currencies,
            AverageDurationMs = reader.IsDBNull(6) ? null : reader.GetDouble(6),
        };
    }

    private static ExperimentVariantResult ReadExperimentVariantResult(DbDataReader reader)
    {
        // Amounts in two currencies are never added (CurrencyTotals).
        var currencies = ToCurrencyCount(reader, 13);
        var mixed = CurrencyTotals.IsMixed(currencies);

        return new ExperimentVariantResult
        {
            Variant = reader.GetString(0),
            Version = reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
            TotalRuns = reader.GetInt64(2),
            CompletedRuns = reader.GetInt64(3),
            FailedRuns = reader.GetInt64(4),
            CanceledRuns = reader.GetInt64(5),
            InputTokens = reader.GetInt64(6),
            OutputTokens = reader.GetInt64(7),
            TotalTokens = reader.GetInt64(8),
            AverageDurationMs = reader.IsDBNull(9) ? null : reader.GetDouble(9),
            TotalCost = mixed ? null : DbHelpers.GetNullableDecimal(reader, 10),
            Currency = mixed ? null : DbHelpers.GetNullableString(reader, 11),
            CurrencyCount = currencies,
            AverageScore = reader.IsDBNull(12) ? null : reader.GetDouble(12),
        };
    }

    /// <summary>
    /// Binds the label filter parameters.
    /// </summary>
    /// <remarks>
    /// A value with no key is DROPPED rather than applied: a value alone
    /// names no dimension, and every dialect's predicate is gated on the key
    /// being non-null, so leaving the value bound would look like an active
    /// filter that quietly does nothing. Same rationale as the parent/root
    /// contradiction in <see cref="RunQuery.ParentRunId"/>.
    /// </remarks>
    private void AddLabelFilter(DbCommand command, string? labelKey, string? labelValue)
    {
        var key = labelKey is { Length: > 0 } ? labelKey : null;

        Dialect.AddText(command, "label_key", key);
        Dialect.AddText(command, "label_value", key is null ? null : labelValue);
    }

    private void AddNullableText(DbCommand command, string name, string? value)
        => Dialect.AddText(command, name, value);

    private void AddNullableUuid(DbCommand command, string name, Guid? value)
        => Dialect.AddUuid(command, name, value);

    private void AddNullableInt64(DbCommand command, string name, long? value)
        => Dialect.AddInt64(command, name, value);

    private void AddNullableInt32(DbCommand command, string name, int? value)
        => Dialect.AddInt32(command, name, value);

    private void AddNullableDecimal(DbCommand command, string name, decimal? value)
        => Dialect.AddDecimal(command, name, value);
}
