using System.Globalization;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// <see cref="CronExpression"/> as a host that writes a schedule from code meets it: public, in the abstractions package,
/// and the only copy of the parser, so the time it gives is the time the worker computes.
/// </summary>
/// <remarks>
/// The parsing and the search are <see cref="CronExpressionTests"/> and <see cref="CronExpressionPropertyTests"/>. A host with
/// no HTTP surface (a migrator, a seed step) has to put a first <see cref="JobSchedule.NextRunAt"/> on a schedule it saves,
/// and that time must be the worker's: a second parser could drift from it.
/// </remarks>
public sealed class CronExpressionPublicSurfaceTests
{
    [Fact]
    public void The_parser_is_a_public_type_of_the_abstractions_package()
    {
        typeof(CronExpression).IsPublic.ShouldBeTrue();
        typeof(CronExpression).Assembly.ShouldBe(typeof(JobSchedule).Assembly);
    }

    [Fact]
    public void The_core_package_has_no_second_copy_of_the_parser()
    {
        typeof(JobWorkerBackgroundService).Assembly.GetTypes()
            .Where(static type => string.Equals(type.Name, nameof(CronExpression), StringComparison.Ordinal))
            .ShouldBeEmpty("the worker and the schedule endpoint must read the one parser, or the first run time could differ from the worker's");
    }

    [Theory]
    [InlineData("2026-11-29T09:00:00Z", "2026-11-29T12:30:00Z")]
    [InlineData("2026-11-29T12:30:00Z", "2026-11-29T18:30:00Z")]
    [InlineData("2026-11-29T18:30:00Z", "2026-11-30T00:30:00Z")]
    [InlineData("2026-11-29T23:59:00Z", "2026-11-30T00:30:00Z")]
    public void The_first_run_of_a_four_times_a_day_schedule_is_the_next_listed_time(string after, string expected)
    {
        var cron = CronExpression.Parse("30 0,6,12,18 * * *");

        cron.GetNextOccurrence(DateTimeOffset.Parse(after, CultureInfo.InvariantCulture), TimeZoneInfo.Utc)
            .ShouldBe(DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_time_zone_moves_the_hours_the_expression_names()
    {
        // 00:30, 06:30, 12:30 and 18:30 in Istanbul (UTC+3, no daylight saving time) are 21:30, 03:30, 09:30 and 15:30 UTC.
        var istanbul = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");
        var cron = CronExpression.Parse("30 0,6,12,18 * * *");

        cron.GetNextOccurrence(new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero), istanbul)
            .ShouldBe(new DateTimeOffset(2026, 11, 29, 9, 30, 0, TimeSpan.Zero));
    }

    [Fact]
    public void A_null_expression_is_refused_without_an_exception()
    {
        CronExpression.TryParse(null, out var result).ShouldBeFalse();
        result.ShouldBeNull();
    }
}
