using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Provides shared logic for preview and actual cleanup runs of ONE tenant. <see cref="RetentionJobHandler"/>
/// runs the cleanup from the job queue, and <see cref="RetentionPreviewService"/> (the "preview" endpoint)
/// reads what a cleanup would delete. The "run now" endpoint queues a job; it does not call this type.
/// </summary>
internal sealed class RetentionExecutor(
    IRetentionPolicyStore policyStore,
    IRetentionStore dataStore,
    RetentionPolicyResolver resolver,
    IOptionsMonitor<TraconRetentionOptions> optionsMonitor,
    IArchiveSink? archiveSink = null,
    TimeProvider? timeProvider = null,
    ILogger<RetentionExecutor>? logger = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>Returns a "what would happen now" preview for one or all targets.</summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="target">The sole target, or <see langword="null"/> for every known target.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A preview for each target.</returns>
    public async ValueTask<IReadOnlyList<RetentionPreview>> PreviewAsync(
        string tenantId,
        string? target,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        var targets = ResolveTargetList(target);
        var results = new List<RetentionPreview>(targets.Count);
        var now = _clock.GetUtcNow();

        foreach (var candidate in targets)
        {
            var resolved = await resolver.ResolveAsync(tenantId, candidate, cancellationToken).ConfigureAwait(false);

            if (resolved is null)
            {
                results.Add(new RetentionPreview { Target = candidate, Enabled = false });

                continue;
            }

            var cutoff = await ComputeCutoffAsync(tenantId, resolved, now, cancellationToken).ConfigureAwait(false);
            var count = cutoff is null
                ? 0
                : await dataStore.CountOlderThanAsync(candidate, tenantId, cutoff.Value, cancellationToken).ConfigureAwait(false);

            results.Add(new RetentionPreview
            {
                Target = candidate,
                MaxAgeDays = resolved.MaxAgeDays,
                Enabled = true,
                Cutoff = cutoff,
                MatchingRows = count,
            });
        }

        return results;
    }

    /// <summary>Runs actual cleanup for one or all targets.</summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="target">The sole target, or <see langword="null"/> for every known target.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completed, or no-op, run records.</returns>
    /// <remarks>
    /// <para>
    /// Every target gets its turn: a target that fails (a store that refuses its table, a policy that cannot be
    /// read) does not stop the targets after it. The failures are raised once the last target is done: the failure
    /// itself when one target failed, an <see cref="AggregateException"/> naming the targets when several did.
    /// The job that calls this fails and is retried either way, and a retry sweeps every target again, which costs
    /// the targets that already succeeded nothing: they find no rows past their cutoff.
    /// </para>
    /// <para>
    /// A stop is not a failure of a target: it ends the sweep at once.
    /// </para>
    /// </remarks>
    public async ValueTask<IReadOnlyList<RetentionRun>> RunAsync(
        string tenantId,
        string? target,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        var options = optionsMonitor.CurrentValue;
        var targets = ResolveTargetList(target);
        var completed = new List<RetentionRun>(targets.Count);
        List<(string Target, Exception Failure)>? failed = null;

        foreach (var candidate in targets)
        {
            try
            {
                var resolved = await resolver.ResolveAsync(tenantId, candidate, cancellationToken).ConfigureAwait(false);

                if (resolved is null)
                {
                    continue;
                }

                var run = await RunTargetAsync(tenantId, resolved, options, cancellationToken).ConfigureAwait(false);
                completed.Add(run);
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
            {
                if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(exception, "Retention of target '{Target}' failed; the other targets are still swept.", candidate);
                }

                (failed ??= []).Add((candidate, exception));
            }
        }

        if (failed is null)
        {
            return completed;
        }

        if (failed.Count == 1)
        {
            // The failure as it was: its type and its message are what the job records.
            ExceptionDispatchInfo.Capture(failed[0].Failure).Throw();
        }

        throw new AggregateException(
            $"Retention failed for {failed.Count} targets: {string.Join(", ", failed.Select(static entry => entry.Target))}.",
            failed.Select(static entry => entry.Failure));
    }

    private async ValueTask<RetentionRun> RunTargetAsync(
        string tenantId,
        ResolvedRetentionPolicy policy,
        TraconRetentionOptions options,
        CancellationToken cancellationToken)
    {
        // The policy endpoint and the options validator refuse these; a policy written to the store some other way is
        // refused here, before anything runs, so it does not pass for a sweep that archived or kept a row count.
        if (RetentionTargets.DeletesNoRows(policy.Target) && (policy.Archive || policy.MaxRows is not null))
        {
            throw new InvalidOperationException(
                $"The retention policy of target '{policy.Target}' asks for archiving or a row limit. The target erases copies " +
                "kept outside the database and deletes no row, so it supports neither; set only an age.");
        }

        var now = _clock.GetUtcNow();

        var run = await policyStore.CreateRunAsync(
            new RetentionRun
            {
                Id = TraconId.NewId(),
                TenantId = tenantId,
                Target = policy.Target,
                StartedAt = now,
            },
            cancellationToken).ConfigureAwait(false);

        var cutoff = await ComputeCutoffAsync(tenantId, policy, now, cancellationToken).ConfigureAwait(false);

        if (cutoff is null)
        {
            // 🚨 No cutoff was computed: MaxAgeDays is absent and, if MaxRows is
            // set, the table is already within the limit. No delete query runs.
            await policyStore.CompleteRunAsync(run.Id, _clock.GetUtcNow(), null, cancellationToken).ConfigureAwait(false);

            return run;
        }

        if (policy.Archive && archiveSink is null)
        {
            // 🚨 Data that cannot be archived is not discarded.
            // The run completes successfully, but no row is deleted.
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Archiving was requested for target '{Target}', but no IArchiveSink is registered; no rows were deleted.",
                    policy.Target);
            }

            await policyStore.CompleteRunAsync(run.Id, _clock.GetUtcNow(), null, cancellationToken).ConfigureAwait(false);

            return run;
        }

        var cutoffValue = cutoff.Value;
        string? error = null;
        long deletedTotal = 0;
        long archivedTotal = 0;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // Archive mode deletes ONLY the rows the sink received.
                // A separate read and an unordered batch delete chose different
                // rows, and rows that were never archived were deleted.
                var deleted = policy.Archive
                    ? await dataStore
                        .ArchiveBatchAsync(
                            policy.Target,
                            tenantId,
                            cutoffValue,
                            options.BatchSize,
                            async (rows, token) =>
                            {
                                await archiveSink!.WriteAsync(policy.Target, now, rows, token).ConfigureAwait(false);

                                archivedTotal += rows.Count;

                                await policyStore
                                    .AppendRunProgressAsync(run.Id, 0, rows.Count, token)
                                    .ConfigureAwait(false);
                            },
                            cancellationToken)
                        .ConfigureAwait(false)
                    : await dataStore
                        .DeleteBatchAsync(policy.Target, tenantId, cutoffValue, options.BatchSize, cancellationToken)
                        .ConfigureAwait(false);

                if (deleted == 0)
                {
                    break;
                }

                deletedTotal += deleted;

                await policyStore
                    .AppendRunProgressAsync(run.Id, deleted, 0, cancellationToken)
                    .ConfigureAwait(false);

                if (deleted < options.BatchSize)
                {
                    // The final batch returned fewer rows: none remain to match,
                    // so there is no reason to try again.
                    break;
                }

                if (options.BatchDelay > TimeSpan.Zero)
                {
                    await Task.Delay(options.BatchDelay, _clock, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            var correlationId = SafeErrorText.NewCorrelationId();

            if (logger is not null && logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(exception, "Retention run {RunId} failed. (ref: {CorrelationId})", run.Id, correlationId);
            }

            error = SafeErrorText.ForPersistence(exception, correlationId);

            throw;
        }
        finally
        {
            await policyStore
                .CompleteRunAsync(run.Id, _clock.GetUtcNow(), error, cancellationToken)
                .ConfigureAwait(false);
        }

        return run with { DeletedRows = deletedTotal, ArchivedRows = archivedTotal, CompletedAt = _clock.GetUtcNow() };
    }

    /// <summary>
    /// The instant a row has to be older than to be deleted by a policy of <paramref name="days"/> days.
    /// </summary>
    /// <remarks>
    /// A policy that keeps rows for more days than the calendar has behind <paramref name="now"/> keeps all of them: its
    /// cutoff is the first instant a date can hold, and no row is older. <c>now - TimeSpan.FromDays(days)</c> threw instead,
    /// for such a number of days (a <see cref="TimeSpan"/> holds fewer than 10.7 million of them) and for a result before
    /// year 1, and the API takes any number of days from 1 up.
    /// </remarks>
    private static DateTimeOffset AgeCutoff(DateTimeOffset now, int days)
        => days > now.UtcTicks / TimeSpan.TicksPerDay
            ? DateTimeOffset.MinValue
            : new DateTimeOffset(now.UtcTicks - ((long)days * TimeSpan.TicksPerDay), TimeSpan.Zero);

    /// <summary>
    /// Resolves age and volume cutoffs together. When both are present, the
    /// newer cutoff, which deletes more, wins. This is the only option that
    /// guarantees both rules are met.
    /// </summary>
    private async ValueTask<DateTimeOffset?> ComputeCutoffAsync(
        string tenantId,
        ResolvedRetentionPolicy policy,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var ageCutoff = policy.MaxAgeDays is { } days ? AgeCutoff(now, days) : (DateTimeOffset?)null;

        var rowCutoff = policy.MaxRows is { } maxRows
            ? await dataStore.FindRowLimitCutoffAsync(policy.Target, tenantId, maxRows, cancellationToken).ConfigureAwait(false)
            : null;

        if (ageCutoff is null)
        {
            return rowCutoff;
        }

        if (rowCutoff is null)
        {
            return ageCutoff;
        }

        return ageCutoff.Value > rowCutoff.Value ? ageCutoff : rowCutoff;
    }

    private static IReadOnlyList<string> ResolveTargetList(string? target)
    {
        if (target is not { Length: > 0 })
        {
            return RetentionTargets.All;
        }

        if (!RetentionTargets.IsKnown(target))
        {
            throw new ArgumentException($"Unknown retention target: '{target}'.", nameof(target));
        }

        return [target];
    }
}
