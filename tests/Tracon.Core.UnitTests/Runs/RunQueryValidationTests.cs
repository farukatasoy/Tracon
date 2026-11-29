namespace Tracon.Core.UnitTests.Runs;

/// <summary>
/// The limits of the label conditions of <see cref="RunQuery"/> and <see cref="LatestRunQuery"/> are enforced when the
/// query is built, so no store ever receives a condition it cannot answer.
/// </summary>
public sealed class RunQueryValidationTests
{
    [Fact]
    public void A_query_may_list_as_many_label_filters_as_a_run_may_carry_labels()
    {
        var filters = Enumerable.Range(0, RunLabels.MaxCount).Select(static index => new RunLabelFilter { Key = $"k{index}" }).ToList();

        new RunQuery { Labels = filters }.Labels.ShouldNotBeNull().Count.ShouldBe(RunLabels.MaxCount);
    }

    [Fact]
    public void A_query_with_more_label_filters_than_a_run_may_carry_labels_is_refused()
    {
        var filters = Enumerable.Range(0, RunLabels.MaxCount + 1).Select(static index => new RunLabelFilter { Key = $"k{index}" }).ToList();

        var problem = Should.Throw<ArgumentException>(() => new RunQuery { Labels = filters });

        problem.Message.ShouldContain($"{RunLabels.MaxCount + 1} label filters");
        problem.Message.ShouldContain($"{RunLabels.MaxCount} are allowed");
    }

    [Fact]
    public void A_filter_may_list_the_largest_number_of_values()
    {
        var values = Enumerable.Range(0, RunLabelFilter.MaxValues).Select(static index => $"v{index}").ToList();

        new RunLabelFilter { Key = "team", Values = values }.Values.ShouldNotBeNull().Count.ShouldBe(RunLabelFilter.MaxValues);
    }

    [Fact]
    public void A_filter_with_more_values_than_the_limit_is_refused()
    {
        var values = Enumerable.Range(0, RunLabelFilter.MaxValues + 1).Select(static index => $"v{index}").ToList();

        Should.Throw<ArgumentException>(() => new RunLabelFilter { Key = "team", Values = values })
            .Message.ShouldContain($"{RunLabelFilter.MaxValues + 1} values");
    }

    [Fact]
    public void A_key_that_is_empty_blank_or_too_long_is_refused()
    {
        Should.Throw<ArgumentException>(() => new RunLabelFilter { Key = string.Empty });
        Should.Throw<ArgumentException>(() => new RunLabelFilter { Key = "   " });
        Should.Throw<ArgumentException>(() => new RunLabelFilter { Key = new string('k', RunLabels.MaxKeyLength + 1) })
            .Message.ShouldContain($"{RunLabels.MaxKeyLength + 1} characters");

        new RunLabelFilter { Key = new string('k', RunLabels.MaxKeyLength) }.Key.Length.ShouldBe(RunLabels.MaxKeyLength);
    }

    [Fact]
    public void A_value_that_is_null_or_too_long_is_refused_and_an_empty_value_is_not()
    {
        Should.Throw<ArgumentException>(() => new RunLabelFilter { Key = "team", Values = [null!] })
            .Message.ShouldContain("null");
        Should.Throw<ArgumentException>(() => new RunLabelFilter { Key = "team", Values = [new string('v', RunLabels.MaxValueLength + 1)] })
            .Message.ShouldContain($"{RunLabels.MaxValueLength + 1} characters");

        new RunLabelFilter { Key = "team", Values = [string.Empty, new string('v', RunLabels.MaxValueLength)] }
            .Values.ShouldNotBeNull().Count.ShouldBe(2);
    }

    [Fact]
    public void A_list_with_a_null_filter_is_refused_before_a_store_reads_it()
    {
        var problem = Should.Throw<ArgumentException>(() => new RunQuery { Labels = [new RunLabelFilter { Key = "team" }, null!] });

        problem.Message.ShouldContain("null");
    }

    [Fact]
    public void A_filter_keeps_the_values_it_was_given_when_the_callers_list_changes_later()
    {
        var values = new List<string> { "payments" };
        var filter = new RunLabelFilter { Key = "team", Values = values };

        values.Add("billing");

        filter.Values.ShouldBe(["payments"]);
    }

    [Fact]
    public void A_query_keeps_the_filters_it_was_given_when_the_callers_list_changes_later()
    {
        var filters = new List<RunLabelFilter> { new() { Key = "team" } };
        var query = new RunQuery { Labels = filters };

        filters.AddRange(Enumerable.Range(0, 20).Select(static index => new RunLabelFilter { Key = $"k{index}" }));

        query.Labels.ShouldNotBeNull().Count.ShouldBe(1);
    }

    [Fact]
    public void The_message_never_repeats_the_text_it_refuses()
    {
        // The text of a filter is whatever a caller sent over HTTP. It is not echoed back, so a hostile or merely
        // malformed value cannot turn into a log line or a response body of its own.
        var key = "secret-" + new string('k', RunLabels.MaxKeyLength);

        Should.Throw<ArgumentException>(() => new RunLabelFilter { Key = key }).Message.ShouldNotContain("secret-");
    }

    [Fact]
    public void A_latest_run_query_needs_a_valid_key_and_a_bounded_value_list()
    {
        Should.Throw<ArgumentException>(() => new LatestRunQuery { LabelKey = string.Empty });
        Should.Throw<ArgumentException>(() => new LatestRunQuery { LabelKey = new string('k', RunLabels.MaxKeyLength + 1) });
        Should.Throw<ArgumentException>(() => new LatestRunQuery
        {
            LabelKey = "contentId",
            LabelValues = Enumerable.Range(0, RunLabelFilter.MaxValues + 1).Select(static index => $"c-{index}").ToList(),
        });
        Should.Throw<ArgumentException>(() => new LatestRunQuery { LabelKey = "contentId", LabelValues = [new string('v', RunLabels.MaxValueLength + 1)] });

        var accepted = new LatestRunQuery
        {
            LabelKey = new string('k', RunLabels.MaxKeyLength),
            LabelValues = Enumerable.Range(0, RunLabelFilter.MaxValues).Select(static index => $"c-{index}").ToList(),
        };

        accepted.LabelValues.ShouldNotBeNull().Count.ShouldBe(RunLabelFilter.MaxValues);
    }

    [Fact]
    public void A_query_without_filters_is_valid_and_means_no_filter()
    {
        var query = new RunQuery();

        query.Statuses.ShouldBeNull();
        query.Labels.ShouldBeNull();

        new RunQuery { Labels = null, Statuses = null }.Labels.ShouldBeNull();
        new RunQuery { Labels = [], Statuses = [] }.Labels.ShouldNotBeNull().ShouldBeEmpty();
    }
}
