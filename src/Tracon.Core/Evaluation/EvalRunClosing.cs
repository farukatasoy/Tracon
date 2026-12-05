using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Closes the eval run of a job that ended, or was cancelled, while the run was still open, so a client that polls the
/// run does not wait for ever.
/// </summary>
/// <remarks>
/// <para>
/// The job worker calls it on every path that ends an eval job without the handler's own close, and the job cancel
/// endpoint calls it after a cancel the store accepted: a job cancelled before any worker leased it never reaches a
/// worker.
/// </para>
/// <para>
/// The run is read first because the close carries its total. The read and the write are not one step, but the store's
/// close is: it writes only a run that is still open (see <see cref="IEvalStore"/>), so a close that lost the race to
/// the handler or to the worker changes nothing and returns <see langword="false"/>.
/// </para>
/// <para>
/// Neither the read nor the write observes a cancellation token: the job is already ended or cancelled, and a caller
/// that stops listening (an HTTP client that hangs up) must not leave the run open.
/// </para>
/// </remarks>
internal static class EvalRunClosing
{
    /// <summary>Closes the open eval run of <paramref name="jobId"/> with <paramref name="status"/>.</summary>
    /// <param name="evalStore">The store that holds the run.</param>
    /// <param name="tenantId">The job's tenant.</param>
    /// <param name="jobId">The job whose run is closed.</param>
    /// <param name="status">The status the run closes with: <see cref="EvalRunStatus.Failed"/> or <see cref="EvalRunStatus.Cancelled"/>.</param>
    /// <param name="clock">Stamps the close.</param>
    /// <param name="logger">Logs a close that found the run already closed; <see langword="null"/> logs nothing.</param>
    /// <returns>
    /// <see langword="true"/> if this call closed the run; <see langword="false"/> if the job has no eval run, or its run
    /// was closed already.
    /// </returns>
    /// <remarks>A store error is thrown on; the caller logs it.</remarks>
    public static async ValueTask<bool> CloseOpenAsync(
        IEvalStore evalStore,
        string tenantId,
        Guid jobId,
        EvalRunStatus status,
        TimeProvider clock,
        ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(evalStore);
        ArgumentNullException.ThrowIfNull(clock);

        if (await evalStore.GetRunByJobIdAsync(tenantId, jobId, CancellationToken.None).ConfigureAwait(false)
            is not { Status: EvalRunStatus.Pending or EvalRunStatus.Running } open)
        {
            return false;
        }

        var closed = await evalStore.CompleteRunAsync(
            new EvalRunCompletion
            {
                EvalRunId = open.Id,
                Status = status,
                CompletedAt = clock.GetUtcNow(),
                Total = open.Total,
                Passed = 0,
                Failed = status == EvalRunStatus.Failed ? open.Total : 0,
            },
            CancellationToken.None).ConfigureAwait(false);

        if (!closed && logger is not null && logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                "Eval run {EvalRunId} of job {JobId} was closed by another writer first; {Status} was not written.",
                open.Id,
                jobId,
                status);
        }

        return closed;
    }
}
