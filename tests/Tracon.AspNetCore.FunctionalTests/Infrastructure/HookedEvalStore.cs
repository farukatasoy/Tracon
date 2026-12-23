namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// An eval store that runs <paramref name="beforeCreateRun"/> before each eval run row is written and passes every
/// call to <paramref name="inner"/>. The hook can hold the write back or throw in its place.
/// </summary>
/// <param name="inner">The store every call goes to.</param>
/// <param name="beforeCreateRun">Runs before <see cref="CreateRunAsync"/> writes the row.</param>
/// <param name="beforeCompleteRun">Runs before <see cref="CompleteRunAsync"/> closes the row; <see langword="null"/> runs nothing.</param>
/// <param name="beforeRecordResult">Runs before <see cref="RecordCaseResultAsync"/> writes a result; <see langword="null"/> runs nothing.</param>
/// <param name="beforeGetRunByJobId">
/// Runs before <see cref="GetRunByJobIdAsync"/> reads, the eval job's first read of its run; <see langword="null"/> runs nothing.
/// </param>
internal sealed class HookedEvalStore(
    IEvalStore inner,
    Func<EvalRun, CancellationToken, Task> beforeCreateRun,
    Func<EvalRunCompletion, Task>? beforeCompleteRun = null,
    Action<EvalCaseResult>? beforeRecordResult = null,
    Func<Task>? beforeGetRunByJobId = null) : IEvalStore
{
    public async ValueTask<EvalRun> CreateRunAsync(EvalRun run, CancellationToken cancellationToken = default)
    {
        await beforeCreateRun(run, cancellationToken);

        return await inner.CreateRunAsync(run, cancellationToken);
    }

    public ValueTask<IReadOnlyList<EvalSuite>> ListSuitesAsync(string tenantId, CancellationToken cancellationToken = default)
        => inner.ListSuitesAsync(tenantId, cancellationToken);

    public ValueTask<EvalSuite?> GetSuiteAsync(string tenantId, string name, CancellationToken cancellationToken = default)
        => inner.GetSuiteAsync(tenantId, name, cancellationToken);

    public ValueTask<EvalSuite> SaveSuiteAsync(EvalSuite suite, CancellationToken cancellationToken = default)
        => inner.SaveSuiteAsync(suite, cancellationToken);

    public ValueTask<bool> DeleteSuiteAsync(string tenantId, string name, CancellationToken cancellationToken = default)
        => inner.DeleteSuiteAsync(tenantId, name, cancellationToken);

    public ValueTask<IReadOnlyList<EvalCase>> ListCasesAsync(Guid suiteId, CancellationToken cancellationToken = default)
        => inner.ListCasesAsync(suiteId, cancellationToken);

    public ValueTask<IReadOnlyList<EvalCase>> ReplaceCasesAsync(Guid suiteId, IReadOnlyList<EvalCase> cases, CancellationToken cancellationToken = default)
        => inner.ReplaceCasesAsync(suiteId, cases, cancellationToken);

    public ValueTask<EvalCaseAddResult> AddCaseAsync(Guid suiteId, EvalCaseDraft draft, CancellationToken cancellationToken = default)
        => inner.AddCaseAsync(suiteId, draft, cancellationToken);

    public ValueTask MarkRunRunningAsync(Guid evalRunId, int? agentVersion, string? modelId, CancellationToken cancellationToken = default)
        => inner.MarkRunRunningAsync(evalRunId, agentVersion, modelId, cancellationToken);

    public async ValueTask<bool> CompleteRunAsync(EvalRunCompletion completion, CancellationToken cancellationToken = default)
    {
        if (beforeCompleteRun is not null)
        {
            await beforeCompleteRun(completion);
        }

        return await inner.CompleteRunAsync(completion, cancellationToken);
    }

    public ValueTask<EvalRun?> GetRunAsync(string tenantId, Guid evalRunId, CancellationToken cancellationToken = default)
        => inner.GetRunAsync(tenantId, evalRunId, cancellationToken);

    public async ValueTask<EvalRun?> GetRunByJobIdAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
    {
        if (beforeGetRunByJobId is not null)
        {
            await beforeGetRunByJobId();
        }

        return await inner.GetRunByJobIdAsync(tenantId, jobId, cancellationToken);
    }

    public ValueTask<IReadOnlyList<EvalRun>> QueryRunsAsync(EvalRunQuery query, CancellationToken cancellationToken = default)
        => inner.QueryRunsAsync(query, cancellationToken);

    public ValueTask RecordCaseResultAsync(EvalCaseResult result, CancellationToken cancellationToken = default)
    {
        beforeRecordResult?.Invoke(result);

        return inner.RecordCaseResultAsync(result, cancellationToken);
    }

    public ValueTask<IReadOnlyList<EvalCaseResult>> ListCaseResultsAsync(string tenantId, Guid evalRunId, CancellationToken cancellationToken = default)
        => inner.ListCaseResultsAsync(tenantId, evalRunId, cancellationToken);

    public ValueTask<EvalRunDiff?> DiffRunsAsync(EvalRunDiffQuery query, CancellationToken cancellationToken = default)
        => inner.DiffRunsAsync(query, cancellationToken);
}
