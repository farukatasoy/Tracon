namespace Tracon;

/// <summary>Names the run that carries out the decision on a tool approval.</summary>
internal static class ApprovalResumeRun
{
    /// <summary>Gets the identifier of the run that carries out the decision on <paramref name="approval"/>.</summary>
    /// <param name="approval">The approval, decided or not.</param>
    /// <returns>The identifier of the run the decision queues.</returns>
    /// <remarks>
    /// The identifier is DERIVED from two stored values and not minted, so that every attempt to hand a decision off lands on
    /// the same run and the same job, and so that a cancellation can find the run a decision queued without a table that
    /// remembers it.
    /// </remarks>
    public static Guid IdFor(PendingApproval approval)
    {
        ArgumentNullException.ThrowIfNull(approval);

        return TraconId.DeriveId(approval.CreatedAt, $"approval-resume:{approval.Id}");
    }
}
