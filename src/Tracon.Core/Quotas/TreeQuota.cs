namespace Tracon;

/// <summary>
/// The one path by which a run in a call tree, or a tool call that outlives its run,
/// adds its consumption to the tree's quota counter.
/// </summary>
/// <remarks>
/// <para>
/// A gate, not a convenience. Six writers add to the same counter — the agent root,
/// a child agent run, the workflow root, a root that an interruption closed
/// (<see cref="RecordClosedRootAsync"/>), a child agent run that an interruption closed
/// (<see cref="RecordClosedChildAsync"/>) and a tool call that ends after its run — and
/// each one that builds its own <see cref="QuotaConsumption"/> is a place the next term
/// (the next thing a run spends) can be added in five of them and forgotten in the
/// sixth, which is how a charge goes missing from a tenant's ceiling. The identity is
/// also here once: the root's tenant, name and user, from the tree's
/// <see cref="TreeAccount"/>, never from whoever happens to be calling.
/// </para>
/// <para>
/// <c>grep -rn "new QuotaConsumption" src/</c> shows this file and nothing else. It is also the only
/// place that credits the tree's ledger with what goes to the counter (<see cref="TreeLedger"/>), and it does so before the store write.
/// </para>
/// </remarks>
internal static class TreeQuota
{
    /// <summary>
    /// Adds the share of a workflow root that someone else closed after its process stopped: the run, and what its function nodes
    /// reported, which is all a row that holds no snapshot has.
    /// </summary>
    /// <param name="quota">The recorder; <see langword="null"/> when none is registered.</param>
    /// <param name="tenantId">The tenant of the root.</param>
    /// <param name="root">The closed root: its workflow and its user name the counter.</param>
    /// <param name="amount">What the run's function nodes reported, or <see langword="null"/> when nothing was priced.</param>
    /// <param name="occurredAt">When the share is settled; the period is computed from it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the entry is written.</returns>
    /// <remarks>
    /// <para>
    /// The account is made here, from the row, because a closer has no tree of its own: the process that held it is gone. It is the
    /// same identity the root would have written under (<c>TreeAccount(tenant, name, user)</c>), so the entry lands in the counter the
    /// run's own entry would have.
    /// </para>
    /// <para>
    /// A closed run has no stream to write a notice into, so a threshold its share crosses is claimed only when a webhook subscriber
    /// will hear it; otherwise the next run of the same counter announces it.
    /// </para>
    /// </remarks>
    internal static ValueTask<IReadOnlyList<QuotaThresholdCrossing>> RecordClosedRootAsync(
        IQuotaRecorder? quota,
        string tenantId,
        RunRecord root,
        decimal? amount,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);

        return RecordAsync(
            new TreeAccount(tenantId, root.WorkflowName ?? root.AgentName, root.UserId, quota),
            root.Id,
            runs: 1,
            tokens: 0,
            amount,
            occurredAt,
            hasOpenStream: false,
            cancellationToken);
    }

    /// <summary>
    /// Adds the share of a child agent run that someone else closed after its process stopped: what its tools reported, in its
    /// root's counter.
    /// </summary>
    /// <param name="quota">The recorder; <see langword="null"/> when none is registered.</param>
    /// <param name="tenantId">The tenant of the tree.</param>
    /// <param name="root">The root of the child's tree: its name and its user name the counter.</param>
    /// <param name="childRunId">The child that spent: the run a threshold webhook names.</param>
    /// <param name="amount">What the child's tools reported, or <see langword="null"/> when nothing was priced.</param>
    /// <param name="occurredAt">When the share is settled; the period is computed from it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the entry is written.</returns>
    /// <remarks>
    /// No run and no token: the run is the root's to count, and the child's tokens were in the process that is gone. The account
    /// is the one the child would have written under, its root's (<c>TreeAccount(tenant, name, user)</c>), read from the root's
    /// row because the closer has no tree of its own.
    /// </remarks>
    internal static ValueTask<IReadOnlyList<QuotaThresholdCrossing>> RecordClosedChildAsync(
        IQuotaRecorder? quota,
        string tenantId,
        RunRecord root,
        Guid childRunId,
        decimal? amount,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);

        return RecordAsync(
            new TreeAccount(tenantId, root.WorkflowName ?? root.AgentName, root.UserId, quota),
            childRunId,
            runs: 0,
            tokens: 0,
            amount,
            occurredAt,
            hasOpenStream: false,
            cancellationToken);
    }

    /// <summary>Adds one entry to the counter the account names.</summary>
    /// <param name="account">The tree's account, written by its root.</param>
    /// <param name="runId">The run that spent: the one a threshold webhook names.</param>
    /// <param name="runs">The runs to add: 1 for a root, 0 for everything that spends under it.</param>
    /// <param name="tokens">The tokens to add.</param>
    /// <param name="amount">
    /// The amount to add, or <see langword="null"/> when nothing was priced — not zero,
    /// so a monetary rule falls back to tokens instead of reading an unpriced run as free.
    /// </param>
    /// <param name="occurredAt">When the consumption was settled; the period is computed from it.</param>
    /// <param name="hasOpenStream">
    /// Whether the writer can still write a threshold notice into its run's stream. A writer that cannot (a tool call that ends
    /// after its run, a workflow root) passes <see langword="false"/>: a threshold is then claimed only when a webhook subscriber
    /// will hear it (<see cref="IQuotaRecorder.RecordAsync"/>).
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The thresholds the entry newly crossed, for the caller to write into a stream that
    /// is still open; empty when nothing was written.
    /// </returns>
    /// <remarks>
    /// An entry that adds nothing is not written (no run counted, no token, no amount):
    /// it would cost the store a round trip and the threshold check two more, and the
    /// counter would not change. Never throws except for a cancellation that stopped the
    /// write before the store took the entry: <see cref="IQuotaRecorder.RecordAsync"/> keeps
    /// the contract that a counter which cannot be written does not fail a run, and a
    /// cancellation after the write ends the threshold claims without coming out.
    /// </remarks>
    internal static async ValueTask<IReadOnlyList<QuotaThresholdCrossing>> RecordAsync(
        TreeAccount account,
        Guid runId,
        int runs,
        long tokens,
        decimal? amount,
        DateTimeOffset occurredAt,
        bool hasOpenStream,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);

        // The one gate every writer goes through, so a term added to what a run
        // spends is added once. The identity is the tree's, read from the account,
        // because a child that ends after its root carries neither the root's tenant nor user.
        if (account.Quota is not { } quota || (runs <= 0 && tokens <= 0 && amount is null or <= 0m))
        {
            return [];
        }

        // The ledger is the other side of the difference the budget's live meter makes with the
        // counter, and it is written here and nowhere else. It takes the entry BEFORE the store does: a
        // check at the start of new work reads the counter first and the tree's unwritten spend after it
        // (QuotaEnforcer.CheckTreeStartAsync), so an entry the counter holds is never also counted as
        // unwritten. Written after the store, the entry was in both while the write and the threshold
        // claims ran, and a background child that started while its root closed was refused at 20 of 15
        // tokens on a tree that had spent 10. A check that reads between the two sees the entry in neither:
        // the quota then errs the way it is documented to (approximate, it may let a start through near its
        // limit), not by refusing a start it allows.
        // A counter that could not be written does not fail a run (RecordAsync keeps that contract) and is
        // not told apart from one that could: the entry is lost to the counter, not owed to it.
        account.Ledger.Record(tokens, amount);

        try
        {
            return await quota.RecordAsync(
                new QuotaConsumption
                {
                    TenantId = account.TenantId,
                    AgentName = account.RootName,
                    Runs = runs,
                    Tokens = tokens,
                    Cost = amount,
                    OccurredAt = occurredAt,
                    RunId = runId,
                    UserId = account.UserId,
                },
                hasOpenStream,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The recorder lets the caller's cancellation out only while the store has not written the entry
            // (IQuotaRecorder.RecordAsync): the counter does not have it and the tree still owes it, as it did when
            // the ledger was written after the store. A cancellation that lands during the threshold claims, after the
            // write, does not come out, so an entry the counter holds is never withdrawn and counted twice.
            account.Ledger.Withdraw(tokens, amount);

            throw;
        }
    }
}
