using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Tracon;

// Reads runs and their event stream: single run, filtered and labelled run lists,
// and the last event sequence.
internal sealed partial class SqlRunStore
{
    /// <inheritdoc />
    public async ValueTask<RunRecord?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteStatementAsync(
            _sql.SelectRun,
            command =>
            {
                DbHelpers.Add(command, "id", runId);
                DbHelpers.AddTenant(command, _tenantContext.TenantId);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadRun, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<RunRecord>> QueryRunsAsync(
        RunQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (sql, bind) = PrepareRunList(query);

        return await _context.ExecuteStatementAsync(
            sql,
            bind,
            (command, token) => DbHelpers.ReadListAsync(command, ReadRun, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The statement and the parameters a run list sends, as <see cref="QueryRunsAsync"/> sends them.</summary>
    /// <param name="query">The query.</param>
    /// <returns>The finished statement text and the action that binds its parameters.</returns>
    /// <remarks>Separate from the call so a test can read the plan of the statement the store really sends.</remarks>
    internal (string Sql, Action<DbCommand> Bind) PrepareRunList(RunQuery query)
    {
        var statuses = DistinctStatuses(query.Statuses);
        var labels = query.Labels is { Count: > 0 } ? query.Labels : null;

        return (
            BuildSelectRuns(statuses, labels),
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId ?? _tenantContext.TenantId);
                AddNullableText(command, "agent_name", query.AgentName);

                for (var index = 0; index < statuses.Length; index++)
                {
                    Dialect.AddInt16(command, "status_" + index.ToString(CultureInfo.InvariantCulture), statuses[index]);
                }

                Dialect.AddInt16(command, "kind", (short?)query.Kind);
                AddNullableText(command, "session_id", query.SessionId);
                AddNullableText(command, "error_type", query.ErrorType);
                AddNullableText(command, "user_id", query.UserId);

                for (var index = 0; labels is not null && index < labels.Count; index++)
                {
                    Dialect.AddLabelFilter(command, index, labels[index].Key, labels[index].Values);
                }

                Dialect.AddTimestamp(command, "started_after", query.StartedAfter);
                AddNullableUuid(command, "parent_run_id", query.ParentRunId);
                AddNullableUuid(command, "root_run_id", query.RootRunId);
                AddNullableUuid(command, "continued_from_run_id", query.ContinuedFromRunId);
                DbHelpers.Add(command, "only_root_runs", query.OnlyRootRuns);
                DbHelpers.Add(command, "skip", Math.Max(query.Skip, 0));
                DbHelpers.Add(command, "take", Math.Max(query.Take, 0));
            }
        );
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<RunRecord>> ListLatestByLabelAsync(
        LatestRunQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (sql, bind) = PrepareLatestRuns(query);

        return await _context.ExecuteStatementAsync(
            sql,
            bind,
            (command, token) => DbHelpers.ReadListAsync(command, ReadRun, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The statement and the parameters a latest-run query sends, as <see cref="ListLatestByLabelAsync"/> sends them.</summary>
    /// <param name="query">The query.</param>
    /// <returns>The finished statement text and the action that binds its parameters.</returns>
    internal (string Sql, Action<DbCommand> Bind) PrepareLatestRuns(LatestRunQuery query)
    {
        var statuses = DistinctStatuses(query.LatestStatuses);
        var values = query.LabelValues is { Count: > 0 } ? query.LabelValues : null;

        return (
            BuildSelectLatestRuns(statuses, values?.Count ?? 0),
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId ?? _tenantContext.TenantId);
                AddNullableText(command, "agent_name", query.AgentName);
                Dialect.AddInt16(command, "kind", (short?)query.Kind);
                AddNullableText(command, "user_id", query.UserId);

                // The key that groups the runs, and the same key (with the values) that narrows them. The two read
                // different parameters on purpose: the condition may be written over an index operator, and the grouping
                // expression must stay a plain extraction.
                AddNullableText(command, "group_key", query.LabelKey);
                Dialect.AddLabelFilter(command, 0, query.LabelKey, values);

                for (var index = 0; index < statuses.Length; index++)
                {
                    Dialect.AddInt16(command, "status_" + index.ToString(CultureInfo.InvariantCulture), statuses[index]);
                }

                DbHelpers.Add(command, "only_root_runs", query.OnlyRootRuns);
                DbHelpers.Add(command, "skip", Math.Max(query.Skip, 0));
                DbHelpers.Add(command, "take", Math.Max(query.Take, 0));
            }
        );
    }

    /// <summary>The statuses of a filter as the numbers the column holds, each once; empty when the filter asks for none.</summary>
    private static short[] DistinctStatuses(IReadOnlyList<RunStatus>? statuses)
    {
        if (statuses is not { Count: > 0 })
        {
            return [];
        }

        var distinct = new List<short>(statuses.Count);

        foreach (var status in statuses)
        {
            var number = (short)status;

            if (!distinct.Contains(number))
            {
                distinct.Add(number);
            }
        }

        return [.. distinct];
    }

    /// <summary>The status condition: one <c>=</c> for a single status, <c>IN</c> over <c>@status_0</c>, <c>@status_1</c>, and so on for several.</summary>
    private static string StatusCondition(string column, int count)
    {
        if (count == 0)
        {
            return string.Empty;
        }

        if (count == 1)
        {
            return $"AND {column} = @status_0";
        }

        var names = new string[count];

        for (var index = 0; index < count; index++)
        {
            names[index] = "@status_" + index.ToString(CultureInfo.InvariantCulture);
        }

        return $"AND {column} IN ({string.Join(", ", names)})";
    }

    /// <summary>
    /// Writes the status and label conditions into the run list statement.
    /// </summary>
    /// <remarks>
    /// The two lists have no fixed size, so the statement is finished here rather than written once. The text depends only
    /// on how many statuses, filters and values there are; every key, value and status travels as a parameter. The common
    /// call with neither filter reuses one finished text.
    /// </remarks>
    private string BuildSelectRuns(short[] statuses, IReadOnlyList<RunLabelFilter>? labels)
    {
        if (statuses.Length == 0 && labels is null)
        {
            return _selectRunsWithoutFilters ??= WriteRunListFilters(string.Empty, string.Empty);
        }

        var conditions = new System.Text.StringBuilder();

        for (var index = 0; labels is not null && index < labels.Count; index++)
        {
            conditions
                .Append("AND ")
                .Append(Dialect.LabelFilterCondition("r.labels", index, labels[index].Values?.Count ?? 0))
                .Append('\n');
        }

        return WriteRunListFilters(StatusCondition("r.status", statuses.Length), conditions.ToString());
    }

    private string WriteRunListFilters(string statusCondition, string labelConditions)
        => _sql.SelectRuns
            .Replace(SqlQueriesBase.RunStatusFilterMarker, statusCondition, StringComparison.Ordinal)
            .Replace(SqlQueriesBase.RunLabelFiltersMarker, labelConditions, StringComparison.Ordinal);

    private string BuildSelectLatestRuns(short[] statuses, int valueCount)
        => _sql.SelectLatestRunsByLabel
            .Replace(SqlQueriesBase.LatestRunLabelFilterMarker, Dialect.LabelFilterCondition("r.labels", 0, valueCount), StringComparison.Ordinal)
            .Replace(SqlQueriesBase.LatestRunStatusFilterMarker, StatusCondition("latest.status", statuses.Length), StringComparison.Ordinal);

    /// <inheritdoc />
    public async IAsyncEnumerable<RunEvent> ReadEventsAsync(
        Guid runId,
        long fromSequence = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // autocommit-exempt: the rows go to the caller one at a time, so sending the read again after a victim would hand over the rows it had already yielded a second time
        var command = CreateCommand(_sql.SelectRunEvents);
        DbHelpers.Add(command, "run_id", runId);
        DbHelpers.Add(command, "from_sequence", fromSequence);
        DbHelpers.AddTenant(command, _tenantContext.TenantId);

        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    yield return ReadEvent(reader);
                }
            }
        }
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "The caller is the run's OWN event writer resuming a run it already holds, and it asks " +
        "only how far its own stream got. A tenant filter would answer 'no events' for a " +
        "legitimate takeover whose ambient tenant differs from the run's - the job queue and " +
        "workflows both do that - and the writer would restart at zero, causing the " +
        "very sequence collision this query exists to avoid. It reads one number, never content.")]
    public async ValueTask<long?> GetLastEventSequenceAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        var result = await _context.ExecuteStatementAsync(
            _sql.SelectLastRunEventSequence,
            command =>
            {
                DbHelpers.Add(command, "run_id", runId);
            },
            DbHelpers.ExecuteScalarAsync,
            cancellationToken).ConfigureAwait(false);

        return result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }
}
