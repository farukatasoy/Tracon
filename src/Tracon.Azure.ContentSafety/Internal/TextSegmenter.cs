namespace Tracon;

/// <summary>Splits a long text into pieces the service takes, overlapping so a phrase on a boundary is read whole.</summary>
/// <remarks>
/// The overlap is a design choice, not a measured property of the service: it is five percent of a segment, so an
/// instruction of a few sentences that straddles a boundary still arrives whole in one of the two.
/// </remarks>
internal static class TextSegmenter
{
    /// <summary>
    /// The most characters one request takes: 10,000, the limit of both text operations. Counted in UTF-16 code units,
    /// which never undercounts the code points the service counts.
    /// </summary>
    internal const int MaxSegmentLength = 10_000;

    /// <summary>How many characters two neighbouring segments share.</summary>
    internal const int Overlap = 500;

    // How far back a cut looks for white space, so a word is not split in two.
    private const int WordSearch = 200;

    /// <summary>Splits a text into at most <paramref name="maxSegments"/> pieces.</summary>
    /// <returns><see langword="null"/> when the text needs more.</returns>
    public static IReadOnlyList<string>? Split(string text, int maxSegments)
    {
        if (text.Length <= MaxSegmentLength)
        {
            return [text];
        }

        // No text this long fits, so it is not cut up at all.
        if (text.Length > (long)maxSegments * MaxSegmentLength)
        {
            return null;
        }

        var segments = new List<string>();
        var start = 0;

        while (true)
        {
            var end = Math.Min(start + MaxSegmentLength, text.Length);

            if (end < text.Length)
            {
                end = CutPoint(text, end);
            }

            if (segments.Count == maxSegments)
            {
                return null;
            }

            segments.Add(text[start..end]);

            if (end == text.Length)
            {
                return segments;
            }

            start = end - Overlap;

            // Never begin inside a surrogate pair.
            if (char.IsLowSurrogate(text[start]))
            {
                start--;
            }
        }
    }

    private static int CutPoint(string text, int end)
    {
        for (var candidate = end; candidate > end - WordSearch; candidate--)
        {
            if (char.IsWhiteSpace(text[candidate - 1]))
            {
                return candidate;
            }
        }

        return char.IsHighSurrogate(text[end - 1]) ? end - 1 : end;
    }
}
