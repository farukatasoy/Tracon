namespace Tracon.Azure.ContentSafety.UnitTests;

/// <summary>A long text is cut into pieces that overlap, never past the cap and never inside a surrogate pair.</summary>
public sealed class TextSegmenterTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(10_000)]
    public void A_text_within_the_limit_is_one_segment(int length)
    {
        var text = new string('a', length);

        TextSegmenter.Split(text, 1).ShouldNotBeNull().ShouldHaveSingleItem().ShouldBeSameAs(text);
    }

    [Fact]
    public void One_character_over_the_limit_makes_two_overlapping_segments()
    {
        var text = Words(10_001);

        var segments = TextSegmenter.Split(text, 2).ShouldNotBeNull();

        segments.Count.ShouldBe(2);
        segments.ShouldAllBe(static segment => segment.Length <= TextSegmenter.MaxSegmentLength);
        text.ShouldStartWith(segments[0]);
        text.ShouldEndWith(segments[1]);
        var shared = segments[0].Length + segments[1].Length - text.Length;
        shared.ShouldBe(TextSegmenter.Overlap);
    }

    [Fact]
    public void Every_character_is_in_a_segment()
    {
        var text = Words(123_456);

        var segments = TextSegmenter.Split(text, 100).ShouldNotBeNull();

        var covered = 0;
        var cursor = 0;

        foreach (var segment in segments)
        {
            var at = text.IndexOf(segment, Math.Max(0, cursor - TextSegmenter.MaxSegmentLength), StringComparison.Ordinal);
            at.ShouldBeInRange(0, covered);
            covered = Math.Max(covered, at + segment.Length);
            cursor = covered;
        }

        covered.ShouldBe(text.Length);
    }

    [Fact]
    public void A_cut_does_not_split_a_surrogate_pair()
    {
        // Emoji are two code units each and there is no white space to cut at.
        var text = "a" + string.Concat(Enumerable.Repeat("😀", 15_000));

        var segments = TextSegmenter.Split(text, 10).ShouldNotBeNull();

        segments.ShouldAllBe(static segment => !char.IsLowSurrogate(segment[0]) && !char.IsHighSurrogate(segment.Last()));
    }

    [Fact]
    public void A_text_that_needs_more_segments_than_the_cap_is_refused()
    {
        TextSegmenter.Split(new string('a', 19_500), 2).ShouldNotBeNull().Count.ShouldBe(2);
        TextSegmenter.Split(new string('a', 19_501), 2).ShouldBeNull();
        TextSegmenter.Split(new string('a', 20_001), 2).ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_default_cap_takes_a_tool_result_of_the_default_output_budget(bool words)
    {
        const int DefaultToolOutputBytes = 1024 * 1024;
        var text = words ? Words(DefaultToolOutputBytes) : new string('a', DefaultToolOutputBytes);
        new TraconToolOptions().DefaultMaxOutputBytes.ShouldBe(DefaultToolOutputBytes);

        TextSegmenter.Split(text, new AzureContentSafetyOptions().MaxSegmentsPerText).ShouldNotBeNull();
    }

    private static string Words(int length)
    {
        // Words of up to 20 characters, so a cut looks back for white space.
        var builder = new System.Text.StringBuilder(length);
        var random = new Random(1);

        while (builder.Length < length)
        {
            builder.Append('w', random.Next(1, 20)).Append(' ');
        }

        return builder.ToString(0, length);
    }
}
