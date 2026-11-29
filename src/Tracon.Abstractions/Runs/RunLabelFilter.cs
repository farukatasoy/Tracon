namespace Tracon;

/// <summary>
/// One label condition of a run query: a label key, and optionally the values the key may have.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Values"/> empty or <see langword="null"/> asks "does the run carry this key at all".
/// A list asks "does the run carry this key with one of these values" (<c>key IN (values)</c>); the
/// match is ordinal, so letter case counts. Several filters on one query are combined with AND: a
/// run must satisfy every one of them.
/// </para>
/// <para>
/// The limits are the ones of <see cref="RunLabels"/> and are enforced when the filter is built, so
/// a store never receives a filter it cannot answer: an invalid key or value list throws
/// <see cref="ArgumentException"/> from the property setter. A query lists at most
/// <see cref="RunLabels.MaxCount"/> filters (<see cref="RunQuery.Labels"/>).
/// </para>
/// </remarks>
/// <example>
/// Runs of the team <c>payments</c> or <c>billing</c> that also carry a <c>ticket</c> label:
/// <code>
/// var query = new RunQuery
/// {
///     Labels =
///     [
///         new RunLabelFilter { Key = "team", Values = ["payments", "billing"] },
///         new RunLabelFilter { Key = "ticket" },
///     ],
/// };
/// </code>
/// </example>
public sealed record RunLabelFilter
{
    /// <summary>The largest number of values one filter may list.</summary>
    /// <remarks>
    /// Every value is a bound parameter of the statement a SQL store sends, and SQL Server refuses more
    /// than 2 100 parameters in one statement. With the eight filters a query may carry, this limit
    /// keeps the statement well below that and keeps the number of distinct statement texts the server
    /// plans bounded.
    /// </remarks>
    public const int MaxValues = 100;

    /// <summary>Gets the label key a run must carry.</summary>
    /// <exception cref="ArgumentException">
    /// The value is <see langword="null"/>, empty, white space or longer than <see cref="RunLabels.MaxKeyLength"/>.
    /// </exception>
    public required string Key
    {
        get;
        init
        {
            if (CheckKey(value) is { } problem)
            {
                throw new ArgumentException(problem, nameof(value));
            }

            field = value;
        }
    }

    /// <summary>
    /// Gets the values the key may have, or <see langword="null"/> or an empty list to match any value of the key.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The list holds more than <see cref="MaxValues"/> values, a <see langword="null"/> value, or a value longer
    /// than <see cref="RunLabels.MaxValueLength"/>.
    /// </exception>
    /// <remarks>
    /// An empty string is a legal value: a label is written with an empty value when the value is not known.
    /// The list is copied when it is set, so a later change to the caller's list does not change the filter.
    /// </remarks>
    public IReadOnlyList<string>? Values
    {
        get;
        init
        {
            if (value is null)
            {
                field = null;
                return;
            }

            if (CheckValues(value) is { } problem)
            {
                throw new ArgumentException(problem, nameof(value));
            }

            field = value.ToArray();
        }
    }

    /// <summary>Checks a label key the way <see cref="Key"/> does, without throwing.</summary>
    /// <param name="key">The key.</param>
    /// <returns><see langword="null"/> when the key is acceptable, otherwise a message naming the limit that was broken.</returns>
    /// <remarks>An HTTP endpoint answers a broken limit with <c>400</c> and needs the sentence; the setters throw for the same conditions.</remarks>
    internal static string? CheckKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return "A label filter needs a key.";
        }

        return key.Length > RunLabels.MaxKeyLength
            ? $"The label key is {key.Length} characters long; at most {RunLabels.MaxKeyLength} are allowed."
            : null;
    }

    /// <summary>Checks a value list the way <see cref="Values"/> does, without throwing.</summary>
    /// <param name="values">The values.</param>
    /// <returns><see langword="null"/> when the list is acceptable, otherwise a message naming the limit that was broken.</returns>
    internal static string? CheckValues(IReadOnlyList<string> values)
    {
        if (values.Count > MaxValues)
        {
            return $"A label filter lists {values.Count} values; at most {MaxValues} are allowed.";
        }

        foreach (var value in values)
        {
            if (value is null)
            {
                return "A label filter value is null. Use an empty string for an empty value.";
            }

            if (value.Length > RunLabels.MaxValueLength)
            {
                return $"A label filter value is {value.Length} characters long; at most {RunLabels.MaxValueLength} are allowed.";
            }
        }

        return null;
    }

    /// <summary>Checks a filter list the way <see cref="RunQuery.Labels"/> does, without throwing.</summary>
    /// <param name="filters">The filters.</param>
    /// <returns><see langword="null"/> when the list is acceptable, otherwise a message naming the limit that was broken.</returns>
    internal static string? CheckList(IReadOnlyList<RunLabelFilter> filters)
    {
        if (filters.Count > RunLabels.MaxCount)
        {
            return $"The query lists {filters.Count} label filters; at most {RunLabels.MaxCount} are allowed.";
        }

        // A null entry would reach a store as a filter it cannot read, and fail there with a NullReferenceException.
        return filters.Any(static filter => filter is null) ? "A label filter in the list is null." : null;
    }
}
