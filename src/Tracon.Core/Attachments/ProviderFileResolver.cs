using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Builds the provider file resolver of a model-call pipeline, when the pipeline may keep files.</summary>
internal sealed class ProviderFileReferences(
    IProviderFileStore files,
    IAttachmentStore attachments,
    IOptions<TraconOptions> options,
    TraconMetrics? metrics = null,
    ILoggerFactory? loggerFactory = null)
{
    /// <summary>Returns the resolver of a provider and credential.</summary>
    /// <param name="provider">The provider the pipeline calls.</param>
    /// <param name="credential">The tenant's credential; <see langword="null"/> for the key set up at start.</param>
    /// <returns>
    /// The resolver, or <see langword="null"/> when the feature is off, the provider keeps no files or is not allowed
    /// to, or the credential does not name the binding it came from.
    /// </returns>
    public ProviderFileResolver? For(IModelProvider provider, ModelProviderCredential? credential)
    {
        ArgumentNullException.ThrowIfNull(provider);

        var settings = options.Value.Attachments.ProviderFiles;

        if (!settings.Enabled
            || provider is not IProviderFileGateway gateway
            || (settings.Providers.Count > 0 && !settings.Providers.Contains(provider.Name)))
        {
            return null;
        }

        // A copy is recorded under the credential that made it. A tenant credential that does not say which binding and
        // revision it was read from cannot be recorded, so its calls keep carrying the bytes.
        if (credential is not null && (credential.BindingScope is null || credential.BindingRevision is null))
        {
            return null;
        }

        return new ProviderFileResolver(
            files,
            attachments,
            gateway,
            provider.Name,
            credential,
            settings.MinimumBytes,
            metrics,
            loggerFactory?.CreateLogger<ProviderFileResolver>());
    }
}

/// <summary>
/// Turns one attachment reference into a reference to the provider's copy, uploading the copy on the first call.
/// </summary>
/// <remarks>
/// Every failure here ends in <see langword="null"/>: the call then carries the bytes, as it does without this feature.
/// Only the caller's own cancellation is passed on.
/// </remarks>
internal sealed class ProviderFileResolver(
    IProviderFileStore files,
    IAttachmentStore attachments,
    IProviderFileGateway gateway,
    string providerName,
    ModelProviderCredential? credential,
    long minimumBytes,
    TraconMetrics? metrics = null,
    ILogger? logger = null)
{
    /// <summary>How long the provider keeps a copy before it deletes it on its own.</summary>
    internal static readonly TimeSpan FileLifetime = TimeSpan.FromDays(30);

    /// <summary>How long one upload holds its claim before another call may take it over.</summary>
    internal static readonly TimeSpan UploadLease = TimeSpan.FromMinutes(10);

    /// <summary>The longest endpoint a row records; a longer one keeps the bytes inline.</summary>
    internal const int MaxEndpointLength = 500;

    private const int MaxFileIdLength = 400;

    /// <summary>Returns the reference to the provider's copy of an attachment.</summary>
    /// <param name="tenantId">The tenant of the call.</param>
    /// <param name="descriptor">The attachment, read in that tenant.</param>
    /// <param name="reference">The attachment reference of the message.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The reference, or <see langword="null"/> when the call must carry the bytes.</returns>
    public async ValueTask<HostedFileContent?> ResolveAsync(
        string tenantId,
        AttachmentDescriptor descriptor,
        UriContent reference,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(reference);

        var tenant = AmbientTenantScope.Normalize(tenantId);

        // The budget ring below refuses the call of a spent budget: nothing may be sent to the provider ahead of it.
        if (TraconRunContext.Current?.Budget is { IsExhausted: true })
        {
            return null;
        }

        // Another tenant's credential must never upload, or be named, a file of this tenant.
        if (credential is not null && !TenantCredentialScope.IsBindingOf(credential, tenant, providerName))
        {
            return null;
        }

        // An empty attachment is never uploaded, whatever the threshold.
        if (descriptor.ByteSize < Math.Max(minimumBytes, 1) || OpenTarget(credential) is not { } target)
        {
            return null;
        }

        if (!target.MediaTypeLimits.TryGetValue(descriptor.MediaType, out var limit)
            || descriptor.ByteSize > limit
            || target.Endpoint.Length > MaxEndpointLength)
        {
            return null;
        }

        var key = new ProviderFileKey
        {
            TenantId = tenant,
            AttachmentId = descriptor.Id,
            Provider = providerName,
            CredentialScope = credential is null ? ProviderCredentialScope.Setup : ProviderCredentialScope.Tenant,
            CredentialRevision = Revision(credential?.BindingRevision),
            Endpoint = target.Endpoint,
        };

        ProviderFileClaim claim;

        try
        {
            claim = await files.ClaimAsync(key, UploadLease, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            Warn(exception, "claim", tenant, descriptor.Id);
            return null;
        }

        switch (claim.Outcome)
        {
            case ProviderFileClaimOutcome.Ready when claim.Record.ProviderFileId is { } fileId:
                metrics?.RecordProviderFile(providerName, "reuse", "success", tenant);
                return Reference(tenant, descriptor, reference, claim.Record.Id, fileId);

            case ProviderFileClaimOutcome.Claimed:
                return await UploadAsync(target, tenant, descriptor, reference, claim.Record.Id, cancellationToken)
                    .ConfigureAwait(false);

            default:
                return null;
        }
    }

    /// <summary>Marks a copy the provider no longer accepts, so that the next call uploads again.</summary>
    /// <param name="handle">The reference that failed.</param>
    /// <returns>A task that completes when the row is retired, or the attempt failed.</returns>
    public async ValueTask MarkStaleAsync(ProviderFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);

        await ReleaseQuietlyAsync(handle.TenantId, handle.RowId, stale: true).ConfigureAwait(false);
    }

    /// <summary>Reads the bytes a reference stands for, for a call that must carry them after all.</summary>
    /// <param name="handle">The reference.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The content.</returns>
    /// <exception cref="TraconException">The attachment no longer exists in the tenant.</exception>
    public async ValueTask<DataContent> ReadInlineAsync(ProviderFileHandle handle, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);

        var bytes = await AttachmentResolvingChatClient
            .ReadAllBytesAsync(attachments, handle.TenantId, handle.AttachmentId, cancellationToken)
            .ConfigureAwait(false);

        return AttachmentUriReference.Resolve(handle.Reference, bytes);
    }

    /// <summary>The revision a binding is recorded under: to the millisecond, which every database keeps.</summary>
    /// <param name="updatedAt">When the binding was last written.</param>
    /// <returns>The revision, or <see langword="null"/> for the setup key.</returns>
    internal static DateTimeOffset? Revision(DateTimeOffset? updatedAt)
        => updatedAt is { } value
            ? new DateTimeOffset(value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero)
            : null;

    private IProviderFileTarget? OpenTarget(ModelProviderCredential? current)
    {
        try
        {
            return gateway.OpenFiles(current);
        }
        catch (Exception exception)
        {
            // No token governs building a client, so whatever it throws is a failure of this provider.
            logger?.LogWarning(
                "Model provider {Provider} could not open its file service ({ExceptionType}); attachments are sent with the call.",
                providerName,
                exception.GetType().FullName);
            return null;
        }
    }

    private async ValueTask<HostedFileContent?> UploadAsync(
        IProviderFileTarget target,
        string tenant,
        AttachmentDescriptor descriptor,
        UriContent reference,
        Guid rowId,
        CancellationToken cancellationToken)
    {
        string? uploaded = null;

        try
        {
            if (await attachments.OpenReadAsync(tenant, descriptor.Id, cancellationToken).ConfigureAwait(false)
                is not { } stream)
            {
                // The inline path reports the missing attachment.
                await ReleaseQuietlyAsync(tenant, rowId, stale: false).ConfigureAwait(false);
                return null;
            }

            ProviderFileUpload upload;

            await using (stream.ConfigureAwait(false))
            {
                upload = await target
                    .UploadAsync(stream, descriptor.MediaType, descriptor.FileName, FileLifetime, cancellationToken)
                    .ConfigureAwait(false);
            }

            uploaded = upload.FileId;

            if (string.IsNullOrWhiteSpace(uploaded) || uploaded.Length > MaxFileIdLength)
            {
                throw new TraconException("The provider returned no usable file identifier.");
            }

            // Recorded even if the caller has gone: an unrecorded copy is found by nobody.
            if (!await files.CompleteAsync(tenant, rowId, uploaded, upload.ExpiresAt, CancellationToken.None).ConfigureAwait(false))
            {
                await DeleteQuietlyAsync(target, uploaded).ConfigureAwait(false);
                return null;
            }

            metrics?.RecordProviderFile(providerName, "upload", "success", tenant);
            return Reference(tenant, descriptor, reference, rowId, uploaded);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            Warn(exception, "upload", tenant, descriptor.Id);
            metrics?.RecordProviderFile(providerName, "upload", "failure", tenant);

            if (uploaded is not null)
            {
                await DeleteQuietlyAsync(target, uploaded).ConfigureAwait(false);
            }

            await ReleaseQuietlyAsync(tenant, rowId, stale: false).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException)
        {
            await ReleaseQuietlyAsync(tenant, rowId, stale: false).ConfigureAwait(false);
            throw;
        }
    }

    private HostedFileContent Reference(
        string tenant,
        AttachmentDescriptor descriptor,
        UriContent reference,
        Guid rowId,
        string fileId)
    {
        var (properties, name) = AttachmentUriReference.Carried(reference);

        return new HostedFileContent(fileId)
        {
            MediaType = descriptor.MediaType,
            Name = name ?? descriptor.FileName,
            SizeInBytes = descriptor.ByteSize,
            AdditionalProperties = properties,

            // Never serialized and ignored by the provider adapters (measured): what the ring above the wire needs to
            // send the bytes when the provider refuses the identifier.
            RawRepresentation = new ProviderFileHandle(this, tenant, descriptor.Id, rowId, reference),
        };
    }

    private async ValueTask ReleaseQuietlyAsync(string tenant, Guid rowId, bool stale)
    {
        try
        {
            await files.ReleaseAsync(tenant, rowId, stale, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // No token governs the release: a store's own timeout is a failed release, never the caller's cancellation.
            // An unreleased upload ends with its lease; an unmarked copy is marked by the next failed call.
            Warn(exception, "release", tenant, attachmentId: null);
        }
    }

    private async ValueTask DeleteQuietlyAsync(IProviderFileTarget target, string fileId)
    {
        try
        {
            await target.DeleteAsync(fileId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // No token governs the delete: a provider's own timeout is a failed delete.
            // The provider's expiry removes it.
            Warn(exception, "delete", tenantId: null, attachmentId: null);
        }
    }

    // The type only: a provider quotes the key it refused in its own words.
    private void Warn(Exception exception, string operation, string? tenantId, Guid? attachmentId)
        => logger?.LogWarning(
            "A provider file {Operation} failed for provider {Provider}, tenant {TenantId}, attachment {AttachmentId} " +
            "({ExceptionType}); the attachment is sent with the call.",
            operation,
            providerName,
            tenantId,
            attachmentId,
            exception.GetType().FullName);
}

/// <summary>What a reference to a provider copy stands for.</summary>
/// <param name="Resolver">The resolver that made the reference.</param>
/// <param name="TenantId">The tenant.</param>
/// <param name="AttachmentId">The attachment.</param>
/// <param name="RowId">The row of the copy.</param>
/// <param name="Reference">The attachment reference of the message.</param>
internal sealed record ProviderFileHandle(
    ProviderFileResolver Resolver,
    string TenantId,
    Guid AttachmentId,
    Guid RowId,
    UriContent Reference);
