namespace Tracon;

/// <summary>
/// The rule of <see cref="IRunStore"/> on closed rows, as the in-memory store and the callers that read a row apply it: which
/// rows a close does not write over, and which a start does not open again.
/// </summary>
/// <remarks>
/// The SQL stores state the same rule in their statements (<c>SqlQueriesBase.RunLeftToItsJob</c>); a change here is a change
/// there too.
/// </remarks>
internal static class ClosedRunRow
{
    /// <summary>
    /// Tells whether a row is a <see cref="RunStatus.Canceled"/> row whose job continues the run: the worker that ran it
    /// stopped or lost the lease, and nobody asked for the stop.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <returns><see langword="true"/> for such a row.</returns>
    public static bool IsLeftToItsJob(RunRecord row)
        => row.Status == RunStatus.Canceled
            && string.Equals(row.Error?.Type, TraconErrorTypes.Interrupted, StringComparison.Ordinal)
            && row.CancelRequestedAt is null;

    /// <summary>Tells whether a close leaves a row as it is: the row is closed, and not left to its job.</summary>
    /// <param name="row">The row.</param>
    /// <returns><see langword="true"/> when the row is closed for good.</returns>
    public static bool IsClosedForGood(RunRecord row)
        => (row.Status is RunStatus.Completed or RunStatus.Failed or RunStatus.Canceled) && !IsLeftToItsJob(row);

    /// <summary>Tells whether a start leaves a row as it is: a cancelled row stays cancelled, unless its job continues it.</summary>
    /// <param name="row">The row.</param>
    /// <returns><see langword="true"/> when a start must not open the row.</returns>
    public static bool RefusesStart(RunRecord row) => row.Status == RunStatus.Canceled && !IsLeftToItsJob(row);
}
