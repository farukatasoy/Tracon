using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// The per-tenant ceilings a host asks for with <c>Tracon:Scheduling:TenantCaps</c>: off by default, read from
/// configuration, checked at startup, joined with the workflow engine's ceiling and handed to the worker through
/// <see cref="JobTenantBindings"/> without a service of its own.
/// </summary>
/// <remarks>
/// The ceilings themselves are the store's contract and the worker's half is <see cref="JobWorkerTenantCapTests"/>. These
/// cases pin what can go wrong before a lease is asked for: a misspelled handler key that caps nothing, a ceiling that
/// holds every tenant back, and two ceilings over one key, which a job cannot be held to.
/// </remarks>
public sealed class JobTenantCapOptionsTests
{
    private const string Key = "contoso.podcast";
    private const string OtherKey = "contoso.report";
    private const string ThirdKey = "contoso.export";

    [Fact]
    public void The_ceilings_are_off_by_default_and_the_worker_asks_for_none()
    {
        var options = new TraconSchedulingOptions();

        options.TenantCaps.ShouldBeEmpty();
        Validator().Validate(null, options).Succeeded.ShouldBeTrue();
        JobTenantBindings.Create(capSource: null, hostScope: null, options).CapSource.ShouldBeNull();
    }

    [Fact]
    public void A_ceiling_over_registered_keys_becomes_the_ceiling_the_worker_leases_with()
    {
        var options = new TraconSchedulingOptions();
        options.TenantCaps.Add(new JobTenantCap { HandlerKeys = [Key], MaxLeasedPerTenant = 2 });

        Validator().Validate(null, options).Succeeded.ShouldBeTrue();

        var caps = JobTenantBindings.Create(capSource: null, hostScope: null, options).CapSource.ShouldNotBeNull().Current;

        var cap = caps.ShouldHaveSingleItem();
        cap.HandlerKeys.ShouldBe([Key]);
        cap.MaxLeasedPerTenant.ShouldBe(2);
    }

    [Fact]
    public void Two_ceilings_over_separate_keys_both_reach_the_worker()
    {
        var options = new TraconSchedulingOptions();
        options.TenantCaps.Add(new JobTenantCap { HandlerKeys = [Key], MaxLeasedPerTenant = 2 });
        options.TenantCaps.Add(new JobTenantCap { HandlerKeys = [OtherKey, ThirdKey], MaxLeasedPerTenant = 5 });

        Validator().Validate(null, options).Succeeded.ShouldBeTrue();

        var caps = JobTenantBindings.Create(capSource: null, hostScope: null, options).CapSource.ShouldNotBeNull().Current;

        caps.Select(static cap => cap.MaxLeasedPerTenant).ShouldBe([2, 5]);
        caps[1].HandlerKeys.ShouldBe([OtherKey, ThirdKey]);
    }

    [Fact]
    public void A_key_no_handler_is_registered_for_is_refused_by_name()
    {
        // A typo caps nothing and says nothing: the worker would lease in plain age order and the operator would
        // believe the ceiling holds.
        var options = new TraconSchedulingOptions();
        options.TenantCaps.Add(new JobTenantCap { HandlerKeys = ["contoso.podcats"], MaxLeasedPerTenant = 2 });

        var result = Validator().Validate(null, options);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("contoso.podcats");
        result.FailureMessage.ShouldContain("TenantCaps[0]");
    }

    [Fact]
    public void A_key_that_is_not_a_valid_handler_key_is_refused()
    {
        var options = new TraconSchedulingOptions();
        options.TenantCaps.Add(new JobTenantCap { HandlerKeys = ["Contoso Podcast"], MaxLeasedPerTenant = 2 });

        var result = Validator().Validate(null, options);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("'Contoso Podcast'");
        result.FailureMessage.ShouldContain("not a valid job handler key");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_ceiling_below_one_is_refused(int ceiling)
    {
        var options = new TraconSchedulingOptions();
        options.TenantCaps.Add(new JobTenantCap { HandlerKeys = [Key], MaxLeasedPerTenant = ceiling });

        var result = Validator().Validate(null, options);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain($"TenantCaps[0].{nameof(JobTenantCap.MaxLeasedPerTenant)}");
        result.FailureMessage.ShouldContain("at least 1");
    }

    [Fact]
    public void A_ceiling_without_keys_is_refused_because_it_would_cap_nothing()
    {
        var options = new TraconSchedulingOptions();
        options.TenantCaps.Add(new JobTenantCap { HandlerKeys = [], MaxLeasedPerTenant = 2 });

        var result = Validator().Validate(null, options);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain($"TenantCaps[0].{nameof(JobTenantCap.HandlerKeys)}");
        result.FailureMessage.ShouldContain("names no handler key");
    }

    [Fact]
    public void Two_ceilings_over_one_key_are_refused_and_both_positions_are_named()
    {
        var options = new TraconSchedulingOptions();
        options.TenantCaps.Add(new JobTenantCap { HandlerKeys = [Key], MaxLeasedPerTenant = 2 });
        options.TenantCaps.Add(new JobTenantCap { HandlerKeys = [OtherKey, Key], MaxLeasedPerTenant = 5 });

        var result = Validator().Validate(null, options);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("TenantCaps[0] and [1]");
        result.FailureMessage.ShouldContain(Key);
    }

    [Fact]
    public void The_settings_are_read_from_configuration_and_reach_the_worker_without_a_registered_cap_source()
    {
        using var provider = Build(
            ("Tracon:Scheduling:TenantCaps:0:HandlerKeys:0", Key),
            ("Tracon:Scheduling:TenantCaps:0:MaxLeasedPerTenant", "3"),
            ("Tracon:Scheduling:TenantCaps:1:HandlerKeys:0", OtherKey),
            ("Tracon:Scheduling:TenantCaps:1:HandlerKeys:1", JobHandlerKeys.AgentBatch),
            ("Tracon:Scheduling:TenantCaps:1:MaxLeasedPerTenant", "7"));

        provider.GetRequiredService<IStartupValidator>().Validate();

        var caps = provider.GetRequiredService<JobTenantBindings>().CapSource.ShouldNotBeNull().Current;

        caps.Count.ShouldBe(2);
        caps[0].HandlerKeys.ShouldBe([Key]);
        caps[0].MaxLeasedPerTenant.ShouldBe(3);
        caps[1].HandlerKeys.ShouldBe([OtherKey, JobHandlerKeys.AgentBatch]);
        caps[1].MaxLeasedPerTenant.ShouldBe(7);

        // 🚨 Not a service: the first registration of IJobTenantCapSource would win, and the workflow engine's own
        // ceiling would be dropped without a word when this one came first.
        provider.GetService<IJobTenantCapSource>().ShouldBeNull();
    }

    [Fact]
    public void A_misspelled_key_in_configuration_stops_the_host_at_startup()
    {
        using var provider = Build(
            ("Tracon:Scheduling:TenantCaps:0:HandlerKeys:0", "contoso.podcats"),
            ("Tracon:Scheduling:TenantCaps:0:MaxLeasedPerTenant", "3"));

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate())
            .Message.ShouldContain("contoso.podcats");
    }

    [Fact]
    public void A_ceiling_that_is_not_a_number_stops_the_host_and_the_text_is_named()
    {
        using var provider = Build(
            ("Tracon:Scheduling:TenantCaps:0:HandlerKeys:0", Key),
            ("Tracon:Scheduling:TenantCaps:0:MaxLeasedPerTenant", "two"));

        var message = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate()).Message;

        message.ShouldContain("Tracon:Scheduling:TenantCaps:0:MaxLeasedPerTenant");
        message.ShouldContain("two");
    }

    [Fact]
    public void A_single_value_where_a_list_of_ceilings_belongs_is_named_and_not_ignored()
    {
        using var provider = Build(("Tracon:Scheduling:TenantCaps", "2"));

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate())
            .Message.ShouldContain("Tracon:Scheduling:TenantCaps");
    }

    [Theory]
    [InlineData("Tracon:Scheduling:MaxLeasedPerTenant", "MaxLeasedPerTenant", "3")]
    [InlineData("Tracon:Scheduling:TenantCapHandlerKeys:0", "TenantCapHandlerKeys", Key)]
    public void A_key_the_list_replaced_stops_the_host_instead_of_dropping_the_ceiling_without_a_word(string key, string named, string value)
    {
        using var provider = Build((key, value));

        var message = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate()).Message;

        message.ShouldContain($"Tracon:Scheduling:{named}");
        message.ShouldContain("no longer read");
        message.ShouldContain("Tracon:Scheduling:TenantCaps");
    }

    [Fact]
    public void An_entry_that_names_no_key_in_configuration_is_refused_and_not_dropped()
    {
        using var provider = Build(("Tracon:Scheduling:TenantCaps:0:MaxLeasedPerTenant", "3"));

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate())
            .Message.ShouldContain("names no handler key");
    }

    [Fact]
    public void With_nothing_configured_the_worker_asks_for_no_ceiling()
    {
        using var provider = Build();

        provider.GetRequiredService<IStartupValidator>().Validate();

        provider.GetRequiredService<JobTenantBindings>().CapSource.ShouldBeNull();
    }

    [Fact]
    public void A_ceiling_beside_the_workflow_engines_ceiling_over_other_keys_is_joined_with_it()
    {
        // The engine's source is registered by its own package; the settings' ceiling is one more entry of the list.
        var engine = new JobTenantCap { HandlerKeys = [JobHandlerKeys.Workflow, JobHandlerKeys.WorkflowRun], MaxLeasedPerTenant = 2 };

        using var provider = Build(
            [new FixedCapSource(engine)],
            ("Tracon:Scheduling:TenantCaps:0:HandlerKeys:0", Key),
            ("Tracon:Scheduling:TenantCaps:0:MaxLeasedPerTenant", "3"));

        var caps = provider.GetRequiredService<JobTenantBindings>().CapSource.ShouldNotBeNull().Current;

        caps.Count.ShouldBe(2);
        caps[0].ShouldBe(engine);
        caps[1].HandlerKeys.ShouldBe([Key]);
        caps[1].MaxLeasedPerTenant.ShouldBe(3);
    }

    [Fact]
    public void A_ceiling_over_a_key_of_the_workflow_engines_ceiling_stops_the_host_and_names_both_settings()
    {
        // A queued workflow job belongs to the engine's ceiling; a second number over the same key would leave it with two.
        using var provider = Build(
            [new FixedCapSource(new JobTenantCap { HandlerKeys = [JobHandlerKeys.Workflow], MaxLeasedPerTenant = 2 })],
            ("Tracon:Scheduling:TenantCaps:0:HandlerKeys:0", JobHandlerKeys.Workflow),
            ("Tracon:Scheduling:TenantCaps:0:MaxLeasedPerTenant", "3"));

        var message = Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<JobTenantBindings>()).Message;

        message.ShouldContain("Tracon:Scheduling:TenantCaps:0");
        message.ShouldContain("Tracon:Workflows:MaxConcurrentRunsPerTenant");
        message.ShouldContain(JobHandlerKeys.Workflow);
    }

    [Fact]
    public void A_cap_source_with_no_ceiling_beside_the_setting_is_not_a_conflict()
    {
        // The workflow engine registers its source whenever it is on; the ceiling it holds is off by default.
        using var provider = Build(
            [new FixedCapSource()],
            ("Tracon:Scheduling:TenantCaps:0:HandlerKeys:0", Key),
            ("Tracon:Scheduling:TenantCaps:0:MaxLeasedPerTenant", "3"));

        provider.GetRequiredService<JobTenantBindings>().CapSource.ShouldNotBeNull().Current.ShouldHaveSingleItem().MaxLeasedPerTenant.ShouldBe(3);
    }

    [Fact]
    public void The_workflow_engines_ceiling_alone_is_left_as_it_is()
    {
        var cap = new JobTenantCap { HandlerKeys = [JobHandlerKeys.Workflow], MaxLeasedPerTenant = 2 };
        var source = new FixedCapSource(cap);

        JobTenantBindings.Create(source, hostScope: null, new TraconSchedulingOptions()).CapSource.ShouldBeSameAs(source);
    }

    private static TraconSchedulingOptionsValidator Validator()
        => new(JobHandlerRegistry.Create(
        [
            new JobHandlerRegistration(Key, typeof(NoopHandler), BuiltIn: false),
            new JobHandlerRegistration(OtherKey, typeof(NoopHandler), BuiltIn: false),
            new JobHandlerRegistration(ThirdKey, typeof(NoopHandler), BuiltIn: false),
        ]));

    private static ServiceProvider Build(params (string Key, string Value)[] settings)
        => Build([], settings);

    private static ServiceProvider Build(IJobTenantCapSource[] capSources, params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => new KeyValuePair<string, string?>(setting.Key, setting.Value)))
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);

        foreach (var source in capSources)
        {
            services.AddSingleton(source);
        }

        services.AddTracon(configuration.GetSection("Tracon")).AddJobHandler<NoopHandler>(Key).AddJobHandler<NoopHandler>(OtherKey);

        return services.BuildServiceProvider();
    }

    private sealed class FixedCapSource(params JobTenantCap[] caps) : IJobTenantCapSource
    {
        public IReadOnlyList<JobTenantCap> Current => caps;
    }

    private sealed class NoopHandler : IJobHandler
    {
        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
