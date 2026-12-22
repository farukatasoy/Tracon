using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tracon.Core.UnitTests.Fakes;
using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Attachments;

/// <summary>The one deleter of provider copies: what it deletes, what it keeps and what it gives up on.</summary>
public sealed class ProviderFileReaperTests
{
    private const string KeyName = "Tracon:ProviderKeys:tenant-a:Files";

    [Fact]
    public async Task One_copy_that_cannot_be_deleted_does_not_stop_the_others_and_waits_before_it_is_tried_again()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        var stuck = await CopyAsync(fixture, fixture.AttachmentId, "file-stuck");
        var other = await fixture.AddAsync();
        await CopyAsync(fixture, other, "file-fine");
        await fixture.Attachments.DeleteAsync(ProviderFileFixture.Tenant, fixture.AttachmentId, TestContext.Current.CancellationToken);
        await fixture.Attachments.DeleteAsync(ProviderFileFixture.Tenant, other, TestContext.Current.CancellationToken);
        fixture.Gateway.Delete = static fileId => string.Equals(fileId, "file-stuck", StringComparison.Ordinal)
            ? throw new TraconException("The delete failed with HTTP 500.")
            : ProviderFileDeletion.Deleted;
        var reaper = Reaper(fixture);

        await reaper.TickAsync(TestContext.Current.CancellationToken);
        await reaper.TickAsync(TestContext.Current.CancellationToken);

        fixture.Gateway.Deletes.Select(static delete => delete.FileId).ShouldBe(["file-stuck", "file-fine"], ignoreOrder: true);

        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        await reaper.TickAsync(TestContext.Current.CancellationToken);
        fixture.Gateway.Deletes.Count(static delete => string.Equals(delete.FileId, "file-stuck", StringComparison.Ordinal)).ShouldBe(2);
        (await RecordAsync(fixture, stuck)).DeleteAttempts.ShouldBe(2);
    }

    [Fact]
    public async Task A_copy_that_keeps_failing_is_abandoned_at_the_ceiling_and_written_to_the_audit_trail()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        await CopyAsync(fixture, fixture.AttachmentId, "file-abandoned");
        await fixture.Attachments.DeleteAsync(ProviderFileFixture.Tenant, fixture.AttachmentId, TestContext.Current.CancellationToken);
        fixture.Gateway.Delete = static _ => throw new TraconException("The delete failed with HTTP 401.");
        var audit = new InMemoryAuditLog();
        var reaper = Reaper(fixture, audit: audit, maxAttempts: 2);

        for (var pass = 0; pass < 4; pass++)
        {
            await reaper.TickAsync(TestContext.Current.CancellationToken);
            fixture.Clock.Advance(TimeSpan.FromHours(2));
        }

        fixture.Gateway.Deletes.Count.ShouldBe(2, "An abandoned copy is not tried again.");
        var entry = (await audit.QueryAsync(new AuditQuery { TenantId = ProviderFileFixture.Tenant }, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();
        entry.Action.ShouldBe("provider_file.abandoned");
        entry.Entity.ShouldBe($"attachment:{fixture.AttachmentId}");
        entry.After.ShouldNotBeNull().ShouldContain("file-abandoned");
        entry.After.ShouldContain("HTTP 401");
    }

    [Fact]
    public async Task A_copy_at_another_address_is_not_touched()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        var row = await CopyAsync(fixture, fixture.AttachmentId, "file-moved");
        await fixture.Attachments.DeleteAsync(ProviderFileFixture.Tenant, fixture.AttachmentId, TestContext.Current.CancellationToken);
        fixture.Gateway.Endpoint = "https://elsewhere.example/v1/";

        await Reaper(fixture).TickAsync(TestContext.Current.CancellationToken);

        fixture.Gateway.Deletes.ShouldBeEmpty("A key is never sent to an address the copy was not uploaded to.");
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        (await RecordAsync(fixture, row)).DeleteAttempts.ShouldBe(1);
    }

    /// <summary>
    /// "Not found" proves a copy is gone only to the key that could see it: after the tenant's binding was rewritten the
    /// new key may belong to another account.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Not_found_removes_the_row_only_for_the_key_that_uploaded_it(bool rewritten, bool removed)
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        var bindings = new InMemoryTenantProviderBindingStore(fixture.Clock);
        var uploadedUnder = await BindAsync(bindings, fixture);

        if (rewritten)
        {
            fixture.Clock.Advance(TimeSpan.FromDays(1));
            await BindAsync(bindings, fixture);
        }

        var key = fixture.Key() with
        {
            CredentialScope = ProviderCredentialScope.Tenant,
            CredentialRevision = ProviderFileResolver.Revision(uploadedUnder),
        };
        var row = await CopyAsync(fixture, key, "file-tenant");
        await fixture.Attachments.DeleteAsync(ProviderFileFixture.Tenant, fixture.AttachmentId, TestContext.Current.CancellationToken);
        fixture.Gateway.Delete = static _ => ProviderFileDeletion.NotFound;

        await Reaper(fixture, bindings).TickAsync(TestContext.Current.CancellationToken);

        fixture.Gateway.Deletes.ShouldHaveSingleItem().Key.ShouldBe("tenant-key");
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        var left = await fixture.Files.ClaimOrphansAsync(10, TimeSpan.Zero, TestContext.Current.CancellationToken);
        left.Any(record => record.Id == row).ShouldBe(!removed);
    }

    /// <summary>
    /// A copy the provider refused may live on in another account the key behind the same name moved to, so "not found"
    /// proves nothing about it: the row stays, is retried and is in the end given up and audited.
    /// </summary>
    [Fact]
    public async Task A_copy_the_provider_refused_is_not_taken_for_gone()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        var row = await CopyAsync(fixture, fixture.AttachmentId, "file-refused");
        await fixture.Files.ReleaseAsync(ProviderFileFixture.Tenant, row, stale: true, TestContext.Current.CancellationToken);
        fixture.Gateway.Delete = static _ => ProviderFileDeletion.NotFound;
        var audit = new InMemoryAuditLog();
        var reaper = Reaper(fixture, audit: audit, maxAttempts: 2);

        for (var pass = 0; pass < 4; pass++)
        {
            await reaper.TickAsync(TestContext.Current.CancellationToken);
            fixture.Clock.Advance(TimeSpan.FromHours(2));
        }

        fixture.Gateway.Deletes.Count.ShouldBe(2);
        (await audit.QueryAsync(new AuditQuery { TenantId = ProviderFileFixture.Tenant }, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem().Action.ShouldBe("provider_file.abandoned");
    }

    [Fact]
    public async Task A_tenant_copy_whose_binding_is_gone_is_kept_and_nothing_is_sent()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        var bindings = new InMemoryTenantProviderBindingStore(fixture.Clock);
        var row = await CopyAsync(fixture, fixture.Key() with { CredentialScope = ProviderCredentialScope.Tenant }, "file-unbound");
        await fixture.Attachments.DeleteAsync(ProviderFileFixture.Tenant, fixture.AttachmentId, TestContext.Current.CancellationToken);

        await Reaper(fixture, bindings).TickAsync(TestContext.Current.CancellationToken);

        fixture.Gateway.Deletes.ShouldBeEmpty("The setup key never deletes a tenant's copy.");
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        (await OrphanAsync(fixture, row)).DeleteAttempts.ShouldBe(1);
    }

    [Fact]
    public async Task A_copy_of_a_provider_that_is_not_registered_is_kept()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        var row = await CopyAsync(fixture, fixture.Key() with { Provider = "gone" }, "file-gone");
        await fixture.Attachments.DeleteAsync(ProviderFileFixture.Tenant, fixture.AttachmentId, TestContext.Current.CancellationToken);

        await Reaper(fixture).TickAsync(TestContext.Current.CancellationToken);

        fixture.Gateway.Deletes.ShouldBeEmpty();
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        (await OrphanAsync(fixture, row)).DeleteAttempts.ShouldBe(1);
    }

    [Fact]
    public async Task A_retired_row_that_names_no_file_is_removed_without_a_call()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        var claim = await fixture.Files.ClaimAsync(fixture.Key(), TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        await fixture.Files.ReleaseAsync(ProviderFileFixture.Tenant, claim.Record.Id, stale: true, TestContext.Current.CancellationToken);
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));

        await Reaper(fixture).TickAsync(TestContext.Current.CancellationToken);

        fixture.Gateway.Deletes.ShouldBeEmpty();
        (await fixture.Files.ClaimOrphansAsync(10, TimeSpan.Zero, TestContext.Current.CancellationToken))
            .ShouldNotContain(record => record.Id == claim.Record.Id);
    }

    [Fact]
    public async Task A_copy_the_provider_expired_is_removed_without_a_call()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        var row = await CopyAsync(fixture, fixture.AttachmentId, "file-expired", fixture.Clock.GetUtcNow().AddMinutes(1));
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));

        await Reaper(fixture).TickAsync(TestContext.Current.CancellationToken);

        fixture.Gateway.Deletes.ShouldBeEmpty();
        (await fixture.Files.ClaimOrphansAsync(10, TimeSpan.Zero, TestContext.Current.CancellationToken))
            .ShouldNotContain(record => record.Id == row);
    }

    /// <summary>
    /// A consumer's attachment store keeps the content the map's SQL read cannot see: the collector asks the registered
    /// store before it deletes.
    /// </summary>
    [Fact]
    public async Task A_row_whose_attachment_still_exists_is_left_alone()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        var row = await CopyAsync(fixture, fixture.AttachmentId, "file-live");
        var everything = new FixedRowsStore(fixture.Files, await RecordAsync(fixture, row));

        await Reaper(fixture, files: everything).TickAsync(TestContext.Current.CancellationToken);

        fixture.Gateway.Deletes.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_delete_signal_wakes_the_loop_before_its_interval()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        await CopyAsync(fixture, fixture.AttachmentId, "file-signal");
        await fixture.Attachments.DeleteAsync(ProviderFileFixture.Tenant, fixture.AttachmentId, TestContext.Current.CancellationToken);
        var signal = new ProviderFileReapSignal();
        using var reaper = Reaper(fixture, signal: signal);

        await reaper.StartAsync(TestContext.Current.CancellationToken);
        signal.Notify();

        await WaitUntil.TrueAsync(
            () => fixture.Gateway.Deletes.Count == 1,
            cancellationToken: TestContext.Current.CancellationToken);
        await reaper.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_container_disposed_while_the_loop_starts_ends_it_quietly()
    {
        // The loop creates its timer after the schema gate and before its first wait for the signal. Disposing the
        // container at that point is the order a host without a stop can reach.
        ServiceProvider? provider = null;
        var services = new ServiceCollection();
        services.AddTracon();
        services.AddSingleton<TimeProvider>(new ManualClock { BeforeTimer = () => provider!.DisposeAsync().AsTask().Wait() });
        services.Configure<TraconOptions>(options => options.Attachments.ProviderFiles.Enabled = true);
        provider = services.BuildServiceProvider();
        var reaper = provider.GetRequiredService<ProviderFileReaper>();

        await reaper.StartAsync(TestContext.Current.CancellationToken);

        await Should.NotThrowAsync(() => reaper.ExecuteTask.ShouldNotBeNull());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void The_loop_runs_while_on_or_over_a_durable_map(bool enabled, bool durable, bool runs)
    {
        var services = new ServiceCollection();
        services.AddTracon();
        services.Configure<TraconOptions>(options => options.Attachments.ProviderFiles.Enabled = enabled);

        if (durable)
        {
            services.AddSingleton<IProviderFileStore>(new FixedRowsStore(null!, null!));
        }

        using var provider = services.BuildServiceProvider();

        ProviderFileReaper.IsEnabled(provider).ShouldBe(runs);
    }

    private static async Task<ProviderFileRecord> OrphanAsync(ProviderFileFixture fixture, Guid rowId)
        => (await fixture.Files.ClaimOrphansAsync(10, TimeSpan.Zero, TestContext.Current.CancellationToken))
            .Single(record => record.Id == rowId);

    // The store stamps the time the binding was written.
    private static async Task<DateTimeOffset> BindAsync(InMemoryTenantProviderBindingStore bindings, ProviderFileFixture fixture)
    {
        await bindings.UpsertAsync(
            new TenantProviderBinding
            {
                TenantId = ProviderFileFixture.Tenant,
                ProviderName = fixture.Gateway.Name,
                ApiKeyConfigurationName = KeyName,
                UpdatedAt = DateTimeOffset.MinValue,
            },
            TestContext.Current.CancellationToken);

        var binding = await bindings.GetAsync(ProviderFileFixture.Tenant, fixture.Gateway.Name, TestContext.Current.CancellationToken);

        return binding.ShouldNotBeNull().UpdatedAt;
    }

    private static ProviderFileReaper Reaper(
        ProviderFileFixture fixture,
        ITenantProviderBindingStore? bindings = null,
        IAuditLog? audit = null,
        int maxAttempts = 10,
        IProviderFileStore? files = null,
        ProviderFileReapSignal? signal = null)
    {
        var options = new TraconOptions();
        options.Attachments.ProviderFiles.Enabled = true;
        options.Attachments.ProviderFiles.MaxDeleteAttempts = maxAttempts;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new(KeyName, "tenant-key")]).Build();

        return new ProviderFileReaper(
            files ?? fixture.Files,
            fixture.Attachments,
            new ProviderFileDeleteTargets(
                [fixture.Gateway],
                bindings,
                new TenantProviderCredentialResolver(
                    configuration,
                    new StaticOptionsMonitor<TraconTenantProviderOptions>(new TraconTenantProviderOptions()),
                    Options.Create(options))),
            new ProviderFileDeleteJournal(audit, audit is null ? null : new AmbientAuditActorResolver(Options.Create(options))),
            new StaticOptionsMonitor<TraconOptions>(options),
            new SchemaReadyGate([]),
            signal ?? new ProviderFileReapSignal(),
            fixture.Clock);
    }

    private static Task<Guid> CopyAsync(ProviderFileFixture fixture, Guid attachmentId, string fileId, DateTimeOffset? expiresAt = null)
        => CopyAsync(fixture, fixture.Key() with { AttachmentId = attachmentId }, fileId, expiresAt);

    private static async Task<Guid> CopyAsync(ProviderFileFixture fixture, ProviderFileKey key, string fileId, DateTimeOffset? expiresAt = null)
    {
        var claim = await fixture.Files.ClaimAsync(key, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        (await fixture.Files.CompleteAsync(key.TenantId, claim.Record.Id, fileId, expiresAt, TestContext.Current.CancellationToken))
            .ShouldBeTrue();

        return claim.Record.Id;
    }

    private static async Task<ProviderFileRecord> RecordAsync(ProviderFileFixture fixture, Guid rowId)
    {
        var claim = await fixture.Files.ClaimAsync(fixture.Key(), TimeSpan.Zero, TestContext.Current.CancellationToken);

        if (claim.Record.Id == rowId)
        {
            return claim.Record;
        }

        // The row's attachment is gone, so the collector sees it: read it through a claim.
        return (await fixture.Files.ClaimOrphansAsync(10, TimeSpan.Zero, TestContext.Current.CancellationToken))
            .Single(record => record.Id == rowId);
    }

    private sealed class FixedRowsStore(IProviderFileStore inner, ProviderFileRecord record) : IProviderFileStore
    {
        public ValueTask<ProviderFileClaim> ClaimAsync(ProviderFileKey key, TimeSpan uploadLease, CancellationToken cancellationToken = default)
            => inner.ClaimAsync(key, uploadLease, cancellationToken);

        public ValueTask<bool> CompleteAsync(string tenantId, Guid id, string providerFileId, DateTimeOffset? expiresAt, CancellationToken cancellationToken = default)
            => inner.CompleteAsync(tenantId, id, providerFileId, expiresAt, cancellationToken);

        public ValueTask ReleaseAsync(string tenantId, Guid id, bool stale, CancellationToken cancellationToken = default)
            => inner.ReleaseAsync(tenantId, id, stale, cancellationToken);

        public ValueTask<IReadOnlyList<ProviderFileRecord>> ClaimOrphansAsync(int limit, TimeSpan lease, CancellationToken cancellationToken = default)
            => new([record]);

        public ValueTask RemoveAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
            => inner.RemoveAsync(tenantId, id, cancellationToken);

        public ValueTask<ProviderFileState?> RecordDeleteFailureAsync(string tenantId, Guid id, string reason, TimeSpan retryDelay, int maxAttempts, CancellationToken cancellationToken = default)
            => inner.RecordDeleteFailureAsync(tenantId, id, reason, retryDelay, maxAttempts, cancellationToken);
    }
}
