using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A host-boundary check. Which switches a deployment ended up
/// with is only decided once every module has registered, so the cases below
/// start real hosts rather than constructing the validator by hand.
/// </summary>
public sealed class ProductionProfileStartupTests
{
    [Fact]
    public async Task A_host_that_does_not_declare_the_profile_starts_unchanged()
    {
        await using var host = await TraconTestHost.StartAsync();

        var response = await host.Client.GetAsync(
            "/tracon/api/meta",
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();

        // Not one line about the profile: an installation that never calls the
        // method pays nothing, not even a log entry.
        host.Logs.AllText.ShouldNotContain("Production profile");
    }

    [Theory]
    [InlineData(TraconProductionRisk.SingleTenant)]
    [InlineData(TraconProductionRisk.UnownedSessions)]
    [InlineData(TraconProductionRisk.UnencryptedContentAtRest)]
    [InlineData(TraconProductionRisk.UninspectedContent)]
    [InlineData(TraconProductionRisk.UnlimitedRequestRate)]
    [InlineData(TraconProductionRisk.UnboundedRetention)]
    [InlineData(TraconProductionRisk.UnregisteredRolePolicies)]
    [InlineData(TraconProductionRisk.UncheckedToolCalls)]
    [InlineData(TraconProductionRisk.UnrestrictedTenantEgress)]
    [InlineData(TraconProductionRisk.UnverifiedTenantHeader)]
    [InlineData(TraconProductionRisk.UnlimitedTenantWorkflows)]
    [InlineData(TraconProductionRisk.UnkeyedAuditChain)]
    [InlineData(TraconProductionRisk.UnauthenticatedLocalOperator)]
    [InlineData(TraconProductionRisk.UnenforcedQuotaOnStoreFailure)]
    [InlineData(TraconProductionRisk.OrphanedRunsAfterRestart)]
    public async Task One_permissive_decision_stops_the_host_and_is_named(TraconProductionRisk left)
    {
        // Every decision but one is answered, so the failure can only be about
        // the one left behind. A single test that leaves every decision open would
        // pass even if all but one of the checks were broken.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: builder =>
                {
                    AnswerAllExcept(builder, left);
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain(left.ToString());

        foreach (var answered in Enum.GetValues<TraconProductionRisk>().Where(risk => risk != left))
        {
            exception.Message.ShouldNotContain($"  {answered}");
        }
    }

    [Fact]
    public async Task A_host_that_answers_every_decision_starts()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, null);
                builder.RequireProductionProfile();
            });

        var response = await host.Client.GetAsync(
            "/tracon/api/meta",
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// 🚨 A host that bounds its data with tenant-wide policies in the store, and keeps the configuration defaults off,
    /// was refused: the check read only the flag, while its own remedy told the host to write policies. It reads the
    /// store's "*" policies once while the host starts.
    /// </summary>
    [Fact]
    public async Task Tenant_wide_store_policies_for_every_bounded_target_answer_the_retention_decision()
    {
        var store = await SeededRetentionStoreAsync(BoundedTargets());

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.UnboundedRetention);
                builder.Services.Replace(ServiceDescriptor.Singleton<IRetentionPolicyStore>(store));
                builder.RequireProductionProfile();
            });

        (await host.Client.GetAsync("/tracon/api/meta", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_bounded_target_without_an_enabled_tenant_wide_policy_leaves_the_retention_decision_open_and_is_named()
    {
        var targets = BoundedTargets();
        var store = await SeededRetentionStoreAsync(targets.Where(static target => !string.Equals(target, RetentionTargets.Jobs, StringComparison.Ordinal)).ToArray());

        // A tenant's own policy is that tenant's choice, not the deployment's.
        await store.SavePolicyAsync(Policy("acme", RetentionTargets.Jobs), TestContext.Current.CancellationToken);

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.UnboundedRetention);
                    builder.Services.Replace(ServiceDescriptor.Singleton<IRetentionPolicyStore>(store));
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain(nameof(TraconProductionRisk.UnboundedRetention));
        exception.Message.ShouldContain($"1 target(s) have no enabled tenant-wide policy with an age or a row limit ({RetentionTargets.Jobs})");
    }

    [Fact]
    public async Task A_disabled_tenant_wide_policy_or_one_with_no_limit_does_not_bound_its_target()
    {
        var targets = BoundedTargets();
        var store = await SeededRetentionStoreAsync(
            targets.Where(static target => !string.Equals(target, RetentionTargets.Jobs, StringComparison.Ordinal)
                && !string.Equals(target, RetentionTargets.Traces, StringComparison.Ordinal)).ToArray());

        await store.SavePolicyAsync(Policy("*", RetentionTargets.Jobs) with { Enabled = false }, TestContext.Current.CancellationToken);
        await store.SavePolicyAsync(Policy("*", RetentionTargets.Traces) with { MaxAgeDays = null }, TestContext.Current.CancellationToken);

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.UnboundedRetention);
                    builder.Services.Replace(ServiceDescriptor.Singleton<IRetentionPolicyStore>(store));
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain("2 target(s) have no enabled tenant-wide policy with an age or a row limit");
        exception.Message.ShouldContain(RetentionTargets.Jobs);
        exception.Message.ShouldContain(RetentionTargets.Traces);
    }

    [Fact]
    public async Task A_store_that_cannot_be_read_leaves_the_retention_decision_open_and_an_accept_still_starts_the_host()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.UnboundedRetention);
                    builder.Services.Replace(ServiceDescriptor.Singleton<IRetentionPolicyStore>(new UnreadableRetentionStore()));
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain("the retention policies could not be read (InvalidOperationException)");
        exception.Message.ShouldNotContain(UnreadableRetentionStore.Detail);

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.UnboundedRetention);
                builder.Services.Replace(ServiceDescriptor.Singleton<IRetentionPolicyStore>(new UnreadableRetentionStore()));
                builder.RequireProductionProfile(static profile => profile.Accept(TraconProductionRisk.UnboundedRetention));
            });

        (await host.Client.GetAsync("/tracon/api/meta", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_host_that_removes_every_age_in_code_is_still_stopped_on_the_retention_decision()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.UnboundedRetention);
                    builder.Services.Replace(ServiceDescriptor.Singleton<IRetentionPolicyStore>(new InMemoryRetentionPolicyStore()));
                    builder.Services.Configure<TraconRetentionOptions>(static options =>
                    {
                        options.Enabled = false;

                        foreach (var target in RetentionTargets.All)
                        {
                            options.ForTarget(target)!.MaxAgeDays = null;
                        }
                    });
                    builder.RequireProductionProfile();
                }));

        var targets = BoundedTargets();

        exception.Message.ShouldContain(nameof(TraconProductionRisk.UnboundedRetention));
        exception.Message.ShouldContain(
            $"{targets.Length} target(s) have no enabled tenant-wide policy with an age or a row limit ({string.Join(", ", targets)})");
    }

    /// <summary>The targets the built-in defaults bound: those a new options object gives an age.</summary>
    private static string[] BoundedTargets()
    {
        var defaults = new TraconRetentionOptions();

        return RetentionTargets.All.Where(target => defaults.ForTarget(target)?.MaxAgeDays is not null).ToArray();
    }

    private static async Task<InMemoryRetentionPolicyStore> SeededRetentionStoreAsync(IReadOnlyList<string> targets)
    {
        var store = new InMemoryRetentionPolicyStore();

        foreach (var target in targets)
        {
            await store.SavePolicyAsync(Policy("*", target), TestContext.Current.CancellationToken);
        }

        return store;
    }

    private static RetentionPolicy Policy(string tenant, string target) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        Target = target,
        MaxAgeDays = 90,
        Enabled = true,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private sealed class UnreadableRetentionStore : IRetentionPolicyStore
    {
        public const string Detail = "host=db.internal;password=not-for-the-log";

        public ValueTask<IReadOnlyList<RetentionPolicy>> ListPoliciesAsync(string tenantId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(Detail);

        public ValueTask<RetentionPolicy?> GetPolicyAsync(string tenantId, string target, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(Detail);

        public ValueTask<RetentionPolicy> SavePolicyAsync(RetentionPolicy policy, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(Detail);

        public ValueTask<bool> DeletePolicyAsync(string tenantId, string target, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(Detail);

        public ValueTask<RetentionRun> CreateRunAsync(RetentionRun run, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(Detail);

        public ValueTask AppendRunProgressAsync(Guid runId, long deletedDelta, long archivedDelta, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(Detail);

        public ValueTask CompleteRunAsync(Guid runId, DateTimeOffset completedAt, string? errorMessage, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(Detail);

        public ValueTask<IReadOnlyList<RetentionRun>> ListRunsAsync(string tenantId, string? target, int skip, int take, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(Detail);
    }

    [Fact]
    public async Task An_authorization_policy_answers_the_unauthenticated_local_operator_decision()
    {
        // A token is one answer (AnswerAllExcept sets it); a policy is the other. The host maps its endpoints with a
        // policy and no token, and starts.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.UnauthenticatedLocalOperator);
                builder.Services.AddAuthorizationBuilder()
                    .AddPolicy("callers", static policy => policy.RequireAssertion(static _ => true));
                builder.RequireProductionProfile();
            },
            configureEndpoints: static options => options.RequireAuthorization("callers"));

        (await host.Client.GetAsync("/tracon/api/meta", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task The_unauthenticated_local_operator_decision_is_asked_with_its_setting_and_never_a_value()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.UnauthenticatedLocalOperator);
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain(nameof(TraconProductionRisk.UnauthenticatedLocalOperator));
        exception.Message.ShouldContain("TraconEndpointOptions.AuthToken");
        exception.Message.ShouldContain("Unix socket");
    }

    [Fact]
    public async Task The_quota_decision_is_asked_with_its_setting_and_the_value_it_is_on()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.UnenforcedQuotaOnStoreFailure);
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain(nameof(TraconProductionRisk.UnenforcedQuotaOnStoreFailure));
        exception.Message.ShouldContain("Tracon:Quotas:AllowOnStoreFailure");
    }

    [Fact]
    public async Task A_host_with_quota_enforcement_off_is_not_asked_the_quota_decision()
    {
        // No run is checked against a quota, so no store failure can let one past it: nothing to decide.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.UnenforcedQuotaOnStoreFailure);
                builder.Services.Configure<TraconQuotaOptions>(static options => options.Enabled = false);
                builder.RequireProductionProfile();
            });

        (await host.Client.GetAsync("/tracon/api/meta", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Accepting_the_quota_risk_by_name_starts_the_host_and_logs_it()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.UnenforcedQuotaOnStoreFailure);
                builder.RequireProductionProfile(static profile =>
                    profile.Accept(TraconProductionRisk.UnenforcedQuotaOnStoreFailure));
            });

        host.Logs.AllText.ShouldContain(nameof(TraconProductionRisk.UnenforcedQuotaOnStoreFailure));
    }

    [Fact]
    public async Task An_accepted_risk_starts_the_host_and_is_logged_by_name()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.SingleTenant);
                builder.RequireProductionProfile(static profile =>
                    profile.Accept(TraconProductionRisk.SingleTenant));
            });

        // One ENTRY has to carry both halves. Two separate ShouldContain calls
        // over the whole log pass when unrelated lines supply them separately —
        // "SingleTenantContext" already contains "SingleTenant".
        host.Logs.Entries.ShouldContain(entry =>
            entry.Contains($"{nameof(TraconProductionRisk.SingleTenant)} is accepted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_accept_does_not_cover_the_decision_next_to_it()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.SingleTenant);
                    Leave(builder, TraconProductionRisk.UnownedSessions);
                    builder.RequireProductionProfile(static profile =>
                        profile.Accept(TraconProductionRisk.SingleTenant));
                }));

        exception.Message.ShouldContain(nameof(TraconProductionRisk.UnownedSessions));
        exception.Message.ShouldNotContain($"  {nameof(TraconProductionRisk.SingleTenant)}");
    }

    [Fact]
    public async Task Content_inspection_is_measured_by_the_registration_not_by_a_flag()
    {
        // AddTracon registers no guard and never adds the inspecting wrapper to
        // the model pipeline, so there is no flag to read: an empty
        // IEnumerable<IContentGuard> is what "off" looks like.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.UninspectedContent);
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain(nameof(IContentGuard));
        exception.Message.ShouldContain("no content guard is registered");

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, null);
                builder.RequireProductionProfile();
            });

        host.Services.GetServices<IContentGuard>().ShouldNotBeEmpty();
    }

    [Fact]
    public async Task A_registered_guard_that_inspects_nothing_is_still_uninspected_content()
    {
        // The registration is necessary and not sufficient. Both inspection
        // switches default to on, but a deployment can turn both off and keep
        // the guard registered: the wrapper is then installed and inspects
        // nothing on every call, which is exactly the risk this item names.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, null);
                    builder.Services.Configure<TraconContentGuardOptions>(static options =>
                    {
                        options.InspectInput = false;
                        options.InspectOutput = false;
                    });
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain(nameof(TraconProductionRisk.UninspectedContent));
        exception.Message.ShouldContain("neither input nor output is inspected");
    }

    [Fact]
    public async Task A_guard_that_inspects_one_direction_answers_the_inspection_decision()
    {
        // Turning one direction off is a setting the deployment had to write, so
        // it is a decision already taken. The gate asks whether content is
        // inspected at all, not whether it is inspected in both directions.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, null);
                builder.Services.Configure<TraconContentGuardOptions>(static options =>
                    options.InspectOutput = false);
                builder.RequireProductionProfile();
            });

        var response = await host.Client.GetAsync(
            "/tracon/api/meta",
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task UseTenancy_with_resolution_off_is_still_reported_as_single_tenant()
    {
        // The case the core cannot see on its own: UseTenancy REPLACES the
        // tenant context, so "which ITenantContext is bound" answers satisfied,
        // while every request still falls to the default tenant. The HTTP
        // package's own check carries the same risk and the strictest wins.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.SingleTenant);
                    builder.UseTenancy(static options => options.Enabled = false);
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain(nameof(TraconProductionRisk.SingleTenant));
        exception.Message.ShouldContain("UseTenancy(options => options.Enabled)");
    }

    [Fact]
    public async Task UseTenancy_with_resolution_on_answers_the_tenant_decision()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.SingleTenant);
                builder.UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.ClaimType = "tenant_id";
                });
                builder.RequireProductionProfile();
            });

        host.Services.GetRequiredService<IOptions<TraconTenancyOptions>>().Value.Enabled.ShouldBeTrue();
    }

    [Fact]
    public async Task An_applications_own_tenant_context_answers_the_tenant_decision()
    {
        // No HTTP tenancy involved: a host that resolves the tenant from a
        // message header or a job is multi-tenant too, and the gate must not
        // insist on one particular route to the answer.
        await using var host = await TraconTestHost.StartAsync(
            configureServices: static services =>
                services.AddSingleton<ITenantContext, StubTenantContext>(),
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.SingleTenant);
                builder.RequireProductionProfile();
            });

        host.Services.GetRequiredService<ITenantContext>().ShouldBeOfType<StubTenantContext>();
    }

    [Fact]
    public async Task The_gate_runs_in_a_host_with_no_HTTP_surface()
    {
        // No WebApplication and no MapTracon. These are composition decisions,
        // so an embedded host gets the same answer - including the tenant one,
        // which the core answers from the binding rather than an HTTP setting.
        using var host = BuildHostWithoutHttp(static builder =>
        {
            AnswerAllExcept(builder, TraconProductionRisk.SingleTenant);
            builder.RequireProductionProfile();
        });

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await host.StartAsync(TestContext.Current.CancellationToken));

        exception.Message.ShouldContain(nameof(TraconProductionRisk.SingleTenant));
        exception.Message.ShouldContain(nameof(SingleTenantContext));
    }

    [Fact]
    public async Task Two_declarations_accept_the_union_rather_than_colliding()
    {
        // Two composition modules each declare the profile, which cannot be
        // registered with TryAdd. The second declaration must not be a conflict
        // and must not erase the first one's accept.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.SingleTenant);
                Leave(builder, TraconProductionRisk.UnboundedRetention);

                builder.RequireProductionProfile(static profile =>
                    profile.Accept(TraconProductionRisk.SingleTenant));
                builder.RequireProductionProfile(static profile =>
                    profile.Accept(TraconProductionRisk.UnboundedRetention));
            });

        host.Logs.Entries.ShouldContain(entry =>
            entry.Contains($"{nameof(TraconProductionRisk.SingleTenant)} is accepted", StringComparison.Ordinal));
        host.Logs.Entries.ShouldContain(entry =>
            entry.Contains($"{nameof(TraconProductionRisk.UnboundedRetention)} is accepted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_applications_own_check_joins_the_decision_and_the_strictest_answer_wins()
    {
        // A consumer's own check for a risk Tracon already covers: the two are
        // added side by side, so a deployment that satisfies Tracon's condition
        // but fails the consumer's own is still stopped.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureServices: static services =>
                    services.AddSingleton<IProductionProfileCheck, StricterRetentionCheck>(),
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, null);
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain("the archive job is not scheduled");
    }

    [Fact]
    public async Task Neither_the_failure_nor_the_log_carries_a_configured_value()
    {
        const string CanaryKeyId = "canary-4f2a-key-id";
        const string CanaryConfigurationKey = "CanaryKeys:canary-4f2a";

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.UnencryptedContentAtRest);

                    // Protection is OFF, but its key map is already filled in -
                    // the shape an upgrading deployment is in the moment before
                    // it turns the flag on. The gate reports the flag; the key
                    // ids and the configuration key names stay out of the
                    // message and out of the log.
                    builder.Services.Configure<TraconContentProtectionOptions>(static options =>
                        options.Keys[CanaryKeyId] = CanaryConfigurationKey);

                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain("Tracon:ContentProtection:Enabled");
        exception.Message.ShouldNotContain(CanaryKeyId);
        exception.Message.ShouldNotContain(CanaryConfigurationKey);
    }

    [Fact]
    public async Task The_flag_alone_does_not_answer_the_content_protection_decision()
    {
        // AddTracon() registers a protector that writes the text unchanged, and only AddContentProtection() replaces
        // it. A host that sets the flag and never makes the call stores clear text, so the decision cannot be read
        // from the flag.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.UnencryptedContentAtRest);

                    builder.Services.Configure<TraconContentProtectionOptions>(static options =>
                    {
                        options.Enabled = true;
                        options.ActiveKeyId = "test";
                        options.Keys["test"] = "TestContentProtectionKeys:test";
                    });

                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain(nameof(TraconProductionRisk.UnencryptedContentAtRest));
        exception.Message.ShouldContain("AddContentProtection");
    }

    [Fact]
    public async Task The_call_with_an_active_key_answers_the_content_protection_decision()
    {
        // The protector Tracon ships, registered the way the documentation shows. The state is in memory, so the key
        // value is not read at the start.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.UnencryptedContentAtRest);

                builder.AddContentProtection(static options =>
                {
                    options.ActiveKeyId = "test";
                    options.Keys["test"] = "TestContentProtectionKeys:test";
                });

                builder.RequireProductionProfile();
            });

        host.Services.GetRequiredService<IContentProtector>().IsEnabled.ShouldBeTrue();
    }

    [Fact]
    public async Task A_registered_protector_that_reports_itself_on_answers_the_content_protection_decision()
    {
        // The protector is what the stores ask, so it is what the decision asks. This one reports itself on while
        // the flag is off: a protector that owns its keys has no use for the flag.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.UnencryptedContentAtRest);
                builder.AddContentProtection<ReportingOnProtector>();
                builder.RequireProductionProfile();
            });

        var response = await host.Client.GetAsync(
            "/tracon/api/meta",
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_registered_protector_that_reports_itself_off_leaves_the_content_protection_decision_open()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.UnencryptedContentAtRest);

                    // The flag is on (with the key id its own validation asks for) and a protector is registered,
                    // but the protector says it is not ready.
                    builder.Services.Configure<TraconContentProtectionOptions>(static options =>
                    {
                        options.Enabled = true;
                        options.ActiveKeyId = "test";
                        options.Keys["test"] = "TestContentProtectionKeys:test";
                    });
                    builder.AddContentProtection<ReportingOffProtector>();
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain(nameof(TraconProductionRisk.UnencryptedContentAtRest));
    }

    [Fact]
    public async Task The_phase_259_decisions_name_their_settings_and_carry_no_configured_value()
    {
        // Each new check reads a setting that holds a string the deployment chose: the header name and the
        // allowed key prefix. They sit in the options the gate reads, with every new decision left open, and
        // neither may reach the failure or the log. Role policy names are Tracon's own constants.
        const string CanaryHeader = "X-Canary-Header-7d3e1c";
        const string CanaryPrefix = "CanaryProviderKeys-7d3e1c:";

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExceptThese(
                        builder,
                        TraconProductionRisk.UnregisteredRolePolicies,
                        TraconProductionRisk.UncheckedToolCalls,
                        TraconProductionRisk.UnrestrictedTenantEgress,
                        TraconProductionRisk.UnverifiedTenantHeader,
                        TraconProductionRisk.UnlimitedTenantWorkflows);

                    builder.Services.Configure<TraconTenancyOptions>(static options => options.HeaderName = CanaryHeader);
                    builder.Services.Configure<TraconTenantProviderOptions>(static options =>
                        options.AllowedConfigurationPrefix = CanaryPrefix);

                    builder.RequireProductionProfile();
                }));

        foreach (var left in new[]
        {
            nameof(TraconProductionRisk.UnregisteredRolePolicies),
            nameof(TraconProductionRisk.UncheckedToolCalls),
            nameof(TraconProductionRisk.UnrestrictedTenantEgress),
            nameof(TraconProductionRisk.UnverifiedTenantHeader),
            nameof(TraconProductionRisk.UnlimitedTenantWorkflows),
        })
        {
            exception.Message.ShouldContain($"  {left}");
        }

        // Every open decision gives the three lines the reader needs.
        exception.Message.ShouldContain("AddAuthorization(TraconPolicies.*)");
        exception.Message.ShouldContain(nameof(IToolAuthorizationHandler));
        exception.Message.ShouldContain("Tracon:TenantProviders:RequireEgressPolicy");
        exception.Message.ShouldContain("UseTenancy(options => options.AllowHeaderResolution)");
        exception.Message.ShouldContain("Tracon:Workflows:MaxConcurrentRunsPerTenant");

        exception.Message.ShouldNotContain(CanaryHeader);
        exception.Message.ShouldNotContain(CanaryPrefix);
    }

    [Fact]
    public async Task The_phase_259_decisions_carry_no_configured_value_into_the_log_when_they_are_accepted()
    {
        // The canary above reads the failure. An accepted decision takes the other road, the
        // "<risk> is accepted. <setting> is permissive: <observed>." line, and it must hold no configured value either.
        const string CanaryHeader = "X-Canary-Header-9b2f4a";
        const string CanaryPrefix = "CanaryProviderKeys-9b2f4a:";

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExceptThese(
                    builder,
                    TraconProductionRisk.UnregisteredRolePolicies,
                    TraconProductionRisk.UncheckedToolCalls,
                    TraconProductionRisk.UnrestrictedTenantEgress,
                    TraconProductionRisk.UnverifiedTenantHeader,
                    TraconProductionRisk.UnlimitedTenantWorkflows);

                builder.Services.Configure<TraconTenancyOptions>(static options => options.HeaderName = CanaryHeader);
                builder.Services.Configure<TraconTenantProviderOptions>(static options =>
                    options.AllowedConfigurationPrefix = CanaryPrefix);

                builder.RequireProductionProfile(static profile => profile
                    .Accept(TraconProductionRisk.UnregisteredRolePolicies)
                    .Accept(TraconProductionRisk.UncheckedToolCalls)
                    .Accept(TraconProductionRisk.UnrestrictedTenantEgress)
                    .Accept(TraconProductionRisk.UnverifiedTenantHeader)
                    .Accept(TraconProductionRisk.UnlimitedTenantWorkflows));
            });

        host.Logs.Entries.Count(static entry => entry.Contains(" is accepted.", StringComparison.Ordinal)).ShouldBeGreaterThanOrEqualTo(5);

        foreach (var entry in host.Logs.Entries)
        {
            entry.ShouldNotContain(CanaryHeader);
            entry.ShouldNotContain(CanaryPrefix);
        }
    }

    [Fact]
    public async Task A_multi_tenant_host_that_answers_nothing_has_every_decision_but_SingleTenant_open()
    {
        // SingleTenant cannot be open together with the tenant egress, tenant header and workflow slot
        // decisions: those are asked only when tenants ARE separated, and SingleTenant is open only when
        // they are not. So the widest message is every decision but that one. Reporting only the first open
        // decision would turn one failure into ten restarts.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    builder.UseTenancy(static options =>
                    {
                        options.Enabled = true;
                        options.AllowHeaderResolution = true;
                    });
                    builder.UseWorkflows();
                    Open(builder, TraconProductionRisk.UnkeyedAuditChain);
                    Open(builder, TraconProductionRisk.OrphanedRunsAfterRestart);
                    builder.RequireProductionProfile();
                }));

        // The five instance decisions are asked only of a host that declared more than one instance (default
        // one), so a host that declared nothing is not asked them; the tests below declare two.
        var asked = Enum.GetValues<TraconProductionRisk>()
            .Where(static risk => risk != TraconProductionRisk.SingleTenant && !InstanceRisks.Contains(risk))
            .ToArray();

        foreach (var risk in asked)
        {
            exception.Message.ShouldContain($"  {risk}");
        }

        exception.Message.ShouldNotContain($"  {nameof(TraconProductionRisk.SingleTenant)}");

        foreach (var risk in InstanceRisks)
        {
            exception.Message.ShouldNotContain($"  {risk}");
        }

        exception.Message.ShouldContain($"{asked.Length} production decisions");
    }

    [Fact]
    public async Task A_single_tenant_host_that_answers_nothing_is_not_asked_the_three_tenant_decisions()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    builder.UseWorkflows();
                    builder.RequireProductionProfile();
                }));

        foreach (var risk in new[]
        {
            TraconProductionRisk.UnrestrictedTenantEgress,
            TraconProductionRisk.UnverifiedTenantHeader,
            TraconProductionRisk.UnlimitedTenantWorkflows,
        })
        {
            exception.Message.ShouldNotContain($"  {risk}");
        }

        exception.Message.ShouldContain($"  {nameof(TraconProductionRisk.SingleTenant)}");
        exception.Message.ShouldContain($"  {nameof(TraconProductionRisk.UnregisteredRolePolicies)}");
        exception.Message.ShouldContain($"  {nameof(TraconProductionRisk.UncheckedToolCalls)}");
    }

    [Fact]
    public async Task Each_phase_259_decision_that_is_accepted_starts_the_host_and_is_logged_by_name()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExceptThese(
                    builder,
                    TraconProductionRisk.UnregisteredRolePolicies,
                    TraconProductionRisk.UncheckedToolCalls,
                    TraconProductionRisk.UnrestrictedTenantEgress,
                    TraconProductionRisk.UnverifiedTenantHeader,
                    TraconProductionRisk.UnlimitedTenantWorkflows);

                builder.RequireProductionProfile(static profile => profile
                    .Accept(TraconProductionRisk.UnregisteredRolePolicies)
                    .Accept(TraconProductionRisk.UncheckedToolCalls)
                    .Accept(TraconProductionRisk.UnrestrictedTenantEgress)
                    .Accept(TraconProductionRisk.UnverifiedTenantHeader)
                    .Accept(TraconProductionRisk.UnlimitedTenantWorkflows));
            });

        foreach (var accepted in new[]
        {
            TraconProductionRisk.UnregisteredRolePolicies,
            TraconProductionRisk.UncheckedToolCalls,
            TraconProductionRisk.UnrestrictedTenantEgress,
            TraconProductionRisk.UnverifiedTenantHeader,
            TraconProductionRisk.UnlimitedTenantWorkflows,
        })
        {
            // One entry carries the name and the word, not two unrelated lines.
            host.Logs.Entries.ShouldContain(
                entry => entry.Contains($"{accepted} is accepted", StringComparison.Ordinal),
                $"{accepted} is not logged as accepted.");
        }
    }

    [Fact]
    public async Task A_single_tenant_host_is_not_asked_about_tenant_egress_or_workflow_slots()
    {
        // The built-in single-tenant context is bound, UseWorkflows has no per-tenant cap and
        // RequireEgressPolicy is off: both decisions are about a tenant crowding out ANOTHER tenant, and
        // there is none. SingleTenant itself is accepted by name, which is the host's own decision.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExceptThese(
                    builder,
                    TraconProductionRisk.SingleTenant,
                    TraconProductionRisk.UnrestrictedTenantEgress,
                    TraconProductionRisk.UnlimitedTenantWorkflows);

                builder.RequireProductionProfile(static profile => profile.Accept(TraconProductionRisk.SingleTenant));
            });

        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.UnrestrictedTenantEgress)} is not applicable", StringComparison.Ordinal));
        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.UnlimitedTenantWorkflows)} is not applicable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UseTenancy_with_resolution_off_is_not_asked_about_tenant_egress_or_workflow_slots()
    {
        // UseTenancy REPLACES the tenant context, so asking which type is bound would call this host
        // multi-tenant. Resolution is off: every request is the default tenant, and the host has accepted
        // SingleTenant by name.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExceptThese(
                    builder,
                    TraconProductionRisk.SingleTenant,
                    TraconProductionRisk.UnrestrictedTenantEgress,
                    TraconProductionRisk.UnlimitedTenantWorkflows);

                builder.UseTenancy(static options => options.Enabled = false);
                builder.RequireProductionProfile(static profile => profile.Accept(TraconProductionRisk.SingleTenant));
            });

        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.UnrestrictedTenantEgress)} is not applicable", StringComparison.Ordinal));
        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.UnlimitedTenantWorkflows)} is not applicable", StringComparison.Ordinal));
        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.UnverifiedTenantHeader)} is not applicable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Disabled_workflow_execution_is_not_asked_about_workflow_slots()
    {
        // Execution off: no run takes a slot, so no tenant can take them all.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExceptThese(builder, TraconProductionRisk.UnlimitedTenantWorkflows);

                builder.UseWorkflows(static options => options.Enabled = false);
                builder.RequireProductionProfile();
            });

        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.UnlimitedTenantWorkflows)} is not applicable", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_claim_type_or_a_closed_header_path_answers_the_tenant_header_decision(bool withClaimType)
    {
        // true: the header path is open but a claim type takes precedence, so the header is never read.
        // false: no claim type, and the header path is closed.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                AnswerAllExcept(builder, null);
                builder.UseTenancy(options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = withClaimType;
                    options.ClaimType = withClaimType ? "tenant_id" : null;
                });
                builder.RequireProductionProfile();
            });

        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.UnverifiedTenantHeader)} is satisfied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Registered_role_policies_answer_the_role_decision_and_name_the_missing_ones_when_not()
    {
        await using (var answered = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, null);
                builder.RequireProductionProfile();
            }))
        {
            answered.Logs.Entries.ShouldContain(
                entry => entry.Contains($"{nameof(TraconProductionRisk.UnregisteredRolePolicies)} is satisfied", StringComparison.Ordinal));
        }

        // Two of the three: the message counts what is missing and names exactly those.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExceptThese(builder, TraconProductionRisk.UnregisteredRolePolicies);
                    TestAuthenticationHandler.Add(builder.Services)
                        .AddAuthorizationBuilder()
                        .AddPolicy(TraconPolicies.Reader, static policy => policy.RequireAssertion(static _ => true));
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain("2 of the 3 role policies are not registered");
        exception.Message.ShouldContain(TraconPolicies.Operator);
        exception.Message.ShouldContain(TraconPolicies.Admin);
    }

    [Fact]
    public async Task Mapping_Tracon_twice_leaves_the_role_decision_open_once_and_naming_the_missing_policies_once()
    {
        // Each MapTracon call adds a check and the strictest answer wins, so a second call must neither
        // answer for the first nor repeat its finding.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExceptThese(builder, TraconProductionRisk.UnregisteredRolePolicies);
                    TestAuthenticationHandler.Add(builder.Services)
                        .AddAuthorizationBuilder()
                        .AddPolicy(TraconPolicies.Reader, static policy => policy.RequireAssertion(static _ => true));
                    builder.RequireProductionProfile();
                },
                configureAfterMap: static app => app.MapTracon("/second")));

        exception.Message.Split("2 of the 3 role policies are not registered").Length.ShouldBe(2);
    }

    [Fact]
    public async Task Requiring_role_policies_stops_the_host_at_the_mapping_before_the_profile_is_read()
    {
        // With RequireRolePolicies on, a missing policy is refused by MapTracon itself (the profile is not asked).
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExceptThese(builder, TraconProductionRisk.UnregisteredRolePolicies);
                    TestAuthenticationHandler.Add(builder.Services);
                    builder.RequireProductionProfile();
                },
                configureEndpoints: static options => options.RequireRolePolicies = true));

        exception.Message.ShouldContain("RequireRolePolicies is on");
        exception.Message.ShouldContain(TraconPolicies.Reader);
        exception.Message.ShouldNotContain(nameof(TraconProductionRisk.UnregisteredRolePolicies));
    }

    [Fact]
    public async Task A_host_that_never_maps_Tracon_is_not_asked_about_role_policies()
    {
        // No MapTracon, so nothing learned which policies exist: the decision has no check and is reported
        // as not applicable. The role policies are an HTTP surface question.
        var logs = new RecordingLoggerProvider();

        using var host = BuildHostWithoutHttp(
            static builder =>
            {
                AnswerAllExcept(builder, null);
                builder.RequireProductionProfile();
            },
            logs);

        await host.StartAsync(TestContext.Current.CancellationToken);

        logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.UnregisteredRolePolicies)} is not applicable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_applications_tool_authorization_handler_answers_the_tool_decision()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, null);
                builder.RequireProductionProfile();
            });

        host.Services.GetRequiredService<IToolAuthorizationHandler>().ShouldBeOfType<StubToolAuthorizationHandler>();
        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.UncheckedToolCalls)} is satisfied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_tool_decision_is_asked_of_a_single_tenant_host_too()
    {
        // Tool authorization does not depend on tenants.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExceptThese(builder, TraconProductionRisk.UncheckedToolCalls, TraconProductionRisk.SingleTenant);
                    builder.RequireProductionProfile(static profile => profile.Accept(TraconProductionRisk.SingleTenant));
                }));

        exception.Message.ShouldContain($"  {nameof(TraconProductionRisk.UncheckedToolCalls)}");
        exception.Message.ShouldContain(nameof(AllowAllToolAuthorizationHandler));
    }

    [Fact]
    public async Task Requiring_a_tenant_tool_policy_answers_the_tool_decision_without_a_handler_of_the_applications_own()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.UncheckedToolCalls);
                builder.Services.Configure<TraconOptions>(static options => options.Tools.RequireTenantPolicy = true);
                builder.RequireProductionProfile();
            });

        // The handler is still Tracon's built-in one: the switch is the answer, and the log names the setting.
        host.Services.GetRequiredService<IToolAuthorizationHandler>().ShouldBeOfType<AllowAllToolAuthorizationHandler>();
        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.UncheckedToolCalls)} is satisfied", StringComparison.Ordinal)
                     && entry.Contains("Tracon:Tools:RequireTenantPolicy", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_tool_decision_failure_names_both_ways_to_answer_it()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.UncheckedToolCalls);
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain("register your own IToolAuthorizationHandler");
        exception.Message.ShouldContain("Tracon:Tools:RequireTenantPolicy");
    }

    [Fact]
    public async Task The_audit_chain_key_decision_is_not_applicable_while_the_audit_log_is_the_in_memory_one()
    {
        // The in-memory chain lives in the process and goes with it: no one writes to a table behind the host's
        // back. Reporting the decision as open would make every default host stop under the profile.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExceptThese(builder, TraconProductionRisk.UnkeyedAuditChain);
                builder.Services.AddSingleton<IAuditLog>(static provider => new InMemoryAuditLog(provider.GetRequiredService<ITenantContext>()));
                builder.RequireProductionProfile();
            });

        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.UnkeyedAuditChain)} is not applicable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_database_audit_log_with_no_key_names_the_setting_and_the_key_section_and_no_value()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.UnkeyedAuditChain);
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain($"  {nameof(TraconProductionRisk.UnkeyedAuditChain)}");
        exception.Message.ShouldContain("Tracon:Audit:ChainKeyId");
        exception.Message.ShouldContain("Tracon:AuditChainKeys:<id>");
    }

    [Fact]
    public async Task A_database_audit_log_with_a_key_satisfies_the_audit_chain_key_decision()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, null);
                builder.RequireProductionProfile();
            });

        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.UnkeyedAuditChain)} is satisfied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_restart_decision_is_asked_with_its_setting_and_what_the_state_lives_in()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, TraconProductionRisk.OrphanedRunsAfterRestart);
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain(nameof(TraconProductionRisk.OrphanedRunsAfterRestart));
        exception.Message.ShouldContain("Tracon:RunReconciliation:Enabled");
        exception.Message.ShouldContain("SQLite file");
        exception.Message.ShouldContain("Running");
    }

    [Fact]
    public async Task Turning_reconciliation_on_answers_the_restart_decision()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, null);
                Open(builder, TraconProductionRisk.OrphanedRunsAfterRestart);
                AnswerRestartReconciliation(builder);
                builder.RequireProductionProfile();
            });

        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.OrphanedRunsAfterRestart)} is satisfied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_restart_decision_can_be_accepted_by_name()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, TraconProductionRisk.OrphanedRunsAfterRestart);
                builder.RequireProductionProfile(static profile => profile.Accept(TraconProductionRisk.OrphanedRunsAfterRestart));
            });

        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.OrphanedRunsAfterRestart)} is accepted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_host_on_the_in_memory_stores_is_not_asked_the_restart_decision()
    {
        // A restart takes every row with it, so no row is left Running and there is nothing to decide.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, null);
                builder.RequireProductionProfile();
            });

        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.OrphanedRunsAfterRestart)} is not applicable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_host_on_a_shared_in_memory_SQLite_database_is_not_asked_the_restart_decision()
    {
        // The provider is the real one: a shared in-memory database is a supported setup and dies with the process,
        // so a restart leaves no run Running and there is nothing to decide.
        var connectionString = $"Data Source=file:profile-restart-{Guid.NewGuid():N}?mode=memory&cache=shared";

        // A shared in-memory database lives only while a connection to it is open, and other tests of this assembly clear
        // every pooled SQLite connection of the process (TempSqliteDatabase does, as this class's file test does). A host that
        // starts at that moment lost its database and stopped with "no such table"; measured: with a clear every millisecond
        // all of 15 starts failed, with this connection held none did. The connection is not pooled, so a clear cannot reach it.
        await using var keeper = new Microsoft.Data.Sqlite.SqliteConnection($"{connectionString};Pooling=False");
        await keeper.OpenAsync(TestContext.Current.CancellationToken);

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                AnswerAllExcept(builder, null);
                builder.UseSqlite(options => options.ConnectionString = connectionString);
                builder.RequireProductionProfile();
            });

        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.OrphanedRunsAfterRestart)} is not applicable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_host_on_a_SQLite_file_is_asked_the_restart_decision()
    {
        var path = Path.Combine(Path.GetTempPath(), $"profile-restart-{Guid.NewGuid():N}.db");

        try
        {
            var exception = await Should.ThrowAsync<InvalidOperationException>(
                async () => await TraconTestHost.StartAsync(
                    configureTracon: builder =>
                    {
                        AnswerAllExcept(builder, TraconProductionRisk.OrphanedRunsAfterRestart);
                        builder.UseSqlite(options => options.ConnectionString = $"Data Source={path}");
                        builder.RequireProductionProfile();
                    }));

            exception.Message.ShouldContain($"  {nameof(TraconProductionRisk.OrphanedRunsAfterRestart)}");
            exception.Message.ShouldContain("SQLite file");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>The audit log here is the one <c>UseSqlite</c> registers; the tests above put a stand-in in its place.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_on_a_SQLite_file_is_asked_for_an_audit_chain_key(bool withKey)
    {
        var path = Path.Combine(Path.GetTempPath(), $"profile-audit-{Guid.NewGuid():N}.db");

        async Task StartAndStopAsync()
        {
            await using var host = await TraconTestHost.StartAsync(
                configureTracon: builder =>
                {
                    AnswerAllExceptThese(builder, withKey ? [] : [TraconProductionRisk.UnkeyedAuditChain]);
                    AnswerRestartReconciliation(builder);
                    builder.UseSqlite(options => options.ConnectionString = $"Data Source={path}");
                    builder.RequireProductionProfile();
                });

            host.Logs.Entries.ShouldContain(
                entry => entry.Contains($"{nameof(TraconProductionRisk.UnkeyedAuditChain)} is satisfied", StringComparison.Ordinal));
        }

        try
        {
            if (withKey)
            {
                await StartAndStopAsync();

                return;
            }

            var exception = await Should.ThrowAsync<InvalidOperationException>(StartAndStopAsync);

            exception.Message.ShouldContain($"  {nameof(TraconProductionRisk.UnkeyedAuditChain)}");
            exception.Message.ShouldContain("Tracon:Audit:ChainKeyId");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                File.Delete(file);
            }
        }
    }

    [Fact]
    public async Task A_host_that_declares_two_instances_is_asked_the_instance_decision_and_not_the_restart_one()
    {
        // UnreconciledRuns asks the same setting for this case and says the same of a run whose instance died: asking
        // both would need two Accept lines for one setting, and stop a host that already answered the first.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, null);
                    builder.UseMcp();
                    DeclareInstances(builder, 2);
                    AnswerInstanceShape(builder, except: TraconProductionRisk.UnreconciledRuns);
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain($"  {nameof(TraconProductionRisk.UnreconciledRuns)}");
        exception.Message.ShouldNotContain($"  {nameof(TraconProductionRisk.OrphanedRunsAfterRestart)}");
    }

    /// <summary>
    /// The decisions that exist only for a deployment that declared more than one instance.
    /// </summary>
    private static readonly TraconProductionRisk[] InstanceRisks =
    [
        TraconProductionRisk.InstanceLocalState,
        TraconProductionRisk.UnreconciledRuns,
        TraconProductionRisk.UnelectedBackgroundWork,
        TraconProductionRisk.InstanceLocalRateLimit,
        TraconProductionRisk.InstanceLocalMcpTokens,
    ];

    [Fact]
    public async Task A_host_that_declares_two_instances_and_answers_nothing_is_asked_every_instance_decision()
    {
        // Every other decision is answered, so the message can only be about the instance shape. Reporting
        // only the first open decision would turn five failures into five restarts.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    AnswerAllExcept(builder, null);
                    builder.UseMcp();
                    DeclareInstances(builder, 2);
                    builder.RequireProductionProfile();
                }));

        foreach (var risk in InstanceRisks)
        {
            exception.Message.ShouldContain($"  {risk}");
        }

        exception.Message.ShouldContain("5 production decisions");
        exception.Message.ShouldContain("2 instances are declared");
    }

    [Theory]
    [InlineData(TraconProductionRisk.InstanceLocalState)]
    [InlineData(TraconProductionRisk.UnreconciledRuns)]
    [InlineData(TraconProductionRisk.UnelectedBackgroundWork)]
    [InlineData(TraconProductionRisk.InstanceLocalRateLimit)]
    [InlineData(TraconProductionRisk.InstanceLocalMcpTokens)]
    public async Task One_instance_decision_left_open_stops_the_host_and_names_only_it(TraconProductionRisk left)
    {
        // Four of the five are answered, so the failure can only be about the one left behind. A single test
        // that leaves all five open would pass even if four of the checks were broken.
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await TraconTestHost.StartAsync(
                configureTracon: builder =>
                {
                    AnswerAllExcept(builder, null);
                    builder.UseMcp();
                    DeclareInstances(builder, 2);
                    AnswerInstanceShape(builder, except: left);
                    builder.RequireProductionProfile();
                }));

        exception.Message.ShouldContain($"  {left}");
        exception.Message.ShouldContain("1 production decision is");

        foreach (var answered in InstanceRisks.Where(risk => risk != left))
        {
            exception.Message.ShouldNotContain($"  {answered}");
        }
    }

    [Fact]
    public async Task A_host_that_declares_two_instances_and_answers_every_decision_starts()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, null);
                builder.UseMcp();
                DeclareInstances(builder, 2);
                AnswerInstanceShape(builder, except: null);
                builder.RequireProductionProfile();
            });

        using var response = await host.Client.GetAsync("/tracon/api/meta", TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.InstanceLocalState)} is satisfied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_instance_decision_can_be_accepted_by_name()
    {
        // The deployment runs two instances and carries the per-instance rate limit knowingly. The acceptance
        // is a decision, so it is logged by name, like every other accepted risk.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, null);
                builder.UseMcp();
                DeclareInstances(builder, 2);
                AnswerInstanceShape(builder, except: TraconProductionRisk.InstanceLocalRateLimit);
                builder.RequireProductionProfile(static profile => profile.Accept(TraconProductionRisk.InstanceLocalRateLimit));
            });

        host.Logs.Entries.ShouldContain(
            entry => entry.Contains($"{nameof(TraconProductionRisk.InstanceLocalRateLimit)} is accepted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_host_that_declares_one_instance_is_not_asked_the_instance_decisions()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                AnswerAllExcept(builder, null);
                builder.UseMcp();
                DeclareInstances(builder, 1);
                builder.RequireProductionProfile();
            });

        foreach (var risk in InstanceRisks)
        {
            host.Logs.Entries.ShouldContain(
                entry => entry.Contains($"{risk} is not applicable", StringComparison.Ordinal),
                $"{risk} must be reported as not applicable, not asked.");
        }
    }

    private static void DeclareInstances(ITraconBuilder builder, int instances)
        => builder.Services.Configure<TraconOptions>(options => options.Deployment.Instances = instances);

    /// <summary>
    /// Answers the five instance decisions with the setting each one asks for, except the one that is left open.
    /// </summary>
    private static void AnswerInstanceShape(ITraconBuilder builder, TraconProductionRisk? except)
    {
        var services = builder.Services;

        if (except != TraconProductionRisk.InstanceLocalState)
        {
            services.Replace(ServiceDescriptor.Singleton(StateSharing.DatabaseServer("PostgreSQL")));
        }

        if (except != TraconProductionRisk.UnreconciledRuns)
        {
            services.Configure<RunReconciliationOptions>(static options => options.Enabled = true);
        }

        if (except != TraconProductionRisk.UnelectedBackgroundWork)
        {
            services.Configure<SingletonExecutionOptions>(static options => options.Enabled = true);
        }

        if (except != TraconProductionRisk.InstanceLocalRateLimit)
        {
            services.Configure<TraconRateLimitOptions>(static options => options.Scope = RateLimitScope.Deployment);
        }

        if (except != TraconProductionRisk.InstanceLocalMcpTokens)
        {
            services.AddSingleton<IDistributedCache, SharedCacheStub>();
            services.AddSingleton(McpOAuthKit.Protector());
            services.Configure<TraconMcpOptions>(static options => options.OAuthTokenStore = McpOAuthTokenStore.DistributedCache);
        }
    }

    private static void AnswerAllExcept(ITraconBuilder builder, TraconProductionRisk? left)
        => AnswerAllExceptThese(builder, left is { } one ? [one] : []);

    private static void AnswerAllExceptThese(ITraconBuilder builder, params TraconProductionRisk[] left)
    {
        foreach (var risk in Enum.GetValues<TraconProductionRisk>())
        {
            if (left.Contains(risk))
            {
                continue;
            }

            Answer(builder, risk);
        }

        foreach (var risk in left)
        {
            Open(builder, risk);
        }
    }

    private static void Answer(ITraconBuilder builder, TraconProductionRisk risk)
    {
        switch (risk)
        {
            case TraconProductionRisk.SingleTenant:
                builder.Services.AddSingleton<ITenantContext, StubTenantContext>();
                break;

            case TraconProductionRisk.UnownedSessions:
                builder.Services.Configure<TraconSessionOwnershipOptions>(static options => options.Enabled = true);
                break;

            case TraconProductionRisk.UnencryptedContentAtRest:
                // The protector is what the stores ask, so one is registered, not only switched on by the flag. It is a
                // protector of the test's own: the host here keeps its state in memory or only claims a database (see
                // Open), and the protector Tracon ships would be asked for a key value once a database is claimed.
                builder.AddContentProtection<ReportingOnProtector>();
                break;

            case TraconProductionRisk.UninspectedContent:
                builder.AddPatternContentGuard();
                break;

            case TraconProductionRisk.UnlimitedRequestRate:
                builder.Services.Configure<TraconRateLimitOptions>(static options => options.Enabled = true);
                break;

            case TraconProductionRisk.UnboundedRetention:
                builder.Services.Configure<TraconRetentionOptions>(static options => options.Enabled = true);
                break;

            case TraconProductionRisk.UnregisteredRolePolicies:
                TestAuthenticationHandler.Add(builder.Services)
                    .AddAuthorizationBuilder()
                    .AddPolicy(TraconPolicies.Reader, static policy => policy.RequireAssertion(static _ => true))
                    .AddPolicy(TraconPolicies.Operator, static policy => policy.RequireAssertion(static _ => true))
                    .AddPolicy(TraconPolicies.Admin, static policy => policy.RequireAssertion(static _ => true));
                break;

            case TraconProductionRisk.UncheckedToolCalls:
                builder.Services.AddSingleton<IToolAuthorizationHandler, StubToolAuthorizationHandler>();
                break;

            case TraconProductionRisk.UnrestrictedTenantEgress:
                builder.Services.Configure<TraconTenantProviderOptions>(static options => options.RequireEgressPolicy = true);
                break;

            case TraconProductionRisk.UnverifiedTenantHeader:
                // Nothing to answer: no check carries this decision unless UseTenancy was called, and a
                // host that never opened the header path has no header to verify.
                break;

            case TraconProductionRisk.UnlimitedTenantWorkflows:
                builder.UseWorkflows(static options => options.MaxConcurrentRunsPerTenant = 2);
                break;

            case TraconProductionRisk.UnkeyedAuditChain:
                // The decision is asked only of an audit log that is not the in-memory one, and answered by
                // a key in the ring. The ring is handed in whole: the key VALUES come from configuration,
                // which this host does not have, and a registered ring wins over the one AddTracon builds.
                Open(builder, TraconProductionRisk.UnkeyedAuditChain);
                builder.Services.AddSingleton(AuditChainKeyRing.Create(
                    "test",
                    new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["test"] = new byte[32] }));
                break;

            case TraconProductionRisk.InstanceLocalState:
            case TraconProductionRisk.UnreconciledRuns:
            case TraconProductionRisk.UnelectedBackgroundWork:
            case TraconProductionRisk.InstanceLocalRateLimit:
            case TraconProductionRisk.InstanceLocalMcpTokens:
                // Asked only of a host that declared more than one instance, and this host declared one:
                // nothing to answer. The tests that declare two answer them through AnswerInstanceShape.
                break;

            case TraconProductionRisk.UnauthenticatedLocalOperator:
                // The endpoint options are built by MapTracon, so the answer travels to it through the host.
                builder.Services.AddSingleton(new TestEndpointOptionsSetup(static options => options.AuthToken = "profile-test-token"));
                break;

            case TraconProductionRisk.UnenforcedQuotaOnStoreFailure:
                builder.Services.Configure<TraconQuotaOptions>(static options => options.AllowOnStoreFailure = false);
                break;

            case TraconProductionRisk.OrphanedRunsAfterRestart:
                // Asked only of a host whose state outlives the process, and this host keeps it in memory:
                // nothing to answer. The tests that open it answer it through AnswerRestartReconciliation.
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(risk), risk, "Unknown production risk.");
        }
    }

    /// <summary>
    /// Composes what a decision needs in order to be ASKED. Most decisions are open on the bare
    /// defaults, so they need nothing; two are not asked at all until their module is in the chain.
    /// </summary>
    private static void Open(ITraconBuilder builder, TraconProductionRisk risk)
    {
        switch (risk)
        {
            case TraconProductionRisk.UnverifiedTenantHeader:
                builder.UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                });
                break;

            case TraconProductionRisk.UnlimitedTenantWorkflows:
                builder.UseWorkflows();
                break;

            case TraconProductionRisk.UnkeyedAuditChain:
                builder.Services.AddSingleton<IAuditLog, DatabaseLikeAuditLog>();
                break;

            case TraconProductionRisk.OrphanedRunsAfterRestart:
                // What the SQLite provider registers: state that is still there when the next process starts.
                builder.Services.Replace(ServiceDescriptor.Singleton(StateSharing.SqliteFile));
                break;
        }
    }

    private static void AnswerRestartReconciliation(ITraconBuilder builder)
        => builder.Services.Configure<RunReconciliationOptions>(static options => options.Enabled = true);

    /// <summary>Puts one decision back on its permissive default.</summary>
    private static void Leave(ITraconBuilder builder, TraconProductionRisk risk)
    {
        switch (risk)
        {
            case TraconProductionRisk.UnownedSessions:
                builder.Services.Configure<TraconSessionOwnershipOptions>(static options => options.Enabled = false);
                break;

            case TraconProductionRisk.UnboundedRetention:
                builder.Services.Configure<TraconRetentionOptions>(static options => options.Enabled = false);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(risk), risk, "Only flag-shaped decisions can be undone.");
        }
    }

    private static IHost BuildHostWithoutHttp(Action<ITraconBuilder> configureTracon, RecordingLoggerProvider? logs = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());

        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
            builder.Logging.SetMinimumLevel(LogLevel.Trace);
        }

        var tracon = builder.Services.AddTracon();
        tracon.AddModelProvider(new Tracon.Testing.FakeModelProvider("echo").EchoesUserMessage());
        configureTracon(tracon);

        return builder.Build();
    }

    /// <summary>A cache whose type is not the in-process one, so the check treats it as shared. Never called.</summary>
    private sealed class SharedCacheStub : IDistributedCache
    {
        public byte[]? Get(string key) => null;

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult<byte[]?>(null);

        public void Refresh(string key)
        {
        }

        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

        public void Remove(string key)
        {
        }

        public Task RemoveAsync(string key, CancellationToken token = default) => Task.CompletedTask;

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
        {
        }

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
            => Task.CompletedTask;
    }

    private sealed class StubTenantContext : ITenantContext
    {
        public string TenantId => "stub-tenant";
    }

    /// <summary>
    /// An audit log that is not Tracon's in-memory one, so the chain key decision is asked. It keeps its
    /// entries in memory like the default; only its TYPE differs, which is all the check reads.
    /// </summary>
    private sealed class DatabaseLikeAuditLog : IAuditLog
    {
        private readonly InMemoryAuditLog _inner = new();

        public ValueTask WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
            => _inner.WriteAsync(entry, cancellationToken);

        public ValueTask<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => _inner.QueryAsync(query, cancellationToken);

        public ValueTask<AuditChainVerification> VerifyChainAsync(AuditChainQuery query, CancellationToken cancellationToken = default)
            => _inner.VerifyChainAsync(query, cancellationToken);
    }

    private sealed class StubToolAuthorizationHandler : IToolAuthorizationHandler
    {
        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(
            ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ToolAuthorizationResult.Allow());
    }

    private class ReportingOnProtector : IContentProtector
    {
        public virtual bool IsEnabled => true;

        public string Protect(string plaintext) => plaintext;

        public string Unprotect(string stored) => stored;

        public byte[] ProtectBytes(ReadOnlySpan<byte> plaintext) => plaintext.ToArray();

        public byte[] UnprotectBytes(ReadOnlySpan<byte> stored) => stored.ToArray();
    }

    private sealed class ReportingOffProtector : ReportingOnProtector
    {
        public override bool IsEnabled => false;
    }

    private sealed class StricterRetentionCheck : IProductionProfileCheck
    {
        public TraconProductionRisk Risk => TraconProductionRisk.UnboundedRetention;

        public ProductionProfileResult Evaluate(IServiceProvider services)
            => ProductionProfileResult.Permissive(
                "Contoso:Archive:Enabled",
                "the archive job is not scheduled",
                "schedule the archive job");
    }
}
