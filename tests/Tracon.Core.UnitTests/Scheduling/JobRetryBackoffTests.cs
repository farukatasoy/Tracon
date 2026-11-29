using System.Globalization;
using Microsoft.Extensions.Options;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// The wait a job gets after a failed attempt that asked for none: off by default, doubling when on, held at a ceiling, and
/// checked at startup.
/// </summary>
/// <remarks>
/// The worker's half (the wait reaches the store and a delay the handler asks for wins) is
/// <see cref="JobWorkerRetryDelayTests"/>. These cases pin the arithmetic, including the attempt number that would overflow
/// a naive power of two, and the configuration around it.
/// </remarks>
public sealed class JobRetryBackoffTests
{
    [Fact]
    public void With_no_retry_delay_set_there_is_no_wait()
    {
        JobRetryBackoff.DelayAfter(1, new TraconSchedulingOptions()).ShouldBeNull();
        JobRetryBackoff.DelayAfter(7, new TraconSchedulingOptions { MaxRetryDelay = null }).ShouldBeNull();
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(4, 16)]
    [InlineData(5, 32)]
    public void The_wait_after_the_nth_failed_attempt_is_the_retry_delay_times_two_to_the_n_minus_one(int failedAttempt, int expectedSeconds)
    {
        var options = new TraconSchedulingOptions { RetryDelay = TimeSpan.FromSeconds(2) };

        JobRetryBackoff.DelayAfter(failedAttempt, options).ShouldBe(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 5)]
    [InlineData(4, 5)]
    public void The_wait_stops_growing_at_the_ceiling(int failedAttempt, int expectedSeconds)
    {
        var options = new TraconSchedulingOptions { RetryDelay = TimeSpan.FromSeconds(2), MaxRetryDelay = TimeSpan.FromSeconds(5) };

        JobRetryBackoff.DelayAfter(failedAttempt, options).ShouldBe(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public void The_ceiling_is_five_minutes_unless_the_host_sets_one()
    {
        var options = new TraconSchedulingOptions { RetryDelay = TimeSpan.FromSeconds(30) };

        options.MaxRetryDelay.ShouldBe(TimeSpan.FromMinutes(5));
        JobRetryBackoff.DelayAfter(4, options).ShouldBe(TimeSpan.FromMinutes(4));
        JobRetryBackoff.DelayAfter(5, options).ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Theory]
    [InlineData(64)]
    [InlineData(1_000)]
    [InlineData(int.MaxValue)]
    public void An_attempt_number_past_the_range_of_a_power_of_two_gets_the_ceiling_and_does_not_overflow(int failedAttempt)
    {
        var capped = new TraconSchedulingOptions { RetryDelay = TimeSpan.FromSeconds(2), MaxRetryDelay = TimeSpan.FromMinutes(10) };
        var uncapped = new TraconSchedulingOptions { RetryDelay = TimeSpan.FromSeconds(2), MaxRetryDelay = null };

        JobRetryBackoff.DelayAfter(failedAttempt, capped).ShouldBe(TimeSpan.FromMinutes(10));

        // With no ceiling of its own the longest delay a store takes is the ceiling.
        JobRetryBackoff.DelayAfter(failedAttempt, uncapped).ShouldBe(LeaseTimeRange.Maximum);
    }

    [Fact]
    public void A_ceiling_above_what_a_store_takes_is_brought_to_what_a_store_takes()
    {
        var options = new TraconSchedulingOptions { RetryDelay = TimeSpan.FromSeconds(1), MaxRetryDelay = TimeSpan.MaxValue };

        JobRetryBackoff.DelayAfter(int.MaxValue, options).ShouldBe(LeaseTimeRange.Maximum);
    }

    [Fact]
    public void A_value_the_validator_refuses_is_no_wait_if_it_gets_this_far()
    {
        JobRetryBackoff.DelayAfter(3, new TraconSchedulingOptions { RetryDelay = TimeSpan.Zero }).ShouldBeNull();
        JobRetryBackoff.DelayAfter(3, new TraconSchedulingOptions { RetryDelay = TimeSpan.FromSeconds(-1) }).ShouldBeNull();
    }

    [Fact]
    public void The_setting_is_off_by_default_and_a_default_options_object_is_valid()
    {
        var options = new TraconSchedulingOptions();

        options.RetryDelay.ShouldBeNull();
        Validate(options).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void A_retry_delay_and_a_ceiling_at_least_as_long_are_valid()
    {
        Validate(new TraconSchedulingOptions { RetryDelay = TimeSpan.FromSeconds(2), MaxRetryDelay = TimeSpan.FromSeconds(2) }).Succeeded.ShouldBeTrue();
        Validate(new TraconSchedulingOptions { RetryDelay = TimeSpan.FromHours(1), MaxRetryDelay = null }).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    public void A_retry_delay_of_zero_or_less_is_refused_by_name(string text)
    {
        var result = Validate(new TraconSchedulingOptions { RetryDelay = TimeSpan.Parse(text, CultureInfo.InvariantCulture) });

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain(nameof(TraconSchedulingOptions.RetryDelay));
        result.FailureMessage.ShouldContain("greater than zero");
    }

    [Fact]
    public void A_ceiling_of_zero_or_less_is_refused_by_name()
    {
        var result = Validate(new TraconSchedulingOptions { MaxRetryDelay = TimeSpan.Zero });

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain(nameof(TraconSchedulingOptions.MaxRetryDelay));
    }

    [Fact]
    public void A_ceiling_below_the_retry_delay_is_refused_and_the_message_names_the_default()
    {
        var result = Validate(new TraconSchedulingOptions { RetryDelay = TimeSpan.FromSeconds(30), MaxRetryDelay = TimeSpan.FromSeconds(10) });

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain(nameof(TraconSchedulingOptions.MaxRetryDelay));
        result.FailureMessage.ShouldContain("00:00:10");
        result.FailureMessage.ShouldContain("00:00:30");
    }

    [Fact]
    public void A_retry_delay_above_the_default_ceiling_needs_a_ceiling_of_its_own()
    {
        // The default ceiling is five minutes: an hour set alone would be cut to it without a word.
        var result = Validate(new TraconSchedulingOptions { RetryDelay = TimeSpan.FromHours(1) });

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("00:05:00");
    }

    private static ValidateOptionsResult Validate(TraconSchedulingOptions options)
        => new TraconSchedulingOptionsValidator().Validate(null, options);
}
