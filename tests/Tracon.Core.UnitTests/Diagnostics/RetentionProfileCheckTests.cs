using Microsoft.Extensions.DependencyInjection;

namespace Tracon.Core.UnitTests.Diagnostics;

/// <summary>
/// What the retention check tells an operator: switching the configuration on, or writing a policy, decides what is
/// eligible for deletion, and a job is what deletes it.
/// </summary>
public sealed class RetentionProfileCheckTests
{
    [Fact]
    public void Disabled_retention_is_permissive_and_the_remedy_names_the_job_that_deletes()
    {
        var result = new RetentionProfileCheck().Evaluate(Services(enabled: false));

        result.State.ShouldBe(ProductionProfileState.Permissive);
        result.Remedy.ShouldContain("tracon.retention", Case.Sensitive);
        result.Remedy.ShouldContain("nothing schedules it", Case.Sensitive);
        result.Remedy.ShouldContain("tracon.retention.fanout", Case.Sensitive);
        result.Remedy.ShouldContain("only the tenant it was queued for", Case.Sensitive);
        result.Remedy.ShouldContain("job worker", Case.Sensitive);
    }

    [Fact]
    public void Enabled_retention_is_satisfied()
        => new RetentionProfileCheck().Evaluate(Services(enabled: true)).State.ShouldBe(ProductionProfileState.Satisfied);

    [Fact]
    public async Task A_host_that_removes_every_age_in_code_still_owes_a_policy_for_each_target_the_built_in_defaults_bound()
    {
        // The flag is off, so no configured age deletes anything either way: clearing them in code does not answer
        // whether the deployment's data grows. The question stays the built-in one.
        var services = new ServiceCollection()
            .AddOptions()
            .Configure<TraconRetentionOptions>(static options =>
            {
                options.Enabled = false;

                foreach (var target in RetentionTargets.All)
                {
                    options.ForTarget(target)!.MaxAgeDays = null;
                }
            })
            .AddSingleton<IRetentionPolicyStore>(new InMemoryRetentionPolicyStore())
            .BuildServiceProvider();

        var result = await new RetentionProfileCheck().EvaluateAsync(services, TestContext.Current.CancellationToken);

        var builtIn = BuiltInBoundedTargets();

        builtIn.ShouldNotBeEmpty();
        result.State.ShouldBe(ProductionProfileState.Permissive);
        result.Observed.ShouldContain($"{builtIn.Length} target(s) have no enabled tenant-wide policy", Case.Sensitive);
        result.Observed.ShouldContain($"({string.Join(", ", builtIn)})", Case.Sensitive);
    }

    [Fact]
    public async Task A_tenant_wide_policy_for_each_built_in_target_answers_a_host_that_removed_the_ages_in_code()
    {
        var store = new InMemoryRetentionPolicyStore();

        foreach (var target in BuiltInBoundedTargets())
        {
            await store.SavePolicyAsync(
                new RetentionPolicy
                {
                    Id = Guid.NewGuid(),
                    TenantId = "*",
                    Target = target,
                    MaxRows = 1000,
                    Enabled = true,
                    CreatedAt = DateTimeOffset.UnixEpoch,
                    UpdatedAt = DateTimeOffset.UnixEpoch,
                },
                TestContext.Current.CancellationToken);
        }

        var services = new ServiceCollection()
            .AddOptions()
            .Configure<TraconRetentionOptions>(static options =>
            {
                foreach (var target in RetentionTargets.All)
                {
                    options.ForTarget(target)!.MaxAgeDays = null;
                }
            })
            .AddSingleton<IRetentionPolicyStore>(store)
            .BuildServiceProvider();

        var result = await new RetentionProfileCheck().EvaluateAsync(services, TestContext.Current.CancellationToken);

        result.State.ShouldBe(ProductionProfileState.Satisfied);
    }

    [Fact]
    public async Task An_age_the_configuration_adds_to_a_target_still_asks_a_policy_of_it()
    {
        // The built-in defaults give sessions no age; a host that gives them one in configuration has said they are
        // bounded, and with the flag off only a tenant-wide policy makes that true.
        var services = new ServiceCollection()
            .AddOptions()
            .Configure<TraconRetentionOptions>(static options => options.Sessions.MaxAgeDays = 60)
            .AddSingleton<IRetentionPolicyStore>(new InMemoryRetentionPolicyStore())
            .BuildServiceProvider();

        var result = await new RetentionProfileCheck().EvaluateAsync(services, TestContext.Current.CancellationToken);

        result.State.ShouldBe(ProductionProfileState.Permissive);
        result.Observed.ShouldContain(RetentionTargets.Sessions, Case.Sensitive);
        result.Observed.ShouldContain($"{BuiltInBoundedTargets().Length + 1} target(s)", Case.Sensitive);
    }

    private static string[] BuiltInBoundedTargets()
    {
        var defaults = new TraconRetentionOptions();

        return RetentionTargets.All.Where(target => defaults.ForTarget(target)?.MaxAgeDays is not null).ToArray();
    }

    private static ServiceProvider Services(bool enabled)
        => new ServiceCollection()
            .AddOptions()
            .Configure<TraconRetentionOptions>(options => options.Enabled = enabled)
            .BuildServiceProvider();
}
