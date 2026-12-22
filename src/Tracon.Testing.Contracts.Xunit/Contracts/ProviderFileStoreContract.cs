namespace Tracon.Testing.Contracts.Storage;

/// <summary>
/// Behavior tests for the <see cref="IProviderFileStore"/> contract.
/// </summary>
/// <remarks>
/// <para>
/// The store records which copy of an attachment a model provider holds, for which tenant, under which credential and at
/// which address. Every scenario here is a way a copy could reach the wrong call or stay at the provider for ever.
/// </para>
/// <para>
/// The store learns that an attachment is gone through the attachment store, so a derived class adds and removes
/// attachments there.
/// </para>
/// </remarks>
public abstract class ProviderFileStoreContract : StoreCancellationContract<IProviderFileStore>
{
    private const string TenantA = "tenant-files-a";
    private const string TenantB = "tenant-files-b";
    private const string Provider = "openai-responses";
    private const string Endpoint = "https://api.openai.com/v1/";

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private readonly Guid _cancelAttachmentId = Guid.NewGuid();

    /// <summary>Adds an attachment to the attachment store the provider file store reads.</summary>
    /// <param name="tenantId">The tenant of the attachment.</param>
    /// <returns>The attachment's identifier.</returns>
    protected abstract ValueTask<Guid> AddAttachmentAsync(string tenantId);

    /// <summary>Removes an attachment from that store.</summary>
    /// <param name="tenantId">The tenant of the attachment.</param>
    /// <param name="attachmentId">The attachment.</param>
    /// <returns>A task that completes when the attachment is gone.</returns>
    protected abstract ValueTask RemoveAttachmentAsync(string tenantId, Guid attachmentId);

    /// <inheritdoc />
    protected override async ValueTask CancellableReadAsync(CancellationToken cancellationToken)
        => await Store.ClaimOrphansAsync(10, TimeSpan.Zero, cancellationToken);

    /// <inheritdoc />
    protected override async ValueTask CancellableWriteAsync(CancellationToken cancellationToken)
        => await Store.ClaimAsync(Key(TenantA, _cancelAttachmentId), TimeSpan.Zero, cancellationToken);

    /// <inheritdoc />
    protected override async ValueTask<bool> WroteAnythingAsync()
        => (await Store.ClaimOrphansAsync(10, TimeSpan.Zero)).Count > 0;

    [Fact]
    public async Task A_first_claim_uploads_and_a_completed_copy_is_ready()
    {
        var key = Key(TenantA, await AddAttachmentAsync(TenantA));

        var claimed = await Store.ClaimAsync(key, Lease);

        claimed.Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed);
        claimed.Record.State.ShouldBe(ProviderFileState.Uploading);
        claimed.Record.ProviderFileId.ShouldBeNull();
        (await Store.CompleteAsync(TenantA, claimed.Record.Id, "file-1", expiresAt: null)).ShouldBeTrue();

        var ready = await Store.ClaimAsync(key, Lease);

        ready.Outcome.ShouldBe(ProviderFileClaimOutcome.Ready);
        ready.Record.Id.ShouldBe(claimed.Record.Id);
        ready.Record.ProviderFileId.ShouldBe("file-1");
        ready.Record.State.ShouldBe(ProviderFileState.Ready);
        ready.Record.IsRetired.ShouldBeFalse();
        ready.Record.Key.ShouldBe(key);
    }

    [Fact]
    public async Task A_claim_under_a_held_upload_lease_is_busy()
    {
        var key = Key(TenantA, await AddAttachmentAsync(TenantA));
        var first = await Store.ClaimAsync(key, Lease);

        var second = await Store.ClaimAsync(key, Lease);

        second.Outcome.ShouldBe(ProviderFileClaimOutcome.Busy);
        second.Record.Id.ShouldBe(first.Record.Id);
    }

    /// <summary>
    /// An upload whose caller stopped (a cancelled run, a crashed host) does not hold the key for ever; the late caller
    /// still records its copy so that it can be deleted.
    /// </summary>
    [Fact]
    public async Task An_expired_upload_lease_is_taken_over_and_the_late_copy_is_still_recorded()
    {
        var key = Key(TenantA, await AddAttachmentAsync(TenantA));
        var first = await Store.ClaimAsync(key, TimeSpan.Zero);

        var second = await Store.ClaimAsync(key, Lease);

        second.Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed);
        second.Record.Id.ShouldNotBe(first.Record.Id);

        (await Store.CompleteAsync(TenantA, first.Record.Id, "file-late", expiresAt: null)).ShouldBeTrue();

        var late = (await Store.ClaimOrphansAsync(10, TimeSpan.Zero)).Single(record => record.Id == first.Record.Id);
        late.IsRetired.ShouldBeTrue();
        late.ProviderFileId.ShouldBe("file-late");
    }

    [Fact]
    public async Task Two_tenants_never_share_a_copy()
    {
        var attachmentId = await AddAttachmentAsync(TenantA);
        var owner = await Store.ClaimAsync(Key(TenantA, attachmentId), Lease);
        await Store.CompleteAsync(TenantA, owner.Record.Id, "file-a", expiresAt: null);

        var other = await Store.ClaimAsync(Key(TenantB, attachmentId), Lease);

        other.Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed, "Tenant B must not be handed tenant A's file.");
        other.Record.ProviderFileId.ShouldBeNull();
        (await Store.ClaimAsync(Key(TenantA, attachmentId), Lease)).Record.ProviderFileId.ShouldBe("file-a");
    }

    /// <summary>A copy is reused only by the credential, the provider and the address it was uploaded with.</summary>
    [Fact]
    public async Task Another_credential_scope_provider_or_address_uploads_its_own_copy()
    {
        var attachmentId = await AddAttachmentAsync(TenantA);
        var key = Key(TenantA, attachmentId);
        var setup = await Store.ClaimAsync(key, Lease);
        await Store.CompleteAsync(TenantA, setup.Record.Id, "file-setup", expiresAt: null);

        ProviderFileKey[] others =
        [
            key with { CredentialScope = ProviderCredentialScope.Tenant, CredentialRevision = Revision() },
            key with { Provider = "anthropic" },
            key with { Endpoint = "https://gateway.example/v1/" },
        ];

        foreach (var other in others)
        {
            var claim = await Store.ClaimAsync(other, Lease);
            claim.Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed, $"{other} must not reuse the setup copy.");
        }

        var again = await Store.ClaimAsync(key, Lease);
        again.Outcome.ShouldBe(ProviderFileClaimOutcome.Ready);
        again.Record.ProviderFileId.ShouldBe("file-setup");
    }

    [Fact]
    public async Task A_rewritten_binding_uploads_again_and_retires_the_old_copy()
    {
        var attachmentId = await AddAttachmentAsync(TenantA);
        var key = Key(TenantA, attachmentId) with
        {
            CredentialScope = ProviderCredentialScope.Tenant,
            CredentialRevision = Revision(),
        };
        var old = await Store.ClaimAsync(key, Lease);
        await Store.CompleteAsync(TenantA, old.Record.Id, "file-old-key", expiresAt: null);

        (await Store.ClaimAsync(key, Lease)).Outcome.ShouldBe(
            ProviderFileClaimOutcome.Ready,
            "The same revision must round-trip through the store and match.");

        var rewritten = await Store.ClaimAsync(key with { CredentialRevision = Revision().AddMinutes(1) }, Lease);

        rewritten.Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed);
        rewritten.Record.ProviderFileId.ShouldBeNull();

        var retired = (await Store.ClaimOrphansAsync(10, TimeSpan.Zero)).Single(record => record.Id == old.Record.Id);
        retired.IsRetired.ShouldBeTrue();
        retired.ProviderFileId.ShouldBe("file-old-key");
    }

    [Fact]
    public async Task A_copy_that_expires_within_the_hour_is_not_reused()
    {
        var soon = Key(TenantA, await AddAttachmentAsync(TenantA));
        var later = Key(TenantA, await AddAttachmentAsync(TenantA));

        var expiring = await Store.ClaimAsync(soon, Lease);
        await Store.CompleteAsync(TenantA, expiring.Record.Id, "file-soon", DateTimeOffset.UtcNow.AddMinutes(10));
        var lasting = await Store.ClaimAsync(later, Lease);
        await Store.CompleteAsync(TenantA, lasting.Record.Id, "file-later", DateTimeOffset.UtcNow.AddDays(30));

        (await Store.ClaimAsync(soon, Lease)).Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed);
        var reused = await Store.ClaimAsync(later, Lease);
        reused.Outcome.ShouldBe(ProviderFileClaimOutcome.Ready);
        reused.Record.ExpiresAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task Releasing_a_failed_upload_removes_the_row()
    {
        var key = Key(TenantA, await AddAttachmentAsync(TenantA));
        var failed = await Store.ClaimAsync(key, Lease);

        await Store.ReleaseAsync(TenantA, failed.Record.Id, stale: false);

        var retry = await Store.ClaimAsync(key, TimeSpan.Zero);
        retry.Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed);
        retry.Record.Id.ShouldNotBe(failed.Record.Id);
        (await Store.CompleteAsync(TenantA, failed.Record.Id, "file-x", expiresAt: null)).ShouldBeFalse(
            "A removed row records nothing, so the caller deletes its copy.");
    }

    [Fact]
    public async Task Releasing_a_broken_copy_retires_it_and_the_next_call_uploads()
    {
        var key = Key(TenantA, await AddAttachmentAsync(TenantA));
        var broken = await Store.ClaimAsync(key, Lease);
        await Store.CompleteAsync(TenantA, broken.Record.Id, "file-broken", expiresAt: null);

        await Store.ReleaseAsync(TenantA, broken.Record.Id, stale: true);

        (await Store.ClaimAsync(key, Lease)).Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed);
        // Refused, so that a later "not found" is not read as proof that the copy is gone.
        (await Store.ClaimOrphansAsync(10, TimeSpan.Zero)).Single(record => record.Id == broken.Record.Id)
            .State.ShouldBe(ProviderFileState.Refused);
    }

    [Fact]
    public async Task A_copy_of_a_deleted_attachment_is_collected()
    {
        var attachmentId = await AddAttachmentAsync(TenantA);
        var claim = await Store.ClaimAsync(Key(TenantA, attachmentId), Lease);
        await Store.CompleteAsync(TenantA, claim.Record.Id, "file-deleted", expiresAt: null);

        await RemoveAttachmentAsync(TenantA, attachmentId);

        var orphan = (await Store.ClaimOrphansAsync(10, Lease)).Single(record => record.Id == claim.Record.Id);
        orphan.ProviderFileId.ShouldBe("file-deleted");
        orphan.Key.TenantId.ShouldBe(TenantA);
    }

    /// <summary>A copy being uploaded is left to its caller until the lease ends.</summary>
    [Fact]
    public async Task An_upload_under_lease_is_not_collected()
    {
        var attachmentId = await AddAttachmentAsync(TenantA);
        var claim = await Store.ClaimAsync(Key(TenantA, attachmentId), Lease);

        await RemoveAttachmentAsync(TenantA, attachmentId);

        (await Store.ClaimOrphansAsync(10, Lease)).ShouldNotContain(record => record.Id == claim.Record.Id);
    }

    [Fact]
    public async Task A_claimed_orphan_is_not_claimed_again_within_the_lease()
    {
        var attachmentId = await AddAttachmentAsync(TenantA);
        var claim = await Store.ClaimAsync(Key(TenantA, attachmentId), Lease);
        await Store.CompleteAsync(TenantA, claim.Record.Id, "file-once", expiresAt: null);
        await RemoveAttachmentAsync(TenantA, attachmentId);

        (await Store.ClaimOrphansAsync(10, Lease)).Count.ShouldBe(1);
        (await Store.ClaimOrphansAsync(10, Lease)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_limit_bounds_a_claim()
    {
        for (var index = 0; index < 3; index++)
        {
            var attachmentId = await AddAttachmentAsync(TenantA);
            var claim = await Store.ClaimAsync(Key(TenantA, attachmentId), Lease);
            await Store.CompleteAsync(TenantA, claim.Record.Id, $"file-{index}", expiresAt: null);
            await RemoveAttachmentAsync(TenantA, attachmentId);
        }

        (await Store.ClaimOrphansAsync(2, Lease)).Count.ShouldBe(2);
        (await Store.ClaimOrphansAsync(2, Lease)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Concurrent_claims_of_one_key_give_one_upload()
    {
        var key = Key(TenantA, await AddAttachmentAsync(TenantA));

        var claims = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => Store.ClaimAsync(key, Lease).AsTask())));

        claims.Count(static claim => claim.Outcome == ProviderFileClaimOutcome.Claimed).ShouldBe(1);
    }

    [Fact]
    public async Task Concurrent_collectors_claim_each_row_once()
    {
        for (var index = 0; index < 6; index++)
        {
            var attachmentId = await AddAttachmentAsync(TenantA);
            var claim = await Store.ClaimAsync(Key(TenantA, attachmentId), Lease);
            await Store.CompleteAsync(TenantA, claim.Record.Id, $"file-{index}", expiresAt: null);
            await RemoveAttachmentAsync(TenantA, attachmentId);
        }

        var batches = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => Store.ClaimOrphansAsync(6, Lease).AsTask())));

        var ids = batches.SelectMany(static batch => batch).Select(static record => record.Id).ToList();
        ids.Count.ShouldBeGreaterThan(0);
        ids.Distinct().Count().ShouldBe(ids.Count, "Two collectors claimed one row.");
    }

    [Fact]
    public async Task Failed_deletes_count_and_abandon_the_row_at_the_ceiling()
    {
        var attachmentId = await AddAttachmentAsync(TenantA);
        var claim = await Store.ClaimAsync(Key(TenantA, attachmentId), Lease);
        await Store.CompleteAsync(TenantA, claim.Record.Id, "file-stuck", expiresAt: null);
        await RemoveAttachmentAsync(TenantA, attachmentId);
        await Store.ClaimOrphansAsync(10, TimeSpan.Zero);

        (await Store.RecordDeleteFailureAsync(TenantA, claim.Record.Id, "HTTP 500", TimeSpan.Zero, maxAttempts: 2))
            .ShouldBe(ProviderFileState.Ready);
        (await Store.ClaimOrphansAsync(10, TimeSpan.Zero)).Single().DeleteAttempts.ShouldBe(1);

        (await Store.RecordDeleteFailureAsync(TenantA, claim.Record.Id, "HTTP 500", TimeSpan.Zero, maxAttempts: 2))
            .ShouldBe(ProviderFileState.Abandoned);
        (await Store.ClaimOrphansAsync(10, TimeSpan.Zero)).ShouldBeEmpty("An abandoned row waits for an operator.");
    }

    [Fact]
    public async Task A_failed_delete_waits_for_its_retry_delay()
    {
        var attachmentId = await AddAttachmentAsync(TenantA);
        var claim = await Store.ClaimAsync(Key(TenantA, attachmentId), Lease);
        await Store.CompleteAsync(TenantA, claim.Record.Id, "file-wait", expiresAt: null);
        await RemoveAttachmentAsync(TenantA, attachmentId);
        await Store.ClaimOrphansAsync(10, TimeSpan.Zero);

        await Store.RecordDeleteFailureAsync(TenantA, claim.Record.Id, "HTTP 503", TimeSpan.FromHours(1), maxAttempts: 10);

        (await Store.ClaimOrphansAsync(10, TimeSpan.Zero)).ShouldBeEmpty();
    }

    /// <summary>An abandoned copy the provider has removed itself is collected, so its row goes too.</summary>
    [Fact]
    public async Task An_abandoned_copy_that_expired_is_collected_again()
    {
        var attachmentId = await AddAttachmentAsync(TenantA);
        var claim = await Store.ClaimAsync(Key(TenantA, attachmentId), Lease);
        await Store.CompleteAsync(TenantA, claim.Record.Id, "file-gone", DateTimeOffset.UtcNow.AddMinutes(-5));
        await RemoveAttachmentAsync(TenantA, attachmentId);
        await Store.ClaimOrphansAsync(10, TimeSpan.Zero);

        await Store.RecordDeleteFailureAsync(TenantA, claim.Record.Id, "HTTP 500", TimeSpan.Zero, maxAttempts: 1);

        (await Store.ClaimOrphansAsync(10, TimeSpan.Zero)).ShouldContain(record => record.Id == claim.Record.Id);
    }

    [Fact]
    public async Task Another_tenant_cannot_complete_release_fail_or_remove_a_row()
    {
        var key = Key(TenantA, await AddAttachmentAsync(TenantA));
        var claim = await Store.ClaimAsync(key, Lease);

        (await Store.CompleteAsync(TenantB, claim.Record.Id, "file-b", expiresAt: null)).ShouldBeFalse();
        await Store.ReleaseAsync(TenantB, claim.Record.Id, stale: true);
        await Store.ReleaseAsync(TenantB, claim.Record.Id, stale: false);
        (await Store.RecordDeleteFailureAsync(TenantB, claim.Record.Id, "no", TimeSpan.Zero, 1)).ShouldBeNull();
        await Store.RemoveAsync(TenantB, claim.Record.Id);

        (await Store.CompleteAsync(TenantA, claim.Record.Id, "file-a", expiresAt: null)).ShouldBeTrue();
        var ready = await Store.ClaimAsync(key, Lease);
        ready.Outcome.ShouldBe(ProviderFileClaimOutcome.Ready);
        ready.Record.ProviderFileId.ShouldBe("file-a");
    }

    [Fact]
    public async Task A_removed_row_is_claimed_anew()
    {
        var key = Key(TenantA, await AddAttachmentAsync(TenantA));
        var claim = await Store.ClaimAsync(key, Lease);
        await Store.CompleteAsync(TenantA, claim.Record.Id, "file-removed", expiresAt: null);

        await Store.RemoveAsync(TenantA, claim.Record.Id);

        (await Store.ClaimAsync(key, Lease)).Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed);
    }

    private static ProviderFileKey Key(string tenantId, Guid attachmentId)
        => new()
        {
            TenantId = tenantId,
            AttachmentId = attachmentId,
            Provider = Provider,
            CredentialScope = ProviderCredentialScope.Setup,
            Endpoint = Endpoint,
        };

    private static DateTimeOffset Revision() => new(2026, 11, 30, 8, 15, 30, 125, TimeSpan.Zero);
}
