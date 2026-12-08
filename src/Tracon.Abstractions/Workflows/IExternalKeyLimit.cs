namespace Tracon;

/// <summary>
/// A store that holds the identifiers Tracon hands back to Microsoft Agent Framework in columns of a finite width.
/// </summary>
/// <remarks>
/// <para>
/// The store refuses a longer id with an <see cref="ArgumentException"/> when it writes. A caller that does other work
/// before the write, work that cannot be undone, asks first: the answer gate writes an audit entry and opens a run row
/// before it records an answer, and an answer whose request id the store cannot hold would leave both behind.
/// </para>
/// <para>
/// Internal on purpose: only the SQL stores of this repository implement it. A store that does not implement it is
/// treated as one that holds an id of any length; its own refusal still reaches the caller at the write.
/// </para>
/// </remarks>
internal interface IExternalKeyLimit
{
    /// <summary>Gets the longest identifier, in UTF-16 code units, the store holds; <see cref="int.MaxValue"/> for any.</summary>
    int ExternalKeyLimit { get; }
}
