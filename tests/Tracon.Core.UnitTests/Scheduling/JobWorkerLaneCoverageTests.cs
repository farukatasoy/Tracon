namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// Which lanes the job worker of a process leases, from the scheduling settings alone: the same answer the worker's own
/// passes give, so a warning that names an unserved lane is right.
/// </summary>
public sealed class JobWorkerLaneCoverageTests
{
    [Fact]
    public void A_worker_with_no_lane_settings_serves_every_lane()
    {
        var options = new TraconSchedulingOptions();

        JobWorkerLaneCoverage.Serves(options, JobLanes.Default).ShouldBeTrue();
        JobWorkerLaneCoverage.Serves(options, "media-generation").ShouldBeTrue();
    }

    [Fact]
    public void A_worker_with_a_per_lane_budget_serves_the_default_lane_and_the_budgeted_lanes_only()
    {
        var options = new TraconSchedulingOptions();
        options.MaxConcurrentJobsPerLane["media-generation"] = 1;

        JobWorkerLaneCoverage.Serves(options, JobLanes.Default).ShouldBeTrue();
        JobWorkerLaneCoverage.Serves(options, "media-generation").ShouldBeTrue();
        JobWorkerLaneCoverage.Serves(options, "pipeline").ShouldBeFalse("a lane nobody budgeted is not leased once a budget exists");
    }

    [Fact]
    public void A_worker_with_a_lane_list_serves_the_listed_lanes_and_a_budgeted_lane_outside_the_list_is_not_served()
    {
        var options = new TraconSchedulingOptions { Lanes = ["pipeline"] };
        options.MaxConcurrentJobsPerLane["media-generation"] = 1;

        JobWorkerLaneCoverage.Serves(options, "pipeline").ShouldBeTrue();
        JobWorkerLaneCoverage.Serves(options, "media-generation").ShouldBeFalse("the budget is skipped when the lane is not subscribed");
        JobWorkerLaneCoverage.Serves(options, JobLanes.Default).ShouldBeFalse();
    }
}
