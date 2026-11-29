using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon.Workflows.UnitTests;

/// <summary>
/// <see cref="TraconWorkflowOptions.LaneByWorkflow"/> is empty by default, is checked at startup, reaches the code that
/// queues a workflow job through the seam <c>UseWorkflows</c> registers, and says once when it sends a workflow to a lane the
/// job worker of the process does not lease.
/// </summary>
public sealed class WorkflowLaneOptionsTests
{
    [Fact]
    public void The_map_is_empty_by_default_and_names_no_lane()
    {
        using var provider = Build();

        provider.GetRequiredService<IStartupValidator>().Validate();

        provider.GetRequiredService<IOptions<TraconWorkflowOptions>>().Value.LaneByWorkflow.ShouldBeEmpty();
        provider.GetRequiredService<IWorkflowLaneSource>().LaneOf("render-episode").ShouldBeNull();
    }

    [Fact]
    public void A_configured_map_reaches_the_seam_by_workflow_name()
    {
        using var provider = Build(
            ("Tracon:Workflows:LaneByWorkflow:render-episode", "media-generation"),
            ("Tracon:Workflows:LaneByWorkflow:check-session", "pipeline"));

        provider.GetRequiredService<IStartupValidator>().Validate();

        var lanes = provider.GetRequiredService<IWorkflowLaneSource>();

        lanes.LaneOf("render-episode").ShouldBe("media-generation");
        lanes.LaneOf("check-session").ShouldBe("pipeline");
        lanes.LaneOf("Render-Episode").ShouldBeNull("names are matched exactly, as a workflow's name is");
    }

    [Theory]
    [InlineData("Media Generation")]
    [InlineData("MEDIA")]
    [InlineData("-media")]
    public void A_lane_that_is_not_a_valid_name_stops_the_host_and_names_the_workflow(string lane)
    {
        using var provider = Build(("Tracon:Workflows:LaneByWorkflow:render-episode", lane));

        var message = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate()).Message;

        message.ShouldContain("LaneByWorkflow['render-episode']");
        message.ShouldContain($"'{lane}'");
        message.ShouldContain("not a valid lane name");
    }

    [Fact]
    public void A_workflow_name_that_is_not_in_the_catalog_is_not_checked_because_a_stored_definition_may_come_later()
    {
        using var provider = Build(("Tracon:Workflows:LaneByWorkflow:saved-later", "media-generation"));

        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    [Fact]
    public void The_map_is_checked_while_the_engine_is_off_because_another_process_reads_the_same_section()
    {
        using var provider = Build(
            ("Tracon:Workflows:Enabled", "false"),
            ("Tracon:Workflows:LaneByWorkflow:render-episode", "Not A Lane"));

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());
    }

    [Fact]
    public async Task A_workflow_sent_to_a_lane_the_worker_does_not_lease_is_named_once_at_startup()
    {
        var logger = new CapturingLogger();
        var check = Warning(
            logger,
            ("render-episode", "media-generation"),
            ("check-session", "pipeline"));

        await check.StartAsync(CancellationToken.None);

        // The default settings lease every lane: nothing to say.
        logger.Warnings.ShouldBeEmpty();

        var scheduling = new TraconSchedulingOptions { Lanes = ["pipeline"] };
        var narrowed = Warning(logger, scheduling, ("render-episode", "media-generation"), ("check-session", "pipeline"));

        await narrowed.StartAsync(CancellationToken.None);

        var warning = logger.Warnings.ShouldHaveSingleItem();

        warning.ShouldContain("render-episode -> media-generation");
        warning.ShouldNotContain("check-session", Case.Sensitive, "a workflow whose lane is served is not named");
        warning.ShouldContain("Tracon:Scheduling:Lanes");
    }

    [Fact]
    public async Task A_process_that_runs_no_worker_says_nothing_because_another_process_serves_its_lanes()
    {
        var logger = new CapturingLogger();
        var scheduling = new TraconSchedulingOptions { RunWorker = false, Lanes = ["pipeline"] };

        await Warning(logger, scheduling, ("render-episode", "media-generation")).StartAsync(CancellationToken.None);

        logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_budgeted_lane_is_served_and_an_unbudgeted_lane_is_not_once_a_budget_exists()
    {
        var logger = new CapturingLogger();
        var scheduling = new TraconSchedulingOptions();
        scheduling.MaxConcurrentJobsPerLane["media-generation"] = 1;

        await Warning(logger, scheduling, ("render-episode", "media-generation"), ("check-session", "pipeline")).StartAsync(CancellationToken.None);

        var warning = logger.Warnings.ShouldHaveSingleItem();

        warning.ShouldContain("check-session -> pipeline");
        warning.ShouldNotContain("render-episode", Case.Sensitive);
    }

    private static WorkflowLaneCoverageWarningService Warning(CapturingLogger logger, params (string Workflow, string Lane)[] map)
        => Warning(logger, new TraconSchedulingOptions(), map);

    private static WorkflowLaneCoverageWarningService Warning(CapturingLogger logger, TraconSchedulingOptions scheduling, params (string Workflow, string Lane)[] map)
    {
        var workflows = new TraconWorkflowOptions();

        foreach (var (workflow, lane) in map)
        {
            workflows.LaneByWorkflow[workflow] = lane;
        }

        return new WorkflowLaneCoverageWarningService(Options.Create(workflows), Options.Create(scheduling), logger);
    }

    private static ServiceProvider Build(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => new KeyValuePair<string, string?>(setting.Key, setting.Value)))
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTracon().UseWorkflows();

        return services.BuildServiceProvider();
    }

    private sealed class CapturingLogger : ILogger<WorkflowLaneCoverageWarningService>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
