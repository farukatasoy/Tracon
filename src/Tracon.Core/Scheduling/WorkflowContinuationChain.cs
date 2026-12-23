namespace Tracon;

/// <summary>
/// Reads the chain of runs that continue one workflow run after interruptions.
/// </summary>
/// <remarks>
/// <para>
/// Each continuation points back at the run it continues
/// (<see cref="RunRecord.ContinuedFromRunId"/>), so the chain is walked forward with
/// <see cref="RunQuery.ContinuedFromRunId"/>, newest first at each link: if a lease was lost
/// while its owner was still alive, two continuations of one run can exist, and the newer
/// one is the work in flight.
/// </para>
/// <para>
/// Recovery decides what an interrupted job does from the chain's last run, the
/// workflow respond endpoint decides from it whether an answer's run stopped before it
/// finished, and the release of an answer whether its work is still going. All read it here,
/// so they cannot walk the chain differently.
/// </para>
/// </remarks>
internal static class WorkflowContinuationChain
{
    /// <summary>
    /// The longest chain read. Past the configured limit the work fails anyway; the bound
    /// only keeps a corrupted chain (a cycle written by hand) from looping.
    /// </summary>
    public const int MaxLength = 128;

    /// <summary>Reads a chain from its first run.</summary>
    /// <param name="runStore">The run store.</param>
    /// <param name="headRunId">The first run of the chain.</param>
    /// <param name="tenantId">The tenant the chain must belong to.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The runs, first to last; empty when the first run does not exist or belongs to another tenant.
    /// </returns>
    public static async ValueTask<List<RunRecord>> ReadAsync(
        IRunStore runStore,
        Guid headRunId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runStore);

        var head = await runStore.GetRunAsync(headRunId, cancellationToken).ConfigureAwait(false);

        if (head is null || !string.Equals(head.TenantId, tenantId, StringComparison.Ordinal))
        {
            return [];
        }

        var chain = new List<RunRecord> { head };

        await ExtendAsync(runStore, chain, head.Id, tenantId, cancellationToken).ConfigureAwait(false);

        return chain;
    }

    /// <summary>
    /// Reads the runs that continue one run, also when that run's own row no longer exists: a data subject erasure
    /// removes rows and leaves the link of the runs that continue them.
    /// </summary>
    /// <param name="runStore">The run store.</param>
    /// <param name="headRunId">The run the continuations started from.</param>
    /// <param name="tenantId">The tenant the runs must belong to.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The continuations, first to last, without the head; empty when no run continues it.</returns>
    public static async ValueTask<List<RunRecord>> ReadContinuationsAsync(
        IRunStore runStore,
        Guid headRunId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runStore);

        var continuations = new List<RunRecord>();

        await ExtendAsync(runStore, continuations, headRunId, tenantId, cancellationToken).ConfigureAwait(false);

        return continuations;
    }

    /// <summary>
    /// Finds a run in the given state among every run that continues one run, directly or through another. The chain follows
    /// the newest continuation at each link; when a lease was lost while its owner was still alive, an older one can still
    /// work, or can have finished, beside it.
    /// </summary>
    /// <param name="runStore">The run store.</param>
    /// <param name="headRunId">The run the continuations started from; it is not judged itself.</param>
    /// <param name="tenantId">The tenant the runs must belong to.</param>
    /// <param name="isMatch">Judges the state of a continuation.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The newest match closest to the head; <see langword="null"/> when no continuation matches.</returns>
    public static async ValueTask<RunRecord?> FindContinuationAsync(
        IRunStore runStore,
        Guid headRunId,
        string tenantId,
        Func<RunStatus, bool> isMatch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(isMatch);

        var seen = new HashSet<Guid> { headRunId };
        var open = new Queue<Guid>([headRunId]);

        while (open.TryDequeue(out var runId) && seen.Count <= MaxLength)
        {
            var continuations = await runStore
                .QueryRunsAsync(
                    new RunQuery { TenantId = tenantId, ContinuedFromRunId = runId, Kind = RunKind.Workflow, Take = MaxLength },
                    cancellationToken)
                .ConfigureAwait(false);

            foreach (var continuation in continuations)
            {
                if (!seen.Add(continuation.Id))
                {
                    continue;
                }

                if (isMatch(continuation.Status))
                {
                    return continuation;
                }

                open.Enqueue(continuation.Id);
            }
        }

        return null;
    }

    private static async ValueTask ExtendAsync(
        IRunStore runStore,
        List<RunRecord> chain,
        Guid headRunId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<Guid> { headRunId };
        var last = chain.Count > 0 ? chain[^1].Id : headRunId;

        while (chain.Count < MaxLength)
        {
            var continuations = await runStore
                .QueryRunsAsync(
                    new RunQuery
                    {
                        TenantId = tenantId,
                        ContinuedFromRunId = last,
                        Kind = RunKind.Workflow,
                        Take = 1,
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            var next = continuations.Count > 0 ? continuations[0] : null;

            if (next is null || !seen.Add(next.Id))
            {
                break;
            }

            chain.Add(next);
            last = next.Id;
        }
    }
}
