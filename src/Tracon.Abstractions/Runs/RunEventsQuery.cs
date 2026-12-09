namespace Tracon;

/// <summary>
/// Query for the events of several runs in one read (<see cref="IRunStore.ReadEventsOfRunsAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// A list screen that shows, for every run of a page, data the host wrote into the run's own events (a
/// <see cref="RunEventType.Custom"/> event that carries a summary, for example) reads them with this query in one round trip,
/// instead of one <see cref="IRunStore.ReadEventsAsync"/> call for each run.
/// </para>
/// <para>
/// <strong>Filter what you read.</strong> A run's stream holds every streamed text chunk and tool call. A page of long runs
/// read without <see cref="Types"/> or <see cref="CustomTypes"/> returns all of it; name the events the screen shows.
/// </para>
/// <para>
/// The limits apply when the query is built: an invalid list throws <see cref="ArgumentException"/> from the property setter.
/// </para>
/// </remarks>
/// <example>
/// The summary events the host wrote for a page of runs:
/// <code>
/// public sealed class ContentRunSummaries(IRunStore runs)
/// {
///     public async ValueTask&lt;Dictionary&lt;Guid, string?&gt;&gt; ReadAsync(
///         IReadOnlyList&lt;RunRecord&gt; page,
///         CancellationToken cancellationToken)
///     {
///         var runIds = new List&lt;Guid&gt;(page.Count);
///
///         foreach (var run in page)
///         {
///             runIds.Add(run.Id);
///         }
///
///         var events = await runs.ReadEventsOfRunsAsync(
///             new RunEventsQuery { RunIds = runIds, CustomTypes = ["contoso.content.summary"] },
///             cancellationToken);
///
///         // Each run's events come in sequence order, so the last one written for a run wins.
///         var summaries = new Dictionary&lt;Guid, string?&gt;();
///
///         foreach (var runEvent in events)
///         {
///             summaries[runEvent.RunId] = runEvent.Payload;
///         }
///
///         return summaries;
///     }
/// }
/// </code>
/// </example>
public sealed record RunEventsQuery
{
    /// <summary>The most runs one query names.</summary>
    public const int MaxRunIds = 100;

    /// <summary>The most custom types one query names.</summary>
    public const int MaxCustomTypes = 32;

    /// <summary>
    /// Gets the runs whose events are read, in the order the result lists them. A run named twice counts once, at its first
    /// place. An empty list reads nothing.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The value is <see langword="null"/> or names more than <see cref="MaxRunIds"/> different runs.
    /// </exception>
    /// <remarks>The list is copied when it is set.</remarks>
    public required IReadOnlyList<Guid> RunIds
    {
        get;
        init
        {
            if (value is null)
            {
                throw new ArgumentException("The list of runs must not be null.", nameof(value));
            }

            var distinct = new List<Guid>(Math.Min(value.Count, MaxRunIds));
            var seen = new HashSet<Guid>();

            foreach (var runId in value)
            {
                if (seen.Add(runId))
                {
                    if (distinct.Count == MaxRunIds)
                    {
                        throw new ArgumentException(
                            $"A query names at most {MaxRunIds} different runs.", nameof(value));
                    }

                    distinct.Add(runId);
                }
            }

            field = distinct;
        }
    }

    /// <summary>
    /// Gets the event types to read, or <see langword="null"/> or an empty list for every type.
    /// </summary>
    /// <exception cref="ArgumentException">The list holds a value that is not a defined <see cref="RunEventType"/>.</exception>
    /// <remarks>The list is copied when it is set; a type listed twice counts once.</remarks>
    public IReadOnlyList<RunEventType>? Types
    {
        get;
        init
        {
            if (value is null)
            {
                field = null;
                return;
            }

            var distinct = new List<RunEventType>(value.Count);

            foreach (var type in value)
            {
                if (!Enum.IsDefined(type))
                {
                    throw new ArgumentException($"'{(int)type}' is not a run event type.", nameof(value));
                }

                if (!distinct.Contains(type))
                {
                    distinct.Add(type);
                }
            }

            field = distinct;
        }
    }

    /// <summary>
    /// Gets the custom types to read, or <see langword="null"/> or an empty list for every one. A non-empty list reads only
    /// <see cref="RunEventType.Custom"/> events whose <see cref="RunEvent.CustomType"/> is in it, compared as exact text.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The list holds more than <see cref="MaxCustomTypes"/> values, or a value that is not a valid custom type
    /// (<see cref="RunEventCustomTypes.IsValidType"/>). A type under the reserved <c>tracon.</c> prefix is valid here: it reads
    /// the events Tracon writes.
    /// </exception>
    /// <remarks>The list is copied when it is set.</remarks>
    public IReadOnlyList<string>? CustomTypes
    {
        get;
        init
        {
            if (value is null)
            {
                field = null;
                return;
            }

            var distinct = new List<string>(value.Count);

            foreach (var customType in value)
            {
                if (!RunEventCustomTypes.IsValidType(customType))
                {
                    throw new ArgumentException(
                        "A custom type is 1-128 characters: lowercase ASCII letters, digits, '.', '_' or '-', starting with a letter or a digit.",
                        nameof(value));
                }

                if (!distinct.Contains(customType, StringComparer.Ordinal))
                {
                    distinct.Add(customType);
                }
            }

            if (distinct.Count > MaxCustomTypes)
            {
                throw new ArgumentException($"A query names at most {MaxCustomTypes} custom types.", nameof(value));
            }

            field = distinct;
        }
    }

    /// <summary>Tells whether <paramref name="runEvent"/> passes the type filters of this query.</summary>
    /// <param name="runEvent">An event of one of the runs.</param>
    /// <returns><see langword="true"/> when the event is part of the answer.</returns>
    public bool Matches(RunEvent runEvent)
    {
        ArgumentNullException.ThrowIfNull(runEvent);

        return (Types is not { Count: > 0 } types || types.Contains(runEvent.Type))
               && (CustomTypes is not { Count: > 0 } customTypes
                   || (runEvent.CustomType is { } customType && customTypes.Contains(customType, StringComparer.Ordinal)));
    }
}
