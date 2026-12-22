using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Tracon.Core.UnitTests.Attachments;

/// <summary>Which attachment becomes a reference to the provider's copy, and what every failure falls back to.</summary>
public sealed class ProviderFileResolverTests
{
    [Fact]
    public async Task A_large_attachment_of_a_user_message_is_uploaded_once_and_then_named()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        var resolver = fixture.Resolver();

        var first = await fixture.SendAsync(resolver);
        var second = await fixture.SendAsync(resolver);

        var upload = fixture.Gateway.Uploads.ShouldHaveSingleItem();
        upload.Bytes.Length.ShouldBe(200);

        foreach (var sent in new[] { first, second })
        {
            var file = sent[0].Contents.OfType<HostedFileContent>().ShouldHaveSingleItem();
            file.FileId.ShouldBe(upload.FileId);
            file.MediaType.ShouldBe("application/pdf");
            file.Name.ShouldBe("report.pdf");
            sent[0].Contents.OfType<DataContent>().ShouldBeEmpty();
        }
    }

    /// <summary>
    /// The response cache keys a call on its serialized messages: a named file must serialize, and what the retry ring
    /// keeps on it must not.
    /// </summary>
    [Fact]
    public async Task A_named_file_serializes_without_what_the_retry_keeps_on_it()
    {
        var fixture = await ProviderFileFixture.CreateAsync();

        var sent = await fixture.SendAsync(fixture.Resolver());

        var json = System.Text.Json.JsonSerializer.Serialize(sent, AIJsonUtilities.DefaultOptions);
        json.ShouldContain(fixture.Gateway.Uploads.ShouldHaveSingleItem().FileId);
        json.ShouldNotContain(ProviderFileFixture.Tenant);
    }

    [Theory]
    [InlineData(63, "application/pdf")]
    [InlineData(1001, "application/pdf")]
    [InlineData(200, "image/png")]
    public async Task An_attachment_the_provider_cannot_name_is_sent_with_the_call(int size, string mediaType)
    {
        var fixture = await ProviderFileFixture.CreateAsync(size, mediaType);

        var sent = await fixture.SendAsync(fixture.Resolver());

        sent[0].Contents.OfType<DataContent>().ShouldHaveSingleItem().Data.Length.ShouldBe(size);
        fixture.Gateway.Uploads.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_empty_attachment_is_never_uploaded()
    {
        var fixture = await ProviderFileFixture.CreateAsync(size: 0);

        var sent = await fixture.SendAsync(fixture.Resolver(minimumBytes: 0));

        sent[0].Contents.OfType<DataContent>().ShouldHaveSingleItem();
        fixture.Gateway.Uploads.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_assistant_messages_attachment_is_sent_with_the_call()
    {
        var fixture = await ProviderFileFixture.CreateAsync();

        var sent = await fixture.SendAsync(fixture.Resolver(), fixture.Message(ChatRole.Assistant));

        sent[0].Contents.OfType<DataContent>().ShouldHaveSingleItem();
        fixture.Gateway.Uploads.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failed_upload_sends_the_bytes_and_leaves_no_upload_behind()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        fixture.Gateway.Upload = static _ => throw new HttpRequestException("HTTP 500");

        var sent = await fixture.SendAsync(fixture.Resolver());

        sent[0].Contents.OfType<DataContent>().ShouldHaveSingleItem();
        (await fixture.Files.ClaimAsync(fixture.Key(), TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))
            .Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed, "The failed upload must not hold the key.");
    }

    [Fact]
    public async Task A_cancelled_upload_releases_its_claim_and_passes_the_cancellation_on()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        using var cancel = new CancellationTokenSource();
        fixture.Gateway.Upload = async token =>
        {
            await cancel.CancelAsync();
            token.ThrowIfCancellationRequested();
        };

        await Should.ThrowAsync<OperationCanceledException>(
            () => fixture.SendAsync(fixture.Resolver(), cancellationToken: cancel.Token));

        (await fixture.Files.ClaimAsync(fixture.Key(), TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))
            .Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed);
    }

    /// <summary>A claim whose holder stopped without releasing it (a crash) is taken over once its lease ends.</summary>
    [Fact]
    public async Task A_held_upload_sends_the_bytes_until_its_lease_ends()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        await fixture.Files.ClaimAsync(fixture.Key(), ProviderFileResolver.UploadLease, TestContext.Current.CancellationToken);

        var busy = await fixture.SendAsync(fixture.Resolver());
        busy[0].Contents.OfType<DataContent>().ShouldHaveSingleItem();
        fixture.Gateway.Uploads.ShouldBeEmpty();

        fixture.Clock.Advance(ProviderFileResolver.UploadLease + TimeSpan.FromSeconds(1));
        var later = await fixture.SendAsync(fixture.Resolver());

        later[0].Contents.OfType<HostedFileContent>().ShouldHaveSingleItem()
            .FileId.ShouldBe(fixture.Gateway.Uploads.ShouldHaveSingleItem().FileId);
    }

    [Fact]
    public async Task A_store_that_fails_sends_the_bytes()
    {
        var fixture = await ProviderFileFixture.CreateAsync();

        var sent = await fixture.SendAsync(fixture.Resolver(files: new BrokenStore()));

        sent[0].Contents.OfType<DataContent>().ShouldHaveSingleItem();
        fixture.Gateway.Uploads.ShouldBeEmpty();
    }

    /// <summary>The attachment or the row went away while the bytes travelled: nothing else records the new copy.</summary>
    [Fact]
    public async Task A_row_removed_while_uploading_has_its_upload_deleted()
    {
        var fixture = await ProviderFileFixture.CreateAsync();

        var sent = await fixture.SendAsync(fixture.Resolver(files: new ForgetfulStore(fixture.Files)));

        sent[0].Contents.OfType<DataContent>().ShouldHaveSingleItem();
        fixture.Gateway.Deletes.ShouldHaveSingleItem().FileId
            .ShouldBe(fixture.Gateway.Uploads.ShouldHaveSingleItem().FileId);
    }

    [Fact]
    public async Task A_store_that_fails_after_the_upload_deletes_the_copy_and_releases_the_row()
    {
        var fixture = await ProviderFileFixture.CreateAsync();

        var sent = await fixture.SendAsync(fixture.Resolver(files: new ForgetfulStore(fixture.Files) { Throws = true }));

        sent[0].Contents.OfType<DataContent>().ShouldHaveSingleItem();
        fixture.Gateway.Deletes.ShouldHaveSingleItem().FileId
            .ShouldBe(fixture.Gateway.Uploads.ShouldHaveSingleItem().FileId);
        (await fixture.Files.ClaimAsync(fixture.Key(), TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))
            .Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed, "The claim of the failed upload is released.");
    }

    /// <summary>A call the run's budget refuses must not have sent the attachment to the provider first.</summary>
    [Fact]
    public async Task An_exhausted_run_budget_uploads_nothing()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        TraconRunContext.SetCurrent(new AgentRunScope
        {
            RunId = Guid.NewGuid(),
            RootRunId = Guid.NewGuid(),
            Budget = new AgentRunBudget { MaxTotalTokens = 0 },
        });

        try
        {
            var sent = await fixture.SendAsync(fixture.Resolver());

            sent[0].Contents.OfType<DataContent>().ShouldHaveSingleItem();
            fixture.Gateway.Uploads.ShouldBeEmpty();
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }
    }

    [Fact]
    public async Task A_credential_of_another_tenant_uploads_nothing()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        var other = TenantCredentialScope.Attach(
            new ModelProviderCredential { ApiKey = "key-b", BindingRevision = DateTimeOffset.UnixEpoch },
            "tenant-b",
            fixture.Gateway.Name);

        var sent = await fixture.SendAsync(fixture.Resolver(other));

        sent[0].Contents.OfType<DataContent>().ShouldHaveSingleItem();
        fixture.Gateway.Uploads.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, "files", null)]
    [InlineData(true, "files", "files")]
    [InlineData(true, "another", null)]
    [InlineData(true, "files", "")]
    public void Provider_files_are_used_only_when_on_and_allowed(bool enabled, string allowed, string? expected)
    {
        var options = new TraconOptions();
        options.Attachments.ProviderFiles.Enabled = enabled;

        if (expected is not "")
        {
            options.Attachments.ProviderFiles.Providers.Add(allowed);
        }

        var attachments = new InMemoryAttachmentStore();
        var references = new ProviderFileReferences(
            new InMemoryProviderFileStore(attachments),
            attachments,
            Options.Create(options));

        (references.For(new FakeFileGateway(), credential: null) is not null).ShouldBe(expected is not null);
    }

    /// <summary>A tenant credential that names no binding revision cannot be recorded, so it keeps sending bytes.</summary>
    [Fact]
    public void A_tenant_credential_without_a_revision_keeps_the_bytes_inline()
    {
        var options = new TraconOptions();
        options.Attachments.ProviderFiles.Enabled = true;
        var attachments = new InMemoryAttachmentStore();
        var references = new ProviderFileReferences(new InMemoryProviderFileStore(attachments), attachments, Options.Create(options));

        references.For(new FakeFileGateway(), new ModelProviderCredential { ApiKey = "key" }).ShouldBeNull();
        references.For(
            new FakeFileGateway(),
            TenantCredentialScope.Attach(
                new ModelProviderCredential { ApiKey = "key", BindingRevision = DateTimeOffset.UnixEpoch },
                "tenant-a",
                "files")).ShouldNotBeNull();
    }

    [Fact]
    public void A_binding_revision_is_kept_to_the_millisecond()
    {
        var written = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(3)).AddTicks(12_345);

        ProviderFileResolver.Revision(written).ShouldBe(new DateTimeOffset(2026, 12, 1, 7, 0, 0, 1, TimeSpan.Zero));
        ProviderFileResolver.Revision(null).ShouldBeNull();
    }

    private sealed class BrokenStore : IProviderFileStore
    {
        public ValueTask<ProviderFileClaim> ClaimAsync(ProviderFileKey key, TimeSpan uploadLease, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The database is down.");

        public ValueTask<bool> CompleteAsync(string tenantId, Guid id, string providerFileId, DateTimeOffset? expiresAt, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask ReleaseAsync(string tenantId, Guid id, bool stale, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<ProviderFileRecord>> ClaimOrphansAsync(int limit, TimeSpan lease, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask RemoveAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<ProviderFileState?> RecordDeleteFailureAsync(string tenantId, Guid id, string reason, TimeSpan retryDelay, int maxAttempts, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>A store whose row is gone, or broken, by the time the upload reports its copy.</summary>
    private sealed class ForgetfulStore(IProviderFileStore inner) : IProviderFileStore
    {
        public bool Throws { get; init; }

        public ValueTask<ProviderFileClaim> ClaimAsync(ProviderFileKey key, TimeSpan uploadLease, CancellationToken cancellationToken = default)
            => inner.ClaimAsync(key, uploadLease, cancellationToken);

        public ValueTask<bool> CompleteAsync(string tenantId, Guid id, string providerFileId, DateTimeOffset? expiresAt, CancellationToken cancellationToken = default)
            => Throws ? throw new TraconException("The store is down.") : new(false);

        public ValueTask ReleaseAsync(string tenantId, Guid id, bool stale, CancellationToken cancellationToken = default)
            => inner.ReleaseAsync(tenantId, id, stale, cancellationToken);

        public ValueTask<IReadOnlyList<ProviderFileRecord>> ClaimOrphansAsync(int limit, TimeSpan lease, CancellationToken cancellationToken = default)
            => inner.ClaimOrphansAsync(limit, lease, cancellationToken);

        public ValueTask RemoveAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
            => inner.RemoveAsync(tenantId, id, cancellationToken);

        public ValueTask<ProviderFileState?> RecordDeleteFailureAsync(string tenantId, Guid id, string reason, TimeSpan retryDelay, int maxAttempts, CancellationToken cancellationToken = default)
            => inner.RecordDeleteFailureAsync(tenantId, id, reason, retryDelay, maxAttempts, cancellationToken);
    }
}
