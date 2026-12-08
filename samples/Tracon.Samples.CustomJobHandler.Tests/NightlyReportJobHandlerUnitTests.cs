namespace Tracon.Samples.CustomJobHandler.Tests;

/// <summary>
/// Calls the handler directly with a <see cref="JobContext"/> the test builds itself: no worker,
/// no job store, only the delegates the handler reports through.
/// </summary>
public sealed class NightlyReportJobHandlerUnitTests
{
    private static readonly Guid JobId = Guid.NewGuid();

    private static readonly DateTimeOffset Scheduled = new(2026, 1, 5, 2, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Reports_each_pending_item_and_skips_the_ones_a_previous_attempt_finished()
    {
        var reported = new List<JobItemResult>();
        var context = new JobContext
        {
            Job = Job(),
            MaxAttempts = 3,
            Items =
            [
                Item(1, JobItemStatus.Completed),
                Item(2, JobItemStatus.Pending),
                Item(3, JobItemStatus.Pending),
            ],
            ReportItemAsync = (result, _) =>
            {
                reported.Add(result);
                return ValueTask.CompletedTask;
            },
            IsCancelledAsync = _ => ValueTask.FromResult(false),
        };

        await new NightlyReportJobHandler().ExecuteAsync(context, TestContext.Current.CancellationToken);

        reported.Select(static result => result.Seq).ShouldBe([2, 3]);
        reported.ShouldAllBe(static result => result.Status == JobItemStatus.Completed && result.JobId == JobId);
    }

    [Fact]
    public async Task Stops_before_the_next_item_once_the_job_is_cancelled()
    {
        var reported = new List<JobItemResult>();
        var context = new JobContext
        {
            Job = Job(),
            MaxAttempts = 3,
            Items = [Item(1, JobItemStatus.Pending), Item(2, JobItemStatus.Pending)],
            ReportItemAsync = (result, _) =>
            {
                reported.Add(result);
                return ValueTask.CompletedTask;
            },
            IsCancelledAsync = _ => ValueTask.FromResult(reported.Count > 0),
        };

        await new NightlyReportJobHandler().ExecuteAsync(context, TestContext.Current.CancellationToken);

        reported.ShouldHaveSingleItem().Seq.ShouldBe(1);
    }

    private static JobRecord Job() => new()
    {
        Id = JobId,
        TenantId = "contoso",
        HandlerKey = NightlyReportJobHandlerRegistrationExtensions.HandlerKey,
        TargetName = "nightly-report",
        Status = JobStatus.Running,
        ScheduledFor = Scheduled,
        CreatedAt = Scheduled,
    };

    private static JobItemRecord Item(int sequence, JobItemStatus status) => new()
    {
        Id = Guid.NewGuid(),
        JobId = JobId,
        Seq = sequence,
        Input = $"customer-{sequence}",
        Status = status,
    };
}
