namespace Tracon;

/// <summary>
/// Splits uploaded text into overlapping chunks, by characters or by tokens, optionally cutting
/// at Markdown headings first.
/// </summary>
/// <remarks>
/// <para>
/// Every chunk is a slice of the source text: nothing is normalized, rewritten or prefixed.
/// Splitting by meaning is outside the library boundary; consumers can send their own chunks.
/// </para>
/// </remarks>
internal static class TextChunker
{
    /// <summary>A first guess of the characters one token covers, used only to size the window the tokenizer reads.</summary>
    private const int WindowCharactersPerToken = 8;

    /// <summary>Splits text into chunks with overlap.</summary>
    /// <param name="text">The text to split.</param>
    /// <param name="chunkSize">The longest chunk, in <paramref name="unit"/>. It must be positive.</param>
    /// <param name="chunkOverlap">
    /// The overlap between consecutive chunks, in <paramref name="unit"/>. It must be less
    /// than <paramref name="chunkSize"/>; otherwise, the method cannot progress.
    /// </param>
    /// <param name="unit">The unit <paramref name="chunkSize"/> and <paramref name="chunkOverlap"/> are counted in.</param>
    /// <param name="splitOnMarkdownHeadings">
    /// Whether to cut at Markdown headings first. Each section is split on its own, so no chunk spans two sections.
    /// </param>
    /// <returns>The chunk text in order, or an empty list for empty text.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="chunkSize"/> is zero or negative, or <paramref name="chunkOverlap"/>
    /// is negative or greater than or equal to <paramref name="chunkSize"/>.
    /// </exception>
    public static IReadOnlyList<string> Split(
        string text,
        int chunkSize,
        int chunkOverlap,
        KnowledgeChunkUnit unit = KnowledgeChunkUnit.Characters,
        bool splitOnMarkdownHeadings = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(chunkSize, 0);
        ArgumentOutOfRangeException.ThrowIfNegative(chunkOverlap);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(chunkOverlap, chunkSize);

        if (text.Length == 0)
        {
            return [];
        }

        var chunks = new List<string>();

        if (!splitOnMarkdownHeadings)
        {
            SplitSection(text, chunkSize, chunkOverlap, unit, chunks);
            return chunks;
        }

        foreach (var (start, length) in MarkdownSections(text))
        {
            SplitSection(text.Substring(start, length), chunkSize, chunkOverlap, unit, chunks);
        }

        return chunks;
    }

    private static void SplitSection(
        string section,
        int chunkSize,
        int chunkOverlap,
        KnowledgeChunkUnit unit,
        List<string> chunks)
    {
        if (unit == KnowledgeChunkUnit.Tokens)
        {
            SplitByTokens(section, chunkSize, chunkOverlap, chunks);
        }
        else
        {
            SplitByCharacters(section, chunkSize, chunkOverlap, chunks);
        }
    }

    /// <remarks>
    /// Chunks start every <c>chunkSize - chunkOverlap</c> characters. A boundary that would fall between the two halves
    /// of a surrogate pair moves so the pair stays whole: a chunk ends before the pair (or holds it alone when
    /// <paramref name="chunkSize"/> is 1), and an overlap starts after it. Half a pair is not text: a store cannot
    /// write it, and an embedding provider reads it as a replacement character.
    /// </remarks>
    private static void SplitByCharacters(string text, int chunkSize, int chunkOverlap, List<string> chunks)
    {
        var start = 0;
        var covered = 0;

        while (covered < text.Length)
        {
            var end = BeforePair(text, start + Math.Min(chunkSize, text.Length - start));

            if (end <= start)
            {
                end = start + RuneLength(text, start);
            }

            if (end <= covered)
            {
                // The overlap left no room for a new character: start where the last chunk ended.
                start = covered;
                continue;
            }

            chunks.Add(text[start..end]);
            covered = end;

            var next = AfterPair(text, end - chunkOverlap);
            start = next > start ? next : start + RuneLength(text, start);
        }
    }

    /// <remarks>
    /// Token counts come from the estimator's <c>o200k_base</c> tokenizer. A boundary never falls between the two
    /// halves of a surrogate pair, and each chunk adds at least one character, so a single character that alone needs
    /// more tokens than <paramref name="chunkSize"/> is still written whole.
    /// </remarks>
    private static void SplitByTokens(string text, int chunkSize, int chunkOverlap, List<string> chunks)
    {
        var start = 0;
        var covered = 0;

        while (covered < text.Length)
        {
            var end = LongestPrefix(text, start, chunkSize);

            if (end <= covered)
            {
                // The overlap left no room for a new character: start where the last chunk ended.
                start = covered;
                continue;
            }

            chunks.Add(text[start..end]);
            covered = end;

            if (covered >= text.Length)
            {
                break;
            }

            start = chunkOverlap == 0 ? end : OverlapStart(text, start, end, chunkOverlap);
        }
    }

    /// <summary>The end of the longest slice from <paramref name="start"/> that holds at most <paramref name="limit"/> tokens.</summary>
    private static int LongestPrefix(string text, int start, int limit)
    {
        var tokenizer = ContextWindowEstimator.Tokenizer;
        var remaining = text.Length - start;

        // The tokenizer reads a bounded window, not the whole rest of the document, so a long document is split in
        // linear time. The window grows when the limit reaches past it (long runs of one character make long tokens).
        var window = (int)Math.Min((long)limit * WindowCharactersPerToken, remaining);

        while (true)
        {
            var length = AfterPair(text, start + window) - start;
            var index = tokenizer.GetIndexByTokenCount(
                text.AsSpan(start, length), limit, out _, out _, considerPreTokenization: true, considerNormalization: false);

            if (index < length || length >= remaining)
            {
                return Fit(text, start, start + index, limit);
            }

            window = (int)Math.Min((long)window * 2, remaining);
        }
    }

    /// <summary>Moves <paramref name="end"/> back until the slice is counted within the limit and cuts no pair.</summary>
    private static int Fit(string text, int start, int end, int limit)
    {
        end = BeforePair(text, end);

        while (end > start && CountTokens(text.AsSpan(start, end - start)) > limit)
        {
            end = BeforePair(text, end - 1);
        }

        return end > start ? end : start + RuneLength(text, start);
    }

    /// <summary>Where the next chunk starts so that it repeats at most <paramref name="overlap"/> tokens of the last one.</summary>
    private static int OverlapStart(string text, int start, int end, int overlap)
    {
        var fromEnd = ContextWindowEstimator.Tokenizer.GetIndexByTokenCountFromEnd(
            text.AsSpan(start, end - start), overlap, out _, out _, considerPreTokenization: true, considerNormalization: false);

        var next = AfterPair(text, start + fromEnd);
        next = Math.Max(next, start + RuneLength(text, start));

        // A suffix read on its own can count one token more than it did inside the chunk.
        while (next < end && CountTokens(text.AsSpan(next, end - next)) > overlap)
        {
            next += RuneLength(text, next);
        }

        return next;
    }

    private static int CountTokens(ReadOnlySpan<char> text)
        => ContextWindowEstimator.Tokenizer.CountTokens(text, considerPreTokenization: true, considerNormalization: false);

    private static bool InsidePair(string text, int index)
        => index > 0 && index < text.Length && char.IsLowSurrogate(text[index]) && char.IsHighSurrogate(text[index - 1]);

    private static int BeforePair(string text, int index) => InsidePair(text, index) ? index - 1 : index;

    private static int AfterPair(string text, int index) => InsidePair(text, index) ? index + 1 : index;

    private static int RuneLength(string text, int index)
        => char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;

    /// <summary>
    /// The sections an ATX heading outside a fenced code block starts. Text before the first heading is a section of
    /// its own, unless it is blank.
    /// </summary>
    private static List<(int Start, int Length)> MarkdownSections(string text)
    {
        var headings = new List<int>();
        var fence = default((char Mark, int Length));
        var position = 0;

        while (position < text.Length)
        {
            var newline = text.AsSpan(position).IndexOfAny('\r', '\n');
            var lineEnd = newline < 0 ? text.Length : position + newline;
            var line = text.AsSpan(position, lineEnd - position);

            var indent = 0;

            while (indent < line.Length && indent <= 3 && line[indent] == ' ')
            {
                indent++;
            }

            if (indent <= 3)
            {
                var rest = line[indent..];

                if (fence.Length > 0)
                {
                    if (ClosesFence(rest, fence))
                    {
                        fence = default;
                    }
                }
                else if (TryOpenFence(rest, out var opened))
                {
                    fence = opened;
                }
                else if (IsHeading(rest))
                {
                    headings.Add(position);
                }
            }

            position = lineEnd;

            if (position < text.Length)
            {
                position += text[position] == '\r' && position + 1 < text.Length && text[position + 1] == '\n' ? 2 : 1;
            }
        }

        var sections = new List<(int Start, int Length)>(headings.Count + 1);
        var start = 0;

        foreach (var heading in headings)
        {
            if (heading == 0)
            {
                continue;
            }

            if (start > 0 || !text.AsSpan(0, heading).IsWhiteSpace())
            {
                sections.Add((start, heading - start));
            }

            start = heading;
        }

        sections.Add((start, text.Length - start));

        return sections;
    }

    private static int MarkRun(ReadOnlySpan<char> line, char mark)
    {
        var count = 0;

        while (count < line.Length && line[count] == mark)
        {
            count++;
        }

        return count;
    }

    private static bool TryOpenFence(ReadOnlySpan<char> line, out (char Mark, int Length) fence)
    {
        fence = default;

        if (line.IsEmpty || line[0] is not ('`' or '~'))
        {
            return false;
        }

        var run = MarkRun(line, line[0]);

        // A backtick fence cannot carry a backtick in its info string: that line is inline code.
        if (run < 3 || (line[0] == '`' && line[run..].Contains('`')))
        {
            return false;
        }

        fence = (line[0], run);
        return true;
    }

    private static bool ClosesFence(ReadOnlySpan<char> line, (char Mark, int Length) fence)
    {
        var run = MarkRun(line, fence.Mark);
        return run >= fence.Length && line[run..].IsWhiteSpace();
    }

    private static bool IsHeading(ReadOnlySpan<char> line)
    {
        var run = MarkRun(line, '#');
        return run is >= 1 and <= 6 && (run == line.Length || line[run] is ' ' or '\t');
    }
}
