namespace Tracon.Core.UnitTests.Runs;

/// <summary>
/// The limits of <see cref="RunEventsQuery"/> are enforced when the query is built, so no store receives a list it cannot
/// answer in one statement.
/// </summary>
public sealed class RunEventsQueryTests
{
    [Fact]
    public void A_query_names_each_run_once_in_the_order_it_first_appears()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        new RunEventsQuery { RunIds = [second, first, second, first] }.RunIds.ShouldBe([second, first]);
    }

    [Fact]
    public void A_query_may_name_the_largest_number_of_runs_and_repeats_do_not_count()
    {
        var runIds = Enumerable.Range(0, RunEventsQuery.MaxRunIds).Select(static _ => Guid.NewGuid()).ToList();

        new RunEventsQuery { RunIds = [.. runIds, .. runIds] }.RunIds.Count.ShouldBe(RunEventsQuery.MaxRunIds);
    }

    [Fact]
    public void A_query_that_names_more_runs_is_refused()
    {
        var runIds = Enumerable.Range(0, RunEventsQuery.MaxRunIds + 1).Select(static _ => Guid.NewGuid()).ToList();

        Should.Throw<ArgumentException>(() => new RunEventsQuery { RunIds = runIds })
            .Message.ShouldContain($"at most {RunEventsQuery.MaxRunIds}");
    }

    [Fact]
    public void A_null_run_list_is_refused()
        => Should.Throw<ArgumentException>(() => new RunEventsQuery { RunIds = null! });

    [Theory]
    [InlineData("Contoso.Summary")]
    [InlineData("")]
    [InlineData(" contoso")]
    [InlineData(null)]
    public void A_custom_type_that_is_not_valid_is_refused(string? customType)
        => Should.Throw<ArgumentException>(() => new RunEventsQuery { RunIds = [], CustomTypes = [customType!] });

    [Fact]
    public void An_event_type_that_is_not_defined_is_refused_and_a_repeat_counts_once()
    {
        Should.Throw<ArgumentException>(() => new RunEventsQuery { RunIds = [], Types = [(RunEventType)9999] });

        new RunEventsQuery { RunIds = [], Types = [RunEventType.Custom, RunEventType.Custom] }.Types.ShouldBe([RunEventType.Custom]);
    }

    [Fact]
    public void A_reserved_custom_type_may_be_read()
        => new RunEventsQuery { RunIds = [], CustomTypes = [RunEventCustomTypes.OutputTruncated] }
            .CustomTypes.ShouldBe([RunEventCustomTypes.OutputTruncated]);

    [Fact]
    public void More_custom_types_than_the_limit_are_refused()
    {
        var customTypes = Enumerable.Range(0, RunEventsQuery.MaxCustomTypes + 1).Select(static index => $"contoso.t{index}").ToList();

        Should.Throw<ArgumentException>(() => new RunEventsQuery { RunIds = [], CustomTypes = customTypes });
    }

    [Fact]
    public void The_two_filters_both_apply()
    {
        var query = new RunEventsQuery { RunIds = [], Types = [RunEventType.Custom], CustomTypes = ["contoso.summary"] };

        query.Matches(Event(RunEventType.Custom, "contoso.summary")).ShouldBeTrue();
        query.Matches(Event(RunEventType.Custom, "contoso.other")).ShouldBeFalse();
        query.Matches(Event(RunEventType.MessageDelta, null)).ShouldBeFalse();
        new RunEventsQuery { RunIds = [] }.Matches(Event(RunEventType.MessageDelta, null)).ShouldBeTrue("no filter reads every event");
    }

    private static RunEvent Event(RunEventType type, string? customType)
        => new()
        {
            RunId = Guid.NewGuid(),
            Sequence = 0,
            Type = type,
            Timestamp = DateTimeOffset.UnixEpoch,
            CustomType = customType,
        };
}
