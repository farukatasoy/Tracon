namespace Tracon.Testing.Contracts.Internal;

/// <summary>
/// Builds the long identifiers the contracts write: the ids a model provider, the framework or a workflow port
/// chooses, which reach a store at a length no client of the API picked.
/// </summary>
/// <remarks>
/// The identifier is ASCII, so its length in characters is its length in UTF-16 code units, the unit a column width is
/// counted in. It holds both letter cases, so the case-folded form is another identifier of the same length.
/// </remarks>
internal static class LongIds
{
    /// <summary>The length of an identifier a store holds wherever it runs.</summary>
    public const int HeldEverywhere = 300;

    /// <summary>
    /// The length the contracts use for an identifier over the limit of a store that declares none; such a store writes it.
    /// </summary>
    public const int OverAnyDeclaredLimit = 401;

    /// <summary>Builds an identifier of exactly <paramref name="length"/> characters.</summary>
    /// <param name="start">The start, which tells the identifiers of one case apart.</param>
    /// <param name="length">The length; it must not be shorter than <paramref name="start"/>.</param>
    /// <returns>The identifier.</returns>
    public static string Of(string start, int length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, start.Length);

        var filler = new char[length - start.Length];

        for (var index = 0; index < filler.Length; index++)
        {
            filler[index] = (char)((index % 2 == 0 ? 'a' : 'A') + index % 26);
        }

        return start + new string(filler);
    }
}
