using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Workflows.UnitTests;

/// <summary>
/// <see cref="TraconWorkflowOptions.MaxConcurrentRunsPerTenant"/> is off by default, is a share of
/// <see cref="TraconWorkflowOptions.MaxConcurrentRuns"/>, and reaches the job worker through the seam
/// <c>UseWorkflows</c> registers.
/// </summary>
/// <remarks>
/// A value the engine cannot honour is refused at startup: a limit above the shared one limits nothing,
/// and one below one would hold every run of every tenant back for good. The seam cases pin the other
/// half: the worker leases under a ceiling only when the setting is on, over the two handler keys that
/// carry a workflow run.
/// </remarks>
public sealed class WorkflowTenantLimitOptionsTests
{
    [Fact]
    public void The_tenant_limit_is_off_by_default_and_the_worker_leases_with_no_ceiling()
    {
        using var provider = Build();

        provider.GetRequiredService<IStartupValidator>().Validate();

        provider.GetRequiredService<IOptions<TraconWorkflowOptions>>().Value.MaxConcurrentRunsPerTenant.ShouldBeNull();
        provider.GetRequiredService<IJobTenantCapSource>().Current.ShouldBeEmpty();
    }

    [Fact]
    public void A_configured_limit_becomes_a_ceiling_over_both_workflow_handler_keys()
    {
        using var provider = Build(("Tracon:Workflows:MaxConcurrentRunsPerTenant", "2"));

        provider.GetRequiredService<IStartupValidator>().Validate();

        var cap = provider.GetRequiredService<IJobTenantCapSource>().Current.ShouldHaveSingleItem();

        cap.MaxLeasedPerTenant.ShouldBe(2);
        cap.HandlerKeys.ShouldBe([JobHandlerKeys.Workflow, JobHandlerKeys.WorkflowRun], ignoreOrder: true);
    }

    [Fact]
    public void The_limit_may_equal_the_shared_limit()
    {
        using var provider = Build(
            ("Tracon:Workflows:MaxConcurrentRuns", "6"),
            ("Tracon:Workflows:MaxConcurrentRunsPerTenant", "6"));

        provider.GetRequiredService<IStartupValidator>().Validate();

        provider.GetRequiredService<IJobTenantCapSource>().Current.ShouldHaveSingleItem().MaxLeasedPerTenant.ShouldBe(6);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("5")]
    public void A_limit_below_one_or_above_the_shared_limit_fails_at_startup(string value)
    {
        using var provider = Build(
            ("Tracon:Workflows:MaxConcurrentRuns", "4"),
            ("Tracon:Workflows:MaxConcurrentRunsPerTenant", value));

        var message = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate()).Message;

        message.ShouldContain(nameof(TraconWorkflowOptions.MaxConcurrentRunsPerTenant));
        message.ShouldContain(nameof(TraconWorkflowOptions.MaxConcurrentRuns));
    }

    [Fact]
    public void A_value_that_is_not_a_number_fails_at_startup_instead_of_being_ignored()
    {
        using var provider = Build(("Tracon:Workflows:MaxConcurrentRunsPerTenant", "plenty"));

        Should.Throw<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());
    }

    [Fact]
    public void The_engines_ceiling_and_a_scheduling_ceiling_over_other_keys_are_joined_into_one_list()
    {
        // A host that wants both a workflow ceiling and a ceiling over its own handler keys gets both: the engine's
        // keys and the scheduling entry's keys do not overlap, and a job belongs to at most one of them.
        using var provider = Build(
            SchedulingCeiling,
            ("Tracon:Workflows:MaxConcurrentRunsPerTenant", "2"));

        var caps = provider.GetRequiredService<JobTenantBindings>().CapSource.ShouldNotBeNull().Current;

        caps.Count.ShouldBe(2);
        caps[0].HandlerKeys.ShouldBe([JobHandlerKeys.Workflow, JobHandlerKeys.WorkflowRun], ignoreOrder: true);
        caps[0].MaxLeasedPerTenant.ShouldBe(2);
        caps[1].HandlerKeys.ShouldBe([JobHandlerKeys.AgentBatch]);
        caps[1].MaxLeasedPerTenant.ShouldBe(3);
    }

    [Fact]
    public void A_scheduling_ceiling_over_a_key_of_the_engines_ceiling_stops_the_worker_and_names_both_settings()
    {
        using var provider = Build(
            static options => options.TenantCaps.Add(new JobTenantCap { HandlerKeys = [JobHandlerKeys.WorkflowRun], MaxLeasedPerTenant = 3 }),
            ("Tracon:Workflows:MaxConcurrentRunsPerTenant", "2"));

        var message = Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<JobTenantBindings>()).Message;

        message.ShouldContain("Tracon:Scheduling:TenantCaps:0");
        message.ShouldContain("Tracon:Workflows:MaxConcurrentRunsPerTenant");
        message.ShouldContain(JobHandlerKeys.WorkflowRun);
    }

    [Fact]
    public void The_scheduling_ceiling_stands_when_the_engine_has_none()
    {
        using var provider = Build(SchedulingCeiling);

        var cap = provider.GetRequiredService<JobTenantBindings>().CapSource.ShouldNotBeNull().Current.ShouldHaveSingleItem();

        cap.HandlerKeys.ShouldBe([JobHandlerKeys.AgentBatch]);
        cap.MaxLeasedPerTenant.ShouldBe(3);
    }

    [Fact]
    public void With_the_engine_off_the_worker_leases_with_no_ceiling()
    {
        using var provider = Build(
            ("Tracon:Workflows:Enabled", "false"),
            ("Tracon:Workflows:MaxConcurrentRunsPerTenant", "2"));

        provider.GetRequiredService<IJobTenantCapSource>().Current.ShouldBeEmpty();
    }

    private static void SchedulingCeiling(TraconSchedulingOptions options)
        => options.TenantCaps.Add(new JobTenantCap { HandlerKeys = [JobHandlerKeys.AgentBatch], MaxLeasedPerTenant = 3 });

    private static ServiceProvider Build(params (string Key, string Value)[] settings)
        => Build(configureScheduling: null, settings);

    private static ServiceProvider Build(Action<TraconSchedulingOptions>? configureScheduling, params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => new KeyValuePair<string, string?>(setting.Key, setting.Value)))
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTracon().UseWorkflows();

        if (configureScheduling is not null)
        {
            services.Configure(configureScheduling);
        }

        return services.BuildServiceProvider();
    }
}
