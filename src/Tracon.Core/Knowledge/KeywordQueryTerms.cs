using System.Text;

namespace Tracon;

/// <summary>Chooses the words of a query that the keyword leg of a hybrid search looks for.</summary>
/// <remarks>
/// <para>
/// The text search of the store, not this class, decides how each word is read. The PostgreSQL store sends every word to
/// <c>phraseto_tsquery</c>, which never fails on any input, and joins the words with OR; a <c>VectorData</c> connector
/// gets the words as its keywords. This class only splits the query at white space and at punctuation that never belongs
/// to a code, so a suffix after an apostrophe (<c>ERR-9042'yi</c>) does not become part of the code.
/// </para>
/// <para>
/// A word with a digit is taken for a code or a number. When the query has such words, only they are searched for:
/// <c>ts_rank</c> has no inverse document frequency, so the common words of a sentence would outrank the one rare
/// code it asks about, and the vector leg already covers what the sentence means.
/// </para>
/// </remarks>
internal static class KeywordQueryTerms
{
    /// <summary>The most words one search looks for; a longer query keeps the first ones.</summary>
    private const int MaxTerms = 32;

    /// <summary>The longest word searched for. A code is far shorter; a longer run is noise to the parser.</summary>
    private const int MaxTermLength = 128;

    private static readonly System.Buffers.SearchValues<char> Separators =
        System.Buffers.SearchValues.Create(" \t\r\n\f\v ,;()[]{}<>\"'‘’“”«»?!=|&*`");

    /// <summary>The words the keyword leg looks for, or none when the query holds no word.</summary>
    /// <param name="queryText">The query as the caller wrote it.</param>
    /// <returns>Distinct words in the order they appear.</returns>
    public static string[] From(string queryText)
    {
        ArgumentNullException.ThrowIfNull(queryText);

        var words = new List<string>();
        var codes = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rest = queryText.AsSpan();

        while (!rest.IsEmpty && codes.Count < MaxTerms)
        {
            var end = rest.IndexOfAny(Separators);
            var word = end < 0 ? rest : rest[..end];
            rest = end < 0 ? default : rest[(end + 1)..];

            if (word.Length is 0 or > MaxTermLength || !HasLetterOrDigit(word, out var hasDigit))
            {
                continue;
            }

            var text = Encodable(word);

            if (!seen.Add(text))
            {
                continue;
            }

            if (hasDigit)
            {
                codes.Add(text);
            }
            else if (words.Count < MaxTerms)
            {
                words.Add(text);
            }
        }

        return codes.Count > 0 ? [.. codes] : [.. words];
    }

    private static bool HasLetterOrDigit(ReadOnlySpan<char> word, out bool hasDigit)
    {
        var found = false;
        hasDigit = false;

        foreach (var rune in word.EnumerateRunes())
        {
            hasDigit |= Rune.IsDigit(rune);
            found |= Rune.IsLetterOrDigit(rune);
        }

        return found;
    }

    /// <summary>A word a database can hold: no lone surrogate half, and U+FFFD where U+0000 stood.</summary>
    private static string Encodable(ReadOnlySpan<char> word)
        => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(word.ToString())).Replace('\0', '\uFFFD');
}
