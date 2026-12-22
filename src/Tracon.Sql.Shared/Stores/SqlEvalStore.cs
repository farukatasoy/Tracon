using System.Data.Common;
using System.Text.Json;

namespace Tracon;

/// <summary>Tenant-isolated store for eval suites, cases, and runs in the SQL database.</summary>
internal sealed class SqlEvalStore : IEvalStore
{
    private readonly SqlStoreContext _context;
    private readonly SqlQueriesBase _sql;

    /// <summary>Creates a new eval store.</summary>
    /// <param name="context">The store context.</param>
    public SqlEvalStore(SqlStoreContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        _context = context;
        _sql = context.Sql;
    }

    /// <summary>The gateway for provider-specific behavior.</summary>
    private SqlDialect Dialect => _context.Dialect;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<EvalSuite>> ListSuitesAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenantId);

        return await _context.ExecuteStatementAsync(
            _sql.SelectEvalSuites,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadSuite, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<EvalSuite?> GetSuiteAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenantId);
        ArgumentNullException.ThrowIfNull(name);

        return await _context.ExecuteStatementAsync(
            _sql.SelectEvalSuite,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "name", name);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadSuite, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<EvalSuite> SaveSuiteAsync(EvalSuite suite, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(suite);

        var now = DateTimeOffset.UtcNow;

        return await _context.ExecuteUpsertAsync(
            _sql.UpsertEvalSuite,
            command =>
            {
                DbHelpers.Add(command, "id", suite.Id == Guid.Empty ? TraconId.NewId(now) : suite.Id);
                DbHelpers.AddTenant(command, suite.TenantId);
                DbHelpers.Add(command, "name", suite.Name);
                AddNullableText(command, "description", suite.Description);
                DbHelpers.Add(command, "agent_name", suite.AgentName);
                Dialect.AddJsonb(command, "checks", RawJson(suite.Checks));
                Dialect.AddTimestamp(command, "now", now);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadSuite, token),
            cancellationToken).ConfigureAwait(false)
            ?? throw new TraconException($"Failed to save eval suite '{suite.Name}'.");
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteSuiteAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenantId);
        ArgumentNullException.ThrowIfNull(name);

        return await _context.ExecuteStatementAsync(
            _sql.DeleteEvalSuite,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "name", name);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "Cases live UNDER a suite; the suite id comes from a query already filtered by tenant (ListSuitesAsync/GetSuiteAsync) and carries no tenant intent of its own.")]
    public async ValueTask<IReadOnlyList<EvalCase>> ListCasesAsync(
        Guid suiteId,
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteStatementAsync(
            _sql.SelectEvalCases,
            command =>
            {
                DbHelpers.Add(command, "suite_id", suiteId);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadCase, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "Same rationale as ListCasesAsync: the suite id comes from a query already filtered by tenant.")]
    public async ValueTask<IReadOnlyList<EvalCase>> ReplaceCasesAsync(
        Guid suiteId,
        IReadOnlyList<EvalCase> cases,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cases);

        return await _context.ExecuteInTransactionAsync<IReadOnlyList<EvalCase>>(
            async (connection, transaction) =>
            {
                var delete = _context.CreateCommand(_sql.DeleteEvalCases, connection, transaction);
                DbHelpers.Add(delete, "suite_id", suiteId);
                await DbHelpers.ExecuteAsync(delete, cancellationToken).ConfigureAwait(false);

                var assigned = new List<EvalCase>(cases.Count);

                for (var seq = 0; seq < cases.Count; seq++)
                {
                    var candidate = cases[seq] with
                    {
                        Id = cases[seq].Id == Guid.Empty ? TraconId.NewId() : cases[seq].Id,
                        SuiteId = suiteId,
                        Seq = seq,
                    };

                    var insert = _context.CreateCommand(_sql.InsertEvalCase, connection, transaction);
                    DbHelpers.Add(insert, "id", candidate.Id);
                    DbHelpers.Add(insert, "suite_id", candidate.SuiteId);
                    DbHelpers.Add(insert, "seq", candidate.Seq);
                    DbHelpers.Add(insert, "query", candidate.Query);
                    AddNullableText(insert, "expected_output", candidate.ExpectedOutput);

                    // expected_tools, the comma separated names of before
                    // expected_tool_calls, is read for old rows and never written.
                    Dialect.AddJsonb(insert, "expected_tool_calls", ExpectedToolCallsCodec.Serialize(candidate.ExpectedToolCalls));
                    AddNullableText(insert, "context", candidate.Context);

                    // A replace rewrites the row, so whatever the caller hands
                    // back has to be written back: a case that was promoted
                    // from a run keeps its origin, and with it the
                    // eval_cases_source_run_uq guard against promoting that run
                    // a second time.
                    AddNullableUuid(insert, "source_run_id", candidate.SourceRunId);
                    Dialect.AddInt16(insert, "source_kind", candidate.SourceKind is { } kind ? (short)kind : null);
                    Dialect.AddTimestamp(insert, "promoted_at", candidate.PromotedAt);
                    Dialect.AddJsonb(insert, "parameters", JsonStringMapCodec.Serialize(candidate.Parameters));
                    Dialect.AddJsonb(insert, "follow_up_turns", EvalTurnsCodec.SerializeTurns(candidate.FollowUpTurns));
                    await DbHelpers.ExecuteAsync(insert, cancellationToken).ConfigureAwait(false);

                    assigned.Add(candidate);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

                return assigned;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>seq</c> is computed atomically in the store with a
    /// <c>MAX(seq) + 1</c> subquery; two concurrent promotions can compute the
    /// same value. In that case the <c>eval_cases_suite_seq_uq</c> violation is
    /// caught by <see cref="SqlDialect.IsUniqueViolation"/> and RETRIED. A
    /// second attempt to add the same <c>SourceRunId</c> also trips a
    /// uniqueness violation (<c>eval_cases_source_run_uq</c>) but is
    /// interpreted differently: the existing case is read back via
    /// <c>SelectEvalCaseBySourceRun</c> and returned with <c>Created: false</c>
    /// </remarks>
    [TenantAgnostic(
        "Same rationale as ReplaceCasesAsync: the suite id comes from a query already filtered by tenant.")]
    public async ValueTask<EvalCaseAddResult> AddCaseAsync(
        Guid suiteId,
        EvalCaseDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        const int maxAttempts = 10;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (attempt > 0)
            {
                // Concurrent promotions can read the same MAX(seq) and compute
                // the same value; retrying without jitter would collide the
                // losers again at the same instant (thundering herd).
                // Random delay spreads the losers out in time and speeds up
                // convergence.
                var jitterMs = Random.Shared.Next(1, (attempt * 5) + 1);
                await Task.Delay(jitterMs, cancellationToken).ConfigureAwait(false);
            }

            var now = DateTimeOffset.UtcNow;

            try
            {
                var inserted = await _context.ExecuteStatementAsync(
                _sql.InsertEvalCaseWithComputedSeq,
                command =>
                {
                    DbHelpers.Add(command, "id", TraconId.NewId(now));
                    DbHelpers.Add(command, "suite_id", suiteId);
                    DbHelpers.Add(command, "query", draft.Query);
                    AddNullableText(command, "expected_output", draft.ExpectedOutput);
                    Dialect.AddJsonb(command, "expected_tool_calls", ExpectedToolCallsCodec.Serialize(draft.ExpectedToolCalls));
                    AddNullableText(command, "context", draft.Context);
                    AddNullableUuid(command, "source_run_id", draft.SourceRunId);
                    Dialect.AddInt16(command, "source_kind", draft.SourceKind is { } kind ? (short)kind : null);
                    Dialect.AddTimestamp(command, "promoted_at", now);
                    // A promoted case carries the values its source run recorded in
                    // run_inputs.parameters; dropping them here left a promoted
                    // case of a parameterized agent failing on a missing value, or
                    // running on a default production never used.
                    Dialect.AddJsonb(command, "parameters", JsonStringMapCodec.Serialize(draft.Parameters));
                    Dialect.AddJsonb(command, "follow_up_turns", EvalTurnsCodec.SerializeTurns(draft.FollowUpTurns));
                },
                (command, token) => DbHelpers.ReadSingleAsync(command, ReadCase, token),
                cancellationToken).ConfigureAwait(false)
                    ?? throw new TraconException("Failed to add eval case.");

                return new EvalCaseAddResult { Case = inserted, Created = true };
            }
            catch (DbException ex) when (Dialect.IsUniqueViolation(ex))
            {
                if (draft.SourceRunId is { } sourceRunId)
                {
                    var existing = await GetCaseBySourceRunAsync(suiteId, sourceRunId, cancellationToken).ConfigureAwait(false);

                    if (existing is not null)
                    {
                        return new EvalCaseAddResult { Case = existing, Created = false };
                    }
                }

                // If the violation is not from source_run_id, it is a seq
                // conflict: the next attempt re-reads MAX(seq) and produces a
                // fresh value.
            }
        }

        throw new TraconException(
            $"Failed to add eval case: could not assign a sequence number in {maxAttempts} attempts (too much concurrent promotion).");
    }

    private async ValueTask<EvalCase?> GetCaseBySourceRunAsync(
        Guid suiteId, Guid sourceRunId, CancellationToken cancellationToken)
    {
        return await _context.ExecuteStatementAsync(
            _sql.SelectEvalCaseBySourceRun,
            command =>
            {
                DbHelpers.Add(command, "suite_id", suiteId);
                DbHelpers.Add(command, "source_run_id", sourceRunId);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadCase, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<EvalRun> CreateRunAsync(EvalRun run, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);

        return await _context.ExecuteStatementAsync(
            _sql.InsertEvalRun,
            command =>
            {
                DbHelpers.Add(command, "id", run.Id == Guid.Empty ? TraconId.NewId() : run.Id);
                DbHelpers.AddTenant(command, run.TenantId);
                DbHelpers.Add(command, "suite_id", run.SuiteId);
                AddNullableUuid(command, "job_id", run.JobId);
                DbHelpers.Add(command, "total", run.Total);
                Dialect.AddTimestamp(command, "started_at", run.StartedAt);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadRun, token),
            cancellationToken).ConfigureAwait(false)
            ?? throw new TraconException("Failed to create eval run record.");
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "The run id is generated by the code that OPENS the run (uuid v7); the call carries no separate tenant intent. The tenant boundary is enforced on run reads.")]
    public async ValueTask MarkRunRunningAsync(
        Guid evalRunId,
        int? agentVersion,
        string? modelId,
        CancellationToken cancellationToken = default)
    {
        await _context.ExecuteStatementAsync(
            _sql.MarkEvalRunRunning,
            command =>
            {
                DbHelpers.Add(command, "id", evalRunId);
                Dialect.AddInt32(command, "agent_version", agentVersion);
                AddNullableText(command, "model_id", modelId);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "Same rationale as MarkRunRunningAsync: the tenant is inherited from the run.")]
    public async ValueTask<bool> CompleteRunAsync(EvalRunCompletion completion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completion);

        var affected = await _context.ExecuteStatementAsync(
            _sql.CompleteEvalRun,
            command =>
            {
                DbHelpers.Add(command, "id", completion.EvalRunId);
                DbHelpers.Add(command, "status", (short)completion.Status);
                Dialect.AddTimestamp(command, "completed_at", completion.CompletedAt);
                DbHelpers.Add(command, "total", completion.Total);
                DbHelpers.Add(command, "passed", completion.Passed);
                DbHelpers.Add(command, "failed", completion.Failed);
                Dialect.AddInt64(command, "input_tokens", completion.InputTokens);
                Dialect.AddInt64(command, "output_tokens", completion.OutputTokens);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);

        return affected > 0;
    }

    /// <inheritdoc />
    public async ValueTask<EvalRun?> GetRunAsync(
        string tenantId,
        Guid evalRunId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        return await _context.ExecuteStatementAsync(
            _sql.SelectEvalRun,
            command =>
            {
                DbHelpers.Add(command, "id", evalRunId);
                DbHelpers.AddTenant(command, tenantId);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadRun, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<EvalRun?> GetRunByJobIdAsync(
        string tenantId,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        return await _context.ExecuteStatementAsync(
            _sql.SelectEvalRunByJobId,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "job_id", jobId);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadRun, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<EvalRun>> QueryRunsAsync(
        EvalRunQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        return await _context.ExecuteStatementAsync(
            _sql.SelectEvalRuns,
            command =>
            {
                // Not nullable any more: EvalRunQuery.TenantId is required, so the
                // "null means every tenant" branch of SelectEvalRuns is unreachable
                // from this store. The SQL keeps the guard for older callers.
                DbHelpers.AddTenant(command, query.TenantId);
                AddNullableUuid(command, "suite_id", query.SuiteId);
                DbHelpers.Add(command, "skip", Math.Max(query.Skip, 0));
                DbHelpers.Add(command, "take", Math.Max(query.Take, 0));
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadRun, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "The result is written UNDER the run and inherits its tenant from the run; the read side (ListCaseResultsAsync) is bounded by tenant.")]
    public async ValueTask RecordCaseResultAsync(EvalCaseResult result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        await _context.ExecuteStatementAsync(
            _sql.InsertEvalCaseResult,
            command =>
            {
                DbHelpers.Add(command, "id", result.Id == Guid.Empty ? TraconId.NewId() : result.Id);
                DbHelpers.Add(command, "eval_run_id", result.EvalRunId);
                DbHelpers.Add(command, "case_id", result.CaseId);
                AddNullableUuid(command, "run_id", result.RunId);
                DbHelpers.Add(command, "passed", result.Passed);
                AddNullableText(command, "output", result.Output);
                Dialect.AddJsonb(command, "scores", RawJson(result.Scores));
                AddNullableText(command, "failure_reason", result.FailureReason);
                Dialect.AddJsonb(command, "turn_results", EvalTurnsCodec.SerializeResults(result.TurnResults));
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<EvalCaseResult>> ListCaseResultsAsync(
        string tenantId,
        Guid evalRunId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        return await _context.ExecuteStatementAsync(
            _sql.SelectEvalCaseResults,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "eval_run_id", evalRunId);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadCaseResult, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<EvalRunDiff?> DiffRunsAsync(
        EvalRunDiffQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var baseline = await GetRunAsync(query.TenantId, query.BaselineRunId, cancellationToken).ConfigureAwait(false);
        var candidate = await GetRunAsync(query.TenantId, query.CandidateRunId, cancellationToken).ConfigureAwait(false);

        if (baseline is null || candidate is null)
        {
            return null;
        }

        var baselineResults = await ListCaseResultsAsync(query.TenantId, baseline.Id, cancellationToken).ConfigureAwait(false);
        var candidateResults = await ListCaseResultsAsync(query.TenantId, candidate.Id, cancellationToken).ConfigureAwait(false);

        return EvalRunDiffBuilder.Build(baseline, candidate, baselineResults, candidateResults, query.Skip, query.Take);
    }

    private static EvalSuite ReadSuite(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            TenantId = reader.GetString(1),
            Name = reader.GetString(2),
            Description = DbHelpers.GetNullableString(reader, 3),
            AgentName = reader.GetString(4),
            Checks = ReadJsonb(reader, 5),
            CreatedAt = DbHelpers.GetTimestamp(reader, 6),
            UpdatedAt = DbHelpers.GetTimestamp(reader, 7),
        };

    private static EvalCase ReadCase(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            SuiteId = reader.GetGuid(1),
            Seq = reader.GetInt32(2),
            Query = reader.GetString(3),
            ExpectedOutput = DbHelpers.GetNullableString(reader, 4),
            ExpectedToolCalls = ExpectedToolCallsCodec.Deserialize(
                DbHelpers.GetNullableString(reader, 11),
                DbHelpers.GetNullableString(reader, 5)),
            Context = DbHelpers.GetNullableString(reader, 6),
            SourceRunId = reader.IsDBNull(7) ? null : reader.GetGuid(7),
            SourceKind = reader.IsDBNull(8) ? null : (EvalCaseSource)reader.GetInt16(8),
            PromotedAt = DbHelpers.GetNullableTimestamp(reader, 9),
            Parameters = JsonStringMapCodec.Deserialize(DbHelpers.GetNullableString(reader, 10)),
            FollowUpTurns = EvalTurnsCodec.DeserializeTurns(DbHelpers.GetNullableString(reader, 12)),
        };

    private static EvalRun ReadRun(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            TenantId = reader.GetString(1),
            SuiteId = reader.GetGuid(2),
            JobId = reader.IsDBNull(3) ? null : reader.GetGuid(3),
            AgentVersion = reader.IsDBNull(4) ? null : reader.GetInt32(4),
            ModelId = DbHelpers.GetNullableString(reader, 5),
            Status = (EvalRunStatus)reader.GetInt16(6),
            Total = reader.GetInt32(7),
            Passed = reader.GetInt32(8),
            Failed = reader.GetInt32(9),
            InputTokens = reader.IsDBNull(10) ? null : reader.GetInt64(10),
            OutputTokens = reader.IsDBNull(11) ? null : reader.GetInt64(11),
            StartedAt = DbHelpers.GetTimestamp(reader, 12),
            CompletedAt = DbHelpers.GetNullableTimestamp(reader, 13),
        };

    private static EvalCaseResult ReadCaseResult(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            EvalRunId = reader.GetGuid(1),
            CaseId = reader.GetGuid(2),
            RunId = reader.IsDBNull(3) ? null : reader.GetGuid(3),
            Passed = reader.GetBoolean(4),
            Output = DbHelpers.GetNullableString(reader, 5),
            Scores = ReadJsonb(reader, 6),
            FailureReason = DbHelpers.GetNullableString(reader, 7),
            TurnResults = EvalTurnsCodec.DeserializeResults(DbHelpers.GetNullableString(reader, 8)),
        };

    /// <summary>
    /// Reads a jsonb column as a <see cref="JsonElement"/>.
    /// </summary>
    /// <remarks>
    /// Disposing a <see cref="JsonDocument"/> returns its buffer, invalidating
    /// any <see cref="JsonElement"/> taken from it; <c>Clone()</c> copies the
    /// buffer and makes the value independent of the caller's lifetime.
    /// </remarks>
    private static JsonElement ReadJsonb(DbDataReader reader, int ordinal)
    {
        using var document = JsonDocument.Parse(reader.GetString(ordinal));
        return document.RootElement.Clone();
    }

    /// <remarks>
    /// An unset value is written as the empty JSON ARRAY, not as the literal
    /// <c>null</c>: every column this helper feeds carries SQL Server's
    /// <c>CHECK (ISJSON(...) = 1)</c>, and <c>ISJSON(N'null')</c> is <c>0</c>.
    /// The records normalize on the way in (<c>FreeFormJson</c>), so this is
    /// the second line of the same rule, not the first.
    /// </remarks>
    private static string RawJson(JsonElement payload)
        => payload.ValueKind == JsonValueKind.Undefined ? "[]" : payload.GetRawText();

    private void AddNullableText(DbCommand command, string name, string? value)
        => Dialect.AddText(command, name, value);

    private void AddNullableUuid(DbCommand command, string name, Guid? value)
        => Dialect.AddUuid(command, name, value);
}
