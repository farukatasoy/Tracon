namespace Tracon.Core.UnitTests.Knowledge;

public sealed class TextChunkerTests
{
    [Fact]
    public void Empty_text_returns_an_empty_list()
    {
        TextChunker.Split(string.Empty, 100, 10).ShouldBeEmpty();
    }

    [Fact]
    public void Short_text_returns_a_single_chunk()
    {
        var chunks = TextChunker.Split("hello world", 100, 10);

        chunks.ShouldHaveSingleItem().ShouldBe("hello world");
    }

    [Fact]
    public void Long_text_is_split_into_overlapping_chunks()
    {
        var text = new string('a', 25);

        var chunks = TextChunker.Split(text, chunkSize: 10, chunkOverlap: 3);

        chunks.Count.ShouldBeGreaterThan(1);

        // Every chunk (except the last) is exactly chunkSize long; chunks
        // advance by the step (chunkSize - chunkOverlap) and no character is lost.
        var reconstructed = string.Concat(chunks.Select(static (c, i) => i == 0 ? c : c[3..]));
        reconstructed.ShouldBe(text);
    }

    [Fact]
    public void No_character_is_lost_at_the_boundary()
    {
        var text = string.Concat(Enumerable.Range(0, 37).Select(static i => (char)('a' + (i % 26))));

        var chunks = TextChunker.Split(text, chunkSize: 12, chunkOverlap: 4);

        chunks[^1].ShouldEndWith(text[^1].ToString());

        // The total unique covered character count must span the entire text.
        var coveredEnd = 0;
        var step = 12 - 4;

        for (var i = 0; i < chunks.Count; i++)
        {
            var start = i * step;
            coveredEnd = Math.Max(coveredEnd, start + chunks[i].Length);
        }

        coveredEnd.ShouldBe(text.Length);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    public void Invalid_chunkSize_fails(int chunkSize, int overlap)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => TextChunker.Split("x", chunkSize, overlap));
    }

    [Fact]
    public void Overlap_equal_to_or_greater_than_chunkSize_fails()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => TextChunker.Split("x", chunkSize: 10, chunkOverlap: 10));
        Should.Throw<ArgumentOutOfRangeException>(() => TextChunker.Split("x", chunkSize: 10, chunkOverlap: 11));
    }

    [Fact]
    public void Token_chunks_stay_within_the_limit_and_are_slices_that_cover_the_text()
    {
        var text = MultilingualAndEmojiText();

        var chunks = TextChunker.Split(text, chunkSize: 24, chunkOverlap: 6, KnowledgeChunkUnit.Tokens);

        chunks.Count.ShouldBeGreaterThan(3);
        chunks.ShouldAllBe(chunk => Tokens(chunk) <= 24);
        chunks.ShouldAllBe(chunk => !HasLoneSurrogate(chunk));
        AssertCovers(text, chunks, static shared => Tokens(shared) <= 6);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(7, 3)]
    public void Token_chunks_of_a_tiny_limit_still_move_forward_and_never_cut_a_surrogate_pair(int chunkSize, int chunkOverlap)
    {
        var text = "a😀👨‍👩‍👧 café naïve 𠀋𠀋 ok";

        var chunks = TextChunker.Split(text, chunkSize, chunkOverlap, KnowledgeChunkUnit.Tokens);

        chunks.ShouldAllBe(chunk => chunk.Length > 0 && !HasLoneSurrogate(chunk));
        AssertCovers(text, chunks, shared => Tokens(shared) <= chunkOverlap);

        // A chunk larger than the limit holds one character that alone needs more tokens than the limit.
        chunks.ShouldAllBe(chunk => Tokens(chunk) <= chunkSize || new System.Globalization.StringInfo(chunk).LengthInTextElements == 1 || chunk.EnumerateRunes().Count() == 1);
    }

    [Fact]
    public void Token_chunks_of_a_long_run_without_spaces_stay_within_the_limit()
    {
        var text = string.Concat(Enumerable.Range(0, 1500).Select(static i => i.ToString("x", System.Globalization.CultureInfo.InvariantCulture)))
            + new string(' ', 5000)
            + string.Concat(Enumerable.Range(0, 400).Select(static i => "QmFzZTY0" + i.ToString("D3", System.Globalization.CultureInfo.InvariantCulture)));

        var chunks = TextChunker.Split(text, chunkSize: 200, chunkOverlap: 20, KnowledgeChunkUnit.Tokens);

        chunks.ShouldAllBe(chunk => Tokens(chunk) <= 200);
        AssertCovers(text, chunks, static shared => Tokens(shared) <= 20);
    }

    [Fact]
    public void Token_chunking_is_the_same_on_many_threads()
    {
        var text = MultilingualAndEmojiText();
        var expected = TextChunker.Split(text, 16, 4, KnowledgeChunkUnit.Tokens);

        var results = new IReadOnlyList<string>[64];
        Parallel.For(0, results.Length, i => results[i] = TextChunker.Split(text, 16, 4, KnowledgeChunkUnit.Tokens));

        results.ShouldAllBe(result => result.SequenceEqual(expected));
    }

    [Fact]
    public void Headings_cut_the_text_and_no_chunk_spans_two_sections()
    {
        var text = "Intro line.\n# First\nbody of the first section\n## Second ##\r\nbody of the second section\r\n###### Six\nlast";

        var chunks = TextChunker.Split(text, chunkSize: 1000, chunkOverlap: 100, splitOnMarkdownHeadings: true);

        chunks.ShouldBe(
        [
            "Intro line.\n",
            "# First\nbody of the first section\n",
            "## Second ##\r\nbody of the second section\r\n",
            "###### Six\nlast",
        ]);
    }

    [Fact]
    public void A_long_section_is_split_inside_its_own_bounds()
    {
        var first = "# First\n" + new string('a', 25);
        var second = "\n# Second\n" + new string('b', 25);
        var text = first + second;

        var chunks = TextChunker.Split(text, chunkSize: 10, chunkOverlap: 4, splitOnMarkdownHeadings: true);

        chunks[0].ShouldStartWith("# First\n");
        chunks.ShouldAllBe(static chunk => !(chunk.Contains('a') && chunk.Contains('b')));
        chunks.Count(static chunk => chunk.StartsWith("# Second", StringComparison.Ordinal)).ShouldBe(1);
        chunks.ShouldAllBe(static chunk => chunk.Length <= 10);
    }

    [Theory]
    [InlineData("```")]
    [InlineData("~~~")]
    [InlineData("````")]
    [InlineData("   ```")]
    public void A_hash_inside_a_fenced_code_block_is_not_a_heading(string fence)
    {
        var text = $"# Real\n{fence}bash\n# a comment\n## another\n{fence}\n# Next\nbody";

        var chunks = TextChunker.Split(text, chunkSize: 1000, chunkOverlap: 0, splitOnMarkdownHeadings: true);

        chunks.ShouldBe([$"# Real\n{fence}bash\n# a comment\n## another\n{fence}\n", "# Next\nbody"]);
    }

    [Theory]
    [InlineData("````\n```\n# inside\n````")]
    [InlineData("```\n~~~\n# inside\n```")]
    [InlineData("```\n``` js\n# inside\n```")]
    public void Only_a_matching_line_closes_a_fenced_code_block(string block)
    {
        var text = $"# Real\n{block}\n# Next";

        TextChunker.Split(text, 1000, 0, splitOnMarkdownHeadings: true).ShouldBe([$"# Real\n{block}\n", "# Next"]);
    }

    /// <summary>A fence opened on a list item or a block quote line is a fence all the same.</summary>
    [Theory]
    [InlineData("- ```bash\n  # not a heading\n  ```")]
    [InlineData("* ```\n  # a comment\n  ```")]
    [InlineData("+ ~~~\n  # a comment\n  ~~~")]
    [InlineData("1. ```\n   # a comment\n   ```")]
    [InlineData("12) ```\n    # a comment\n    ```")]
    [InlineData("- item\n  - ```\n    # a comment\n    ```")]
    [InlineData("- item\n\n    - ```\n      # a comment\n      ```")]
    [InlineData("- - ```\n    # a comment\n    ```")]
    [InlineData("> ```\n> # a comment\n> ```")]
    [InlineData(">```\n># a comment\n>```")]
    [InlineData("> > ```\n> > # a comment\n> > ```")]
    [InlineData("> - ```\n>   # a comment\n>   ```")]
    [InlineData("- > ```\n  > # a comment\n  > ```")]
    public void A_fence_opened_in_a_list_item_or_a_quote_hides_its_hash_lines(string block)
    {
        var text = $"# Real\n{block}\n# Next";

        TextChunker.Split(text, 1000, 0, splitOnMarkdownHeadings: true).ShouldBe([$"# Real\n{block}\n", "# Next"]);
    }

    /// <summary>An unclosed fence in a list item, a block quote or an indented block ends where that ends.</summary>
    [Theory]
    [InlineData("- ```\n  # a comment")]
    [InlineData("1. ```\n   # a comment")]
    [InlineData("> ```\n> # a comment")]
    [InlineData("    ```\n    # an indented code line")]
    public void An_unclosed_fence_ends_with_its_container(string block)
    {
        var text = $"# Real\n{block}\n# Next";

        TextChunker.Split(text, 1000, 0, splitOnMarkdownHeadings: true).ShouldBe([$"# Real\n{block}\n", "# Next"]);
    }

    [Theory]
    [InlineData("#5 bolt is not a heading")]
    [InlineData("    # an indented code line")]
    [InlineData("####### seven marks")]
    [InlineData("text # in the middle")]
    public void A_line_that_is_not_a_heading_does_not_cut(string line)
    {
        var text = $"# Real\n{line}\nbody";

        TextChunker.Split(text, 1000, 0, splitOnMarkdownHeadings: true).ShouldHaveSingleItem().ShouldBe(text);
    }

    [Fact]
    public void An_unclosed_fence_runs_to_the_end()
    {
        var text = "# Real\n```\n# comment\n# another";

        TextChunker.Split(text, 1000, 0, splitOnMarkdownHeadings: true).ShouldHaveSingleItem().ShouldBe(text);
    }

    [Fact]
    public void Blank_lines_before_the_first_heading_make_no_chunk()
    {
        TextChunker.Split("\n\n  \n# Title\nbody", 1000, 0, splitOnMarkdownHeadings: true)
            .ShouldHaveSingleItem().ShouldBe("# Title\nbody");

        TextChunker.Split("no heading at all", 1000, 0, splitOnMarkdownHeadings: true)
            .ShouldHaveSingleItem().ShouldBe("no heading at all");

        TextChunker.Split(string.Empty, 1000, 0, splitOnMarkdownHeadings: true).ShouldBeEmpty();
    }

    [Fact]
    public void Headings_and_tokens_combine()
    {
        var text = "# First\n" + string.Join(' ', Enumerable.Repeat("return request", 40)) + "\n# Second\n" + MultilingualAndEmojiText();

        var chunks = TextChunker.Split(text, 20, 5, KnowledgeChunkUnit.Tokens, splitOnMarkdownHeadings: true);

        chunks.ShouldAllBe(chunk => Tokens(chunk) <= 20);
        chunks.Count(static chunk => chunk.StartsWith("# Second", StringComparison.Ordinal)).ShouldBe(1);
        chunks.ShouldAllBe(static chunk => !(chunk.Contains("return request", StringComparison.Ordinal) && chunk.Contains("Second", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_character_boundary_at_an_emoji_keeps_it_whole()
    {
        var text = new string('a', 999) + "\U0001F600" + new string('b', 10);

        var chunks = TextChunker.Split(text, chunkSize: 1000, chunkOverlap: 100);

        chunks.ShouldBe([new string('a', 999), new string('a', 100) + "\U0001F600" + new string('b', 10)]);
    }

    /// <summary>
    /// Keeping a surrogate pair whole changes the output only where the loop used before cut one in half -- a chunk a
    /// store could not write and an embedding provider read as a replacement character.
    /// </summary>
    [Fact]
    public void Character_chunks_change_only_where_the_earlier_loop_cut_a_pair()
    {
        string[] alphabet = ["a", "b", "c", "d", "e", "f", " ", "\u00e9", "\U0001F600", "\U0002000B", "\n"];
        var random = new Random(51);
        var unchanged = 0;
        var changed = 0;

        for (var round = 0; round < 5000; round++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(0, 60)).Select(_ => alphabet[random.Next(alphabet.Length)]));
            var size = random.Next(1, 12);
            var overlap = random.Next(0, size);

            var before = EarlierCharacterSplit(text, size, overlap);
            var after = TextChunker.Split(text, size, overlap);

            if (before.All(static chunk => !HasLoneSurrogate(chunk)))
            {
                after.ShouldBe(before, $"'{text}' {size}/{overlap}");
                unchanged++;
                continue;
            }

            after.ShouldAllBe(static chunk => chunk.Length > 0 && !HasLoneSurrogate(chunk));
            after.ShouldAllBe(chunk => chunk.Length <= size || chunk.EnumerateRunes().Count() == 1);
            AssertCovers(text, after, shared => shared.Length <= overlap);
            changed++;
        }

        unchanged.ShouldBeGreaterThan(1000);
        changed.ShouldBeGreaterThan(1000);
    }

    [Theory]
    [InlineData(KnowledgeChunkUnit.Characters)]
    [InlineData(KnowledgeChunkUnit.Tokens)]
    public void No_unit_cuts_a_pair_next_to_headings(KnowledgeChunkUnit unit)
    {
        string[] alphabet = ["a", " ", "\U0001F600", "\U0002000B", "\n", "\n# ", "```\n"];
        var random = new Random(52);

        for (var round = 0; round < 500; round++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(0, 60)).Select(_ => alphabet[random.Next(alphabet.Length)]));
            var size = random.Next(1, 12);

            TextChunker.Split(text, size, random.Next(0, size), unit, splitOnMarkdownHeadings: true)
                .ShouldAllBe(static chunk => !HasLoneSurrogate(chunk));
        }
    }

    // The character loop as it was before pairs were kept whole: the reference for "unchanged".
    private static List<string> EarlierCharacterSplit(string text, int chunkSize, int chunkOverlap)
    {
        var chunks = new List<string>();

        for (var start = 0; start < text.Length; start += chunkSize - chunkOverlap)
        {
            var length = Math.Min(chunkSize, text.Length - start);
            chunks.Add(text.Substring(start, length));

            if (start + length >= text.Length)
            {
                break;
            }
        }

        return chunks;
    }

    private static int Tokens(string text)
        => Microsoft.ML.Tokenizers.TiktokenTokenizer.CreateForModel("gpt-4o").CountTokens(text);

    private static string MultilingualAndEmojiText()
        => string.Join(
            ' ',
            Enumerable.Range(0, 60).Select(static i => (i % 5) switch
            {
                0 => "A refund takes five business days.",
                1 => "Reset the password: settings → security 😀.",
                2 => "When error code ERR-9042 appears, write to the support team 👨‍👩‍👧.",
                3 => "A student discount needs a café card and a signature 𠀋.",
                _ => "Un changement d'adresse prend effet le mois suivant, à très bientôt.\n",
            }));

    private static bool HasLoneSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return true;
                }

                i++;
            }
            else if (char.IsLowSurrogate(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Every chunk is a slice of the source, the slices cover it in order without a gap, and two neighbours share at
    /// most what <paramref name="sharesAtMost"/> accepts.
    /// </summary>
    /// <remarks>
    /// The chunker returns text, not offsets, and a repeated run matches at many places: every position a chunk could
    /// stand at is kept, and one consistent path to the end must exist.
    /// </remarks>
    private static void AssertCovers(string text, IReadOnlyList<string> chunks, Func<string, bool> sharesAtMost)
    {
        // Every (start, end) the chunks read so far can stand for.
        var states = new HashSet<(int Start, int End)> { (-1, 0) };

        foreach (var chunk in chunks)
        {
            var next = new HashSet<(int Start, int End)>();

            foreach (var (start, end) in states)
            {
                for (var candidate = text.IndexOf(chunk, start + 1, StringComparison.Ordinal); candidate >= 0 && candidate <= end;
                    candidate = text.IndexOf(chunk, candidate + 1, StringComparison.Ordinal))
                {
                    if (candidate + chunk.Length > end && (candidate == end || sharesAtMost(text[candidate..end])))
                    {
                        next.Add((candidate, candidate + chunk.Length));
                    }
                }
            }

            next.ShouldNotBeEmpty($"'{chunk}' is not the next slice of '{text}'");
            states = next;
        }

        states.ShouldContain(state => state.End == text.Length, $"the chunks do not reach the end of '{text}'");
    }
}
