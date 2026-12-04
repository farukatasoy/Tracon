namespace Tracon;

// Aggregate reads: run statistics, time series, tool usage and experiment results.
internal sealed partial class SqlRunStore
{
    /// <inheritdoc />
    public async ValueTask<RunStatistics> GetStatisticsAsync(
        RunStatisticsQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        return await _context.ExecuteStatementAsync(
            _sql.SelectRunStatistics,
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId ?? _tenantContext.TenantId);
                AddNullableText(command, "agent_name", query.AgentName);
                AddNullableText(command, "user_id", query.UserId);
                AddLabelFilter(command, query.LabelKey, query.LabelValue);
                Dialect.AddTimestamp(command, "started_after", query.StartedAfter);
                DbHelpers.Add(command, "max_agents", Math.Max(query.MaxAgents, 0));
                DbHelpers.Add(command, "status_running", (short)RunStatus.Running);
                DbHelpers.Add(command, "status_completed", (short)RunStatus.Completed);
                DbHelpers.Add(command, "status_failed", (short)RunStatus.Failed);
                DbHelpers.Add(command, "status_canceled", (short)RunStatus.Canceled);
                DbHelpers.Add(command, "status_awaiting", (short)RunStatus.AwaitingInput);
                DbHelpers.Add(command, "kind_eval", (short)RunKind.Eval);
                DbHelpers.Add(command, "pricing_source_unknown", (short)PricingSource.Unknown);
                DbHelpers.Add(command, "kind_binary", (short)RunScoreKind.Binary);
                DbHelpers.Add(command, "top_clusters", (long)TopErrorClusterCount);
            },
            async (command, _) =>
            {
                await using (command.ConfigureAwait(false))
                {
                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                    await using (reader.ConfigureAwait(false))
                    {
                        // First result set: the overall summary. The aggregation query
                        // always returns exactly one row.
                        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            return EmptyStatistics;
                        }

                        var total = reader.GetInt64(0);
                        var completed = reader.GetInt64(1);
                        var failed = reader.GetInt64(2);
                        var canceled = reader.GetInt64(3);
                        var running = reader.GetInt64(4);
                        var awaitingInput = reader.GetInt64(5);
                        var inputTokens = reader.GetInt64(6);
                        var outputTokens = reader.GetInt64(7);
                        var totalTokens = reader.GetInt64(8);
                        var totalCost = DbHelpers.GetNullableDecimal(reader, 9);
                        var currency = DbHelpers.GetNullableString(reader, 10);
                        var runsWithUnknownPricing = reader.GetInt64(11);
                        var scoredRuns = reader.GetInt64(12);
                        var positiveRate = reader.IsDBNull(13) ? (double?)null : reader.GetDouble(13);

                        // 🚨 14-17: appended in so the fixed positions above do
                        // not move. Counted INSIDE inputTokens/outputTokens, reported
                        // beside them.
                        var cachedInputTokens = reader.GetInt64(14);
                        var reasoningTokens = reader.GetInt64(15);
                        var audioInputTokens = reader.GetInt64(16);
                        var audioOutputTokens = reader.GetInt64(17);

                        // 18: amounts in two currencies are never added, and a breakdown
                        // carries no currency of its own, so a mixed window leaves every cost out.
                        var currencies = ToCurrencyCount(reader, 18);
                        var mixed = CurrencyTotals.IsMixed(currencies);

                        // 19-20: the cache writes, counted INSIDE inputTokens like the cache reads.
                        var cacheWriteInputTokens = reader.GetInt64(19);
                        var cacheWriteLongInputTokens = reader.GetInt64(20);

                        // Second result set: the breakdown by agent.
                        var byAgent = new List<RunAgentStatistics>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                byAgent.Add(new RunAgentStatistics
                                {
                                    AgentName = reader.GetString(0),
                                    TotalRuns = reader.GetInt64(1),
                                    FailedRuns = reader.GetInt64(2),
                                    TotalTokens = reader.GetInt64(3),
                                });
                            }
                        }

                        // Third result set: the breakdown by model. Runs with a NULL
                        // model_id are excluded from the query but are still counted
                        // in the totals.
                        var byModel = new List<RunModelStatistics>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                byModel.Add(new RunModelStatistics
                                {
                                    ModelId = reader.GetString(0),
                                    TotalRuns = reader.GetInt64(1),
                                    InputTokens = reader.GetInt64(2),
                                    OutputTokens = reader.GetInt64(3),
                                    TotalTokens = reader.GetInt64(4),
                                    TotalCost = mixed ? null : DbHelpers.GetNullableDecimal(reader, 5),
                                });
                            }
                        }

                        // Fourth result set: the breakdown by version. Runs with a
                        // NULL agent_version are excluded from the query but are still
                        // counted in the totals.
                        var byVersion = new List<RunVersionStatistics>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                byVersion.Add(new RunVersionStatistics
                                {
                                    AgentName = reader.GetString(0),
                                    Version = reader.GetInt32(1),
                                    TotalRuns = reader.GetInt64(2),
                                    FailedRuns = reader.GetInt64(3),
                                    TotalTokens = reader.GetInt64(4),
                                });
                            }
                        }

                        // Fifth result set: the breakdown by error class.
                        var errorTotals = new List<(RunErrorClass Class, long TotalRuns)>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                errorTotals.Add(((RunErrorClass)reader.GetInt16(0), reader.GetInt64(1)));
                            }
                        }

                        // Sixth result set: the top three fingerprints per class,
                        // returned SORTED by class (the SQL text guarantees this).
                        var clustersByClass = new Dictionary<RunErrorClass, List<RunErrorCluster>>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                var errorClass = (RunErrorClass)reader.GetInt16(0);

                                if (!clustersByClass.TryGetValue(errorClass, out var clusters))
                                {
                                    clusters = [];
                                    clustersByClass[errorClass] = clusters;
                                }

                                clusters.Add(new RunErrorCluster
                                {
                                    Fingerprint = reader.GetString(1),
                                    Count = reader.GetInt64(2),
                                    SampleMessage = reader.GetString(3),
                                    SampleRunId = reader.GetGuid(4),
                                    LastSeenAt = DbHelpers.GetTimestamp(reader, 5),
                                });
                            }
                        }

                        // Seventh result set: the breakdown by user. Runs
                        // that carry no user are excluded by the query but are still
                        // counted in the totals.
                        var byUser = new List<RunUserStatistics>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                byUser.Add(new RunUserStatistics
                                {
                                    UserId = reader.GetString(0),
                                    TotalRuns = reader.GetInt64(1),
                                    FailedRuns = reader.GetInt64(2),
                                    TotalTokens = reader.GetInt64(3),
                                    TotalCost = mixed ? null : DbHelpers.GetNullableDecimal(reader, 4),
                                });
                            }
                        }

                        // Eighth result set: the breakdown by label. 🚨 One row per
                        // distinct key/value pair, so these rows do NOT sum to
                        // TotalRuns -- a run carrying three labels appears three times.
                        var byLabel = new List<RunLabelStatistics>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                byLabel.Add(new RunLabelStatistics
                                {
                                    Key = reader.GetString(0),
                                    Value = reader.GetString(1),
                                    TotalRuns = reader.GetInt64(2),
                                    FailedRuns = reader.GetInt64(3),
                                    TotalTokens = reader.GetInt64(4),
                                    TotalCost = mixed ? null : DbHelpers.GetNullableDecimal(reader, 5),
                                });
                            }
                        }

                        var byErrorClass = errorTotals
                            .Select(pair => new RunErrorStatistics
                            {
                                Class = pair.Class,
                                TotalRuns = pair.TotalRuns,
                                TopClusters = clustersByClass.TryGetValue(pair.Class, out var clusters)
                                    ? clusters
                                    : [],
                            })
                            .ToList();

                        return new RunStatistics
                        {
                            TotalRuns = total,
                            CompletedRuns = completed,
                            FailedRuns = failed,
                            CanceledRuns = canceled,
                            RunningRuns = running,
                            AwaitingInputRuns = awaitingInput,
                            InputTokens = inputTokens,
                            OutputTokens = outputTokens,
                            TotalTokens = totalTokens,
                            CachedInputTokens = cachedInputTokens,
                            CacheWriteInputTokens = cacheWriteInputTokens,
                            CacheWriteLongInputTokens = cacheWriteLongInputTokens,
                            ReasoningTokens = reasoningTokens,
                            AudioInputTokens = audioInputTokens,
                            AudioOutputTokens = audioOutputTokens,
                            TotalCost = mixed ? null : totalCost,
                            Currency = mixed ? null : currency,
                            CurrencyCount = currencies,
                            RunsWithUnknownPricing = runsWithUnknownPricing,
                            ScoredRuns = scoredRuns,
                            PositiveRate = positiveRate,
                            ByAgent = byAgent,
                            ByModel = byModel,
                            ByVersion = byVersion,
                            ByUser = byUser,
                            ByLabel = byLabel,
                            ByErrorClass = byErrorClass,
                        };
                    }
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<TimeSeriesPoint>> GetTimeSeriesAsync(
        RunTimeSeriesQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        RunTimeSeriesBucketing.Validate(query.From, query.To, query.Bucket);

        return await _context.ExecuteStatementAsync(
            _sql.SelectRunTimeSeries,
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId ?? _tenantContext.TenantId);
                Dialect.AddTimestamp(command, "from_ts", query.From);
                Dialect.AddTimestamp(command, "to_ts", query.To);
                DbHelpers.Add(command, "bucket_unit", query.Bucket == TimeSeriesBucket.Hour ? "hour" : "day");
                Dialect.AddInterval(command, "bucket_step", RunTimeSeriesBucketing.StepFor(query.Bucket));
                DbHelpers.Add(command, "status_failed", (short)RunStatus.Failed);
                AddNullableText(command, "agent_name", query.AgentName);
                AddNullableText(command, "model_id", query.ModelId);
                Dialect.AddInt16(command, "kind", (short?)query.Kind);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadTimeSeriesPoint, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ToolUsage>> GetToolUsageAsync(
        ToolUsageQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        return await _context.ExecuteStatementAsync(
            _sql.SelectToolUsage,
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId ?? _tenantContext.TenantId);
                Dialect.AddTimestamp(command, "started_after", query.StartedAfter);
                DbHelpers.Add(command, "max_tools", Math.Max(query.MaxTools, 0));
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadToolUsage, token),
            cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ExperimentVariantResult>> GetExperimentResultsAsync(
        ExperimentResultsQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        return await _context.ExecuteStatementAsync(
            _sql.SelectExperimentResults,
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId ?? _tenantContext.TenantId);
                DbHelpers.Add(command, "experiment_id", query.ExperimentId);
                DbHelpers.Add(command, "status_completed", (short)RunStatus.Completed);
                DbHelpers.Add(command, "status_failed", (short)RunStatus.Failed);
                DbHelpers.Add(command, "status_canceled", (short)RunStatus.Canceled);
                DbHelpers.Add(command, "score_kind_numeric", (short)RunScoreKind.Numeric);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadExperimentVariantResult, token),
            cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The neutral result for the summary query when it returns no row.</summary>
    private static RunStatistics EmptyStatistics { get; } = new()
    {
        TotalRuns = 0,
        CompletedRuns = 0,
        FailedRuns = 0,
        CanceledRuns = 0,
        RunningRuns = 0,
    };
}
