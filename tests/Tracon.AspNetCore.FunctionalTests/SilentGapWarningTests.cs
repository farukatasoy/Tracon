using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A Production installation that leaves content moderation or data retention
/// disabled says so on the server side - the same
/// silent-gap rationale as <see cref="NonPersistentStorageWarningTests"/>.
/// </summary>
/// <remarks>
/// These run at the functional level for the same reason as the storage
/// warning: the behavior crosses the DI and hosting boundary (which
/// registrations the container resolved, which environment the host reports).
/// </remarks>
public sealed class SilentGapWarningTests
{
    private const string ContentGuardFragment = "no IContentGuard registered";
    private const string RetentionFragment = "data retention disabled";

    [Fact]
    public async Task Production_with_no_content_guard_warns_exactly_once()
    {
        await using var host = await TraconTestHost.StartAsync(environment: Environments.Production);

        var matches = host.Logs.Entries
            .Where(entry => entry.Contains(ContentGuardFragment, StringComparison.Ordinal))
            .ToList();

        matches.Count.ShouldBe(1);
        matches[0].ShouldStartWith($"{LogLevel.Warning} {nameof(Tracon)}.{nameof(SilentGapWarningService)}");
    }

    [Fact]
    public async Task Development_with_no_content_guard_stays_quiet()
    {
        await using var host = await TraconTestHost.StartAsync(environment: Environments.Development);

        host.Logs.AllText.ShouldNotContain(ContentGuardFragment);
    }

    [Fact]
    public async Task A_registered_content_guard_stays_quiet_in_Production()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder.AddPatternContentGuard(),
            environment: Environments.Production);

        host.Logs.AllText.ShouldNotContain(ContentGuardFragment);
    }

    [Fact]
    public async Task Production_with_retention_disabled_warns_exactly_once()
    {
        await using var host = await TraconTestHost.StartAsync(environment: Environments.Production);

        var matches = host.Logs.Entries
            .Where(entry => entry.Contains(RetentionFragment, StringComparison.Ordinal))
            .ToList();

        matches.Count.ShouldBe(1);
        matches[0].ShouldStartWith($"{LogLevel.Warning} {nameof(Tracon)}.{nameof(SilentGapWarningService)}");
    }

    [Fact]
    public async Task The_retention_warning_says_a_job_deletes_and_nothing_schedules_it()
    {
        await using var host = await TraconTestHost.StartAsync(environment: Environments.Production);

        var entry = host.Logs.Entries
            .Single(candidate => candidate.Contains(RetentionFragment, StringComparison.Ordinal));

        entry.ShouldContain("tracon.retention", Case.Sensitive);
        entry.ShouldContain("nothing schedules it", Case.Sensitive);
        entry.ShouldContain("tracon.retention.fanout", Case.Sensitive);
        entry.ShouldContain("only the tenant it was queued for", Case.Sensitive);
    }

    [Fact]
    public async Task Development_with_retention_disabled_stays_quiet()
    {
        await using var host = await TraconTestHost.StartAsync(environment: Environments.Development);

        host.Logs.AllText.ShouldNotContain(RetentionFragment);
    }

    [Fact]
    public async Task Retention_enabled_stays_quiet_in_Production()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => services.Configure<TraconRetentionOptions>(options => options.Enabled = true),
            environment: Environments.Production);

        host.Logs.AllText.ShouldNotContain(RetentionFragment);
    }

    [Fact]
    public async Task Tenant_wide_policies_that_bound_every_target_keep_Production_quiet()
    {
        var store = await SeededRetentionStoreAsync(BoundedTargets());

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<IRetentionPolicyStore>(store)),
            environment: Environments.Production);

        host.Logs.AllText.ShouldNotContain(RetentionFragment);
    }

    [Fact]
    public async Task A_target_no_tenant_wide_policy_bounds_still_warns_in_Production()
    {
        var targets = BoundedTargets();
        var store = await SeededRetentionStoreAsync(targets.Skip(1).ToArray());

        // A tenant's own policy is that tenant's choice, not the deployment's.
        await store.SavePolicyAsync(Policy("acme", targets[0]), TestContext.Current.CancellationToken);

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<IRetentionPolicyStore>(store)),
            environment: Environments.Production);

        host.Logs.Entries.Count(entry => entry.Contains(RetentionFragment, StringComparison.Ordinal)).ShouldBe(1);
    }

    private const string AuditChainFragment = "writes its audit trail to a store, not to process memory, without a chain key";

    [Fact]
    public async Task An_audit_trail_in_a_store_without_a_chain_key_warns_once_in_Production()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<IAuditLog, StoredAuditLog>()),
            environment: Environments.Production);

        var matches = host.Logs.Entries
            .Where(entry => entry.Contains(AuditChainFragment, StringComparison.Ordinal))
            .ToList();

        matches.Count.ShouldBe(1);
        matches[0].ShouldStartWith($"{LogLevel.Warning} {nameof(Tracon)}.{nameof(SilentGapWarningService)}");
        matches[0].ShouldContain("Tracon:Audit:ChainKeyId", Case.Sensitive);
        matches[0].ShouldContain("a migrator or a worker", Case.Sensitive);
    }

    [Fact]
    public async Task An_audit_trail_in_a_store_with_a_chain_key_stays_quiet_in_Production()
    {
        var keys = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["k1"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
            })
            .Build();

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAuditLog, StoredAuditLog>());
                services.Replace(ServiceDescriptor.Singleton(AuditChainKeyRing.FromConfiguration("k1", keys)));
            },
            environment: Environments.Production);

        host.Logs.AllText.ShouldNotContain(AuditChainFragment);
    }

    [Fact]
    public async Task The_in_memory_audit_trail_and_Development_stay_quiet_about_the_chain_key()
    {
        await using (var production = await TraconTestHost.StartAsync(environment: Environments.Production))
        {
            production.Logs.AllText.ShouldNotContain(AuditChainFragment);
        }

        await using var development = await TraconTestHost.StartAsync(
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<IAuditLog, StoredAuditLog>()),
            environment: Environments.Development);

        development.Logs.AllText.ShouldNotContain(AuditChainFragment);
    }

    /// <summary>An audit log that is not the in-memory one, standing for a database-backed log.</summary>
    private sealed class StoredAuditLog : IAuditLog
    {
        private readonly InMemoryAuditLog _inner = new();

        public ValueTask WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
            => _inner.WriteAsync(entry, cancellationToken);

        public ValueTask<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => _inner.QueryAsync(query, cancellationToken);

        public ValueTask<AuditChainVerification> VerifyChainAsync(AuditChainQuery query, CancellationToken cancellationToken = default)
            => _inner.VerifyChainAsync(query, cancellationToken);
    }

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
}
