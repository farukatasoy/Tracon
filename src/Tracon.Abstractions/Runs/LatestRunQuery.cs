namespace Tracon;

/// <summary>
/// Query for the newest run of every value of one label key (<see cref="IRunStore.ListLatestByLabelAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// <strong>Order of the steps.</strong> The store first narrows the runs by the filters of this query
/// (<see cref="TenantId"/>, <see cref="AgentName"/>, <see cref="Kind"/>, <see cref="UserId"/>,
/// <see cref="OnlyRootRuns"/> and <see cref="LabelValues"/>). It then keeps, for every value of
/// <see cref="LabelKey"/>, the run with the newest <see cref="RunRecord.StartedAt"/> (the larger
/// <see cref="RunRecord.Id"/> wins a tie; identifiers are compared as the text <see cref="Guid.ToString()"/> writes, the first
/// group of digits first, and not by their bytes in memory or in a database column). Only after that does
/// <see cref="LatestStatuses"/> look at the status of the run it kept.
/// </para>
/// <para>
/// That order is the point of the query. "The runs whose latest run failed" must not list a record
/// whose failure was followed by a run that completed; a status filter applied BEFORE the grouping
/// would show that old failure again.
/// </para>
/// <para>
/// The result is ordered by the kept run's <see cref="RunRecord.StartedAt"/>, newest first, then by
/// <see cref="RunRecord.Id"/> descending, so <see cref="Skip"/> and <see cref="Take"/> page it stably.
/// </para>
/// <para>
/// The limits of <see cref="RunLabels"/> apply when the query is built: an invalid key or value list
/// throws <see cref="ArgumentException"/> from the property setter.
/// </para>
/// </remarks>
/// <example>
/// The latest run of each of four content items, for those whose latest run failed:
/// <code>
/// public sealed class FailedContentReport(IRunStore runs)
/// {
///     public ValueTask&lt;IReadOnlyList&lt;RunRecord&gt;&gt; ListAsync(CancellationToken cancellationToken)
///         =&gt; runs.ListLatestByLabelAsync(
///             new LatestRunQuery
///             {
///                 LabelKey = "contentId",
///                 LabelValues = ["c-1", "c-2", "c-3", "c-4"],
///                 LatestStatuses = [RunStatus.Failed],
///             },
///             cancellationToken);
/// }
/// </code>
/// </example>
public sealed record LatestRunQuery
{
    /// <summary>Gets the label key whose values group the runs. A run without this key is not considered.</summary>
    /// <exception cref="ArgumentException">
    /// The value is <see langword="null"/>, empty, white space or longer than <see cref="RunLabels.MaxKeyLength"/>.
    /// </exception>
    public required string LabelKey
    {
        get;
        init
        {
            if (RunLabelFilter.CheckKey(value) is { } problem)
            {
                throw new ArgumentException(problem, nameof(value));
            }

            field = value;
        }
    }

    /// <summary>
    /// Gets the values of <see cref="LabelKey"/> to answer for, or <see langword="null"/> or an empty list for every value.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The list holds more than <see cref="RunLabelFilter.MaxValues"/> values, a <see langword="null"/> value, or a value
    /// longer than <see cref="RunLabels.MaxValueLength"/>.
    /// </exception>
    /// <remarks>The list is copied when it is set. A value no run carries is absent from the result; it is not an error.</remarks>
    public IReadOnlyList<string>? LabelValues
    {
        get;
        init
        {
            if (value is null)
            {
                field = null;
                return;
            }

            if (RunLabelFilter.CheckValues(value) is { } problem)
            {
                throw new ArgumentException(problem, nameof(value));
            }

            field = value.ToArray();
        }
    }

    /// <summary>Gets the agent whose runs are considered. <see langword="null"/> includes every agent.</summary>
    public string? AgentName { get; init; }

    /// <summary>Gets the kind whose runs are considered. <see langword="null"/> includes every kind.</summary>
    public RunKind? Kind { get; init; }

    /// <summary>Gets the tenant whose runs are considered. <see langword="null"/> uses the current tenant.</summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Gets the user whose runs are considered. <see langword="null"/> includes every user, including runs that carry no user.
    /// </summary>
    public string? UserId { get; init; }

    /// <summary>
    /// Gets the statuses the newest run of a value must have to be returned. <see langword="null"/> or an empty list
    /// returns the newest run whatever its status.
    /// </summary>
    /// <remarks>
    /// The filter is applied to the run the store kept for each value, not to the runs before they are grouped.
    /// See the remarks of <see cref="LatestRunQuery"/>.
    /// </remarks>
    public IReadOnlyList<RunStatus>? LatestStatuses { get; init; }

    /// <summary>
    /// Gets whether only root runs are considered. Defaults to <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// A child run of a root run is part of that root's tree, and it can carry the same labels as the root. Counting it
    /// would make the "newest run" of a value a child call most of the time. Set this to <see langword="false"/> to
    /// consider every run that carries the key.
    /// </remarks>
    public bool OnlyRootRuns { get; init; } = true;

    /// <summary>Gets the number of values to skip.</summary>
    public int Skip { get; init; }

    /// <summary>Gets the maximum number of runs to return.</summary>
    public int Take { get; init; } = 50;
}
