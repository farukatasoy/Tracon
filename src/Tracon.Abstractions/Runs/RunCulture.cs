namespace Tracon;

/// <summary>
/// The culture a run stores (<see cref="RunRecord.Culture"/>): how long it can be, and what is written for a value that
/// is not stored.
/// </summary>
/// <remarks>
/// <para>
/// The text is the caller's, not the entry it selected: a definition that gains a <c>tr-TR</c> entry later is found by
/// a run that carries the text <c>tr-TR</c>, while the pinned version stays the same.
/// </para>
/// <para>
/// A request is refused over the limit at the HTTP input. A value that reaches the recording by another way, such as a
/// job payload written by hand, is left out of the record: recording never fails a run.
/// </para>
/// </remarks>
internal static class RunCulture
{
    /// <summary>
    /// The longest culture a run stores, in UTF-16 code units: the longest culture name .NET accepts, and the width of
    /// the SQL Server column.
    /// </summary>
    public const int MaxLength = 85;

    /// <summary>Gets what a record stores for a requested culture.</summary>
    /// <param name="culture">The requested culture.</param>
    /// <returns>
    /// <paramref name="culture"/> as it is, or <see langword="null"/> when it is empty, blank or longer than
    /// <see cref="MaxLength"/>.
    /// </returns>
    public static string? Recorded(string? culture)
        => string.IsNullOrWhiteSpace(culture) || culture.Length > MaxLength ? null : culture;
}
