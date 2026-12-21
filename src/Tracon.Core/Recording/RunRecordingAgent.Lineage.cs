using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// The check of the parent and the root a run names: an id of another tenant's run never reaches this tenant's row, the
/// run's scope or its span.
/// </summary>
public sealed partial class RunRecordingAgent
{
    /// <summary>
    /// Keeps the parent and the root the run's options name only when they are runs of the run's own tenant.
    /// </summary>
    /// <param name="options">The run's options.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The ids that are kept, and the scope the run joins.</returns>
    /// <exception cref="OperationCanceledException">The caller's token was canceled while the store was read.</exception>
    /// <remarks>
    /// <para>
    /// An id the scope this run is started in already names (its run or its root) is judged by that scope's tenant, with
    /// no read: kept for the run's own tenant, dropped for another. Any other id is read through the store, which filters
    /// by the ambient tenant, and the row's tenant is compared again: a consumer store that filtered wrongly must not open
    /// the boundary. A run of another tenant and a run that does not exist answer alike, so nothing tells this tenant
    /// whether the other tenant has such a run. A run is never its own parent or root.
    /// </para>
    /// <para>
    /// A store that cannot be read drops the id it was asked about: the run goes on as a root of its own, and the loss is
    /// logged and counted (the <c>lineage</c> recording stage). An id that cannot be checked is not written.
    /// </para>
    /// <para>
    /// Only reads. It is called from the body of the run method before <see cref="PrepareRun"/>, so the scope and the
    /// span are opened with ids that were already checked; nothing here writes an <c>AsyncLocal</c>.
    /// </para>
    /// </remarks>
    private async ValueTask<NamedLineage> VerifyNamedLineageAsync(AgentRunOptions? options, CancellationToken cancellationToken)
    {
        if (options is not TraconRunOptions runOptions
            || (runOptions.ParentRunId is null && runOptions.RootRunId is null && runOptions.SessionId is null))
        {
            return default;
        }

        var tenantId = _services.TenantContext.TenantId;
        var enclosing = TraconRunContext.Current;
        var enclosingIsOwn = enclosing is not null && string.Equals(enclosing.TenantId, tenantId, StringComparison.Ordinal);
        var dropped = false;
        var sessionIdDropped = false;
        Exception? unreadable = null;

        Guid? parent = null;
        Guid? parentRoot = null;
        int? parentDepth = null;
        AgentRunScope? parentScope = null;

        if (runOptions.ParentRunId is { } namedParent)
        {
            switch (JudgeWithoutReading(namedParent, runOptions.RunId, enclosing, enclosingIsOwn))
            {
                case Verdict.Kept:
                    parent = namedParent;
                    parentRoot = enclosing!.RootRunId;
                    parentScope = enclosing.RunId == namedParent ? enclosing : null;
                    break;

                case Verdict.Dropped:
                    dropped = true;
                    break;

                default:
                    var (row, failure) = await ReadOwnRunAsync(namedParent, tenantId, cancellationToken).ConfigureAwait(false);
                    unreadable ??= failure;

                    if (row is null)
                    {
                        dropped = true;
                    }
                    else
                    {
                        parent = namedParent;
                        parentRoot = row.RootRunId ?? row.Id;
                        parentDepth = row.Depth;
                    }

                    break;
            }
        }

        Guid? root = null;

        if (runOptions.RootRunId is { } namedRoot)
        {
            switch (JudgeWithoutReading(namedRoot, runOptions.RunId, enclosing, enclosingIsOwn))
            {
                case Verdict.Kept:
                    root = namedRoot;
                    break;

                case Verdict.Dropped:
                    dropped = true;
                    break;

                default:
                    // The root of a parent that was just read is the parent's own word: no second read.
                    if (parentRoot == namedRoot)
                    {
                        root = namedRoot;
                        break;
                    }

                    var (row, failure) = await ReadOwnRunAsync(namedRoot, tenantId, cancellationToken).ConfigureAwait(false);
                    unreadable ??= failure;

                    if (row is null)
                    {
                        dropped = true;
                    }
                    else
                    {
                        root = namedRoot;
                    }

                    break;
            }
        }

        if (runOptions.SessionId is { Length: > 0 } namedSessionId)
        {
            if (enclosing is not null
                && !enclosingIsOwn
                && string.Equals(enclosing.SessionId, namedSessionId, StringComparison.Ordinal))
            {
                sessionIdDropped = true;
            }
            else if (_services.SessionStore is { } sessionStore)
            {
                try
                {
                    var sessionRow = await sessionStore.GetAsync(namedSessionId, cancellationToken).ConfigureAwait(false);

                    if (sessionRow is not null && !string.Equals(sessionRow.TenantId, tenantId, StringComparison.Ordinal))
                    {
                        sessionIdDropped = true;
                    }
                }
                catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
                {
                    unreadable ??= ex;
                }
            }
        }

        if (unreadable is not null)
        {
            // Once per run, however many reads failed: one run lost one check.
            _services.Metrics?.RecordRunRecordingFailure(tenantId, RunRecordingStages.Lineage);

            _logger.LogWarning(
                unreadable,
                "Tracon run recording: {Reason}, because the run store could not be read. The run of agent {AgentName} " +
                "continues and is recorded without the id it could not check.",
                RunRecordingStages.Describe(RunRecordingStages.Lineage),
                Name ?? InnerAgent.Id);
        }

        return new NamedLineage(parent, root, parentRoot, parentDepth, parentScope, dropped, sessionIdDropped);
    }

    /// <summary>Judges a named id by what the run's own options and the enclosing scope already say.</summary>
    private static Verdict JudgeWithoutReading(Guid id, Guid? runId, AgentRunScope? enclosing, bool enclosingIsOwn)
    {
        if (id == runId)
        {
            return Verdict.Dropped;
        }

        if (enclosing is not null && (id == enclosing.RunId || id == enclosing.RootRunId))
        {
            return enclosingIsOwn ? Verdict.Kept : Verdict.Dropped;
        }

        return Verdict.Unknown;
    }

    /// <summary>Reads a run of the run's own tenant; a run of another tenant answers as one that does not exist.</summary>
    /// <returns>The row, or <see langword="null"/>; and the failure when the store could not be read.</returns>
    private async ValueTask<(RunRecord? Row, Exception? Failure)> ReadOwnRunAsync(Guid id, string tenantId, CancellationToken cancellationToken)
    {
        try
        {
            var row = await _services.RunStore.GetRunAsync(id, cancellationToken).ConfigureAwait(false);

            if (row is not null && row.TenantId is null)
            {
                _logger.LogWarning(
                    "Tracon run recording: run {ReferencedRunId} returned by the run store had no tenant id and was dropped " +
                    "from the lineage of agent {AgentName}. Ensure the run store stamps TenantId on returned rows.",
                    id,
                    Name ?? InnerAgent.Id);

                return (null, null);
            }

            return (row is not null && string.Equals(row.TenantId, tenantId, StringComparison.Ordinal) ? row : null, null);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            return (null, ex);
        }
    }

    /// <summary>What a named id is before the store is asked.</summary>
    private enum Verdict
    {
        /// <summary>The store must be read.</summary>
        Unknown,

        /// <summary>The enclosing scope of the run's own tenant names it.</summary>
        Kept,

        /// <summary>A scope of another tenant names it, or it is the run's own id.</summary>
        Dropped,
    }

    /// <summary>The parent and the root a run named, after <see cref="VerifyNamedLineageAsync"/>.</summary>
    /// <param name="ParentRunId">The parent that is kept; <see langword="null"/> when none was named or it was dropped.</param>
    /// <param name="RootRunId">The root that is kept; <see langword="null"/> when none was named or it was dropped.</param>
    /// <param name="ParentRootRunId">The root of the kept parent when read from the store or enclosing scope.</param>
    /// <param name="ParentDepth">The depth of the kept parent when read from the store outside its scope.</param>
    /// <param name="ParentScope">
    /// The enclosing scope when the run names it as the parent and it is of the run's own tenant: the run joins its tree.
    /// </param>
    /// <param name="Dropped">
    /// Whether a named id was dropped. Not recorded; the run then takes no budget the caller passed, since that budget
    /// belongs to the tree the run was not placed in.
    /// </param>
    /// <param name="SessionIdDropped">
    /// Whether an explicit <see cref="TraconRunOptions.SessionId"/> belonged to another tenant and was dropped.
    /// </param>
    private readonly record struct NamedLineage(
        Guid? ParentRunId,
        Guid? RootRunId,
        Guid? ParentRootRunId,
        int? ParentDepth,
        AgentRunScope? ParentScope,
        bool Dropped,
        bool SessionIdDropped);
}
