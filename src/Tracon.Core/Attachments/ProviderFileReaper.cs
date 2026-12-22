using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Asks the provider file collector to look now instead of at its next interval.</summary>
/// <remarks>
/// Raised after a delete a caller waits on. Best effort: a lost signal costs one interval. It is never disposed, on
/// purpose: a container that is disposed while the collector starts, or while a request still deletes, would turn the
/// next wait or release into an <see cref="ObjectDisposedException"/>. The stopping token ends the wait.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The signal is a SemaphoreSlim whose wait handle is never created; it holds no unmanaged resource, and closing it would fail a collector or a request that is still running.")]
internal sealed class ProviderFileReapSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    /// <summary>Raises the signal; raising it again before it is taken does nothing.</summary>
    public void Notify()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already raised.
        }
    }

    /// <summary>Waits for the signal and takes it.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the signal is raised.</returns>
    public Task WaitAsync(CancellationToken cancellationToken) => _signal.WaitAsync(cancellationToken);
}

/// <summary>
/// The one path that deletes a provider copy of an attachment: whatever deleted the attachment (the HTTP API, a session
/// delete, retention, a data subject erasure), and whatever retired a copy (a rewritten binding, a refused identifier).
/// </summary>
/// <remarks>
/// <para>
/// The row of a copy is the only record of it, so a row is removed only once the copy is gone. A delete that fails keeps
/// the row and tries again later; after <see cref="TraconProviderFileOptions.MaxDeleteAttempts"/> tries the row is
/// marked abandoned and written to the audit trail, and it stays until the provider's own expiry has removed the copy.
/// </para>
/// <para>
/// It runs on every instance: a row is claimed with a lease on the database clock, so two instances do not delete the
/// same copy at once. A copy is deleted with the credential of its own tenant and only at the address it was uploaded to.
/// </para>
/// </remarks>
internal sealed class ProviderFileReaper(
    IProviderFileStore files,
    IAttachmentStore attachments,
    ProviderFileDeleteTargets targets,
    ProviderFileDeleteJournal journal,
    IOptionsMonitor<TraconOptions> options,
    SchemaReadyGate schemaReadyGate,
    ProviderFileReapSignal signal,
    TimeProvider? timeProvider = null,
    ContentGuardPipeline? guards = null)
    : BackgroundService, ISwitchedLoop
{
    private const int BatchSize = 100;
    private const int MaxBatchesPerTick = 10;

    private static readonly TimeSpan MinimumLease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromHours(1);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>Reads, from the application services, whether this loop runs.</summary>
    /// <param name="services">The application services.</param>
    /// <returns><see langword="true"/> when the loop runs.</returns>
    /// <remarks>
    /// It runs while provider files are on, and also whenever the map is kept in a durable store: copies made before the
    /// feature was turned off are still deleted.
    /// </remarks>
    public static bool IsEnabled(IServiceProvider services)
        => services.GetRequiredService<IOptionsMonitor<TraconOptions>>().CurrentValue.Attachments.ProviderFiles.Enabled
            || services.GetRequiredService<IProviderFileStore>() is not InMemoryProviderFileStore;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.CurrentValue.Attachments.ProviderFiles.Enabled && guards is { HasGuards: true })
        {
            journal.Guarded();
        }

        try
        {
            await schemaReadyGate.WaitAsync(stoppingToken).ConfigureAwait(false);

            // A periodic timer keeps a tick that falls while a pass runs; the signal wakes the loop between ticks.
            using var timer = new PeriodicTimer(options.CurrentValue.Attachments.ProviderFiles.ReapInterval, _clock);
            var tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
            var signalled = signal.WaitAsync(stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                if (await Task.WhenAny(tick, signalled).ConfigureAwait(false) == tick)
                {
                    if (!await tick.ConfigureAwait(false))
                    {
                        return;
                    }

                    tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
                }
                else
                {
                    await signalled.ConfigureAwait(false);
                    signalled = signal.WaitAsync(stoppingToken);
                }

                await TickAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    /// <summary>Claims and deletes the copies that are due.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the pass is over.</returns>
    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue.Attachments.ProviderFiles;
        var lease = settings.ReapInterval > MinimumLease ? settings.ReapInterval : MinimumLease;

        try
        {
            for (var batch = 0; batch < MaxBatchesPerTick; batch++)
            {
                var due = await files.ClaimOrphansAsync(BatchSize, lease, cancellationToken).ConfigureAwait(false);

                foreach (var record in due)
                {
                    await CollectAsync(record, settings.MaxDeleteAttempts, cancellationToken).ConfigureAwait(false);
                }

                if (due.Count < BatchSize)
                {
                    return;
                }
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            // A pass must not stop the service. The next one retries.
            journal.PassFailed(exception);
        }
    }

    private async Task CollectAsync(ProviderFileRecord record, int maxAttempts, CancellationToken cancellationToken)
    {
        var tenantId = record.Key.TenantId;

        // This loop runs in no request: the stores it reads and the audit trail belong to the row's tenant.
        using var scope = AmbientTenantScope.Begin(tenantId);

        try
        {
            // The provider has removed an expired copy itself.
            if (record.ExpiresAt <= _clock.GetUtcNow())
            {
                await RemoveAsync(record, cancellationToken).ConfigureAwait(false);
                return;
            }

            // A store may hand over rows of attachments that still exist; only retired copies and orphans are deleted.
            if (!record.IsRetired
                && await attachments.GetAsync(tenantId, record.Key.AttachmentId, cancellationToken).ConfigureAwait(false)
                    is not null)
            {
                return;
            }

            // An upload that never reported a copy left nothing to name.
            if (record.ProviderFileId is not { } fileId)
            {
                await files.RemoveAsync(tenantId, record.Id, cancellationToken).ConfigureAwait(false);
                return;
            }

            var (target, sameCredential, refusal) = await targets.OpenAsync(record, cancellationToken).ConfigureAwait(false);

            if (target is null)
            {
                await FailAsync(record, refusal!, maxAttempts, cancellationToken).ConfigureAwait(false);
                return;
            }

            var deletion = await target.DeleteAsync(fileId, cancellationToken).ConfigureAwait(false);

            // "Not found" proves the copy is gone only to the credential that could see it: another key can belong to
            // another account. A key behind the same configuration name can move too, and then the provider refuses the
            // call that names the file.
            if (deletion == ProviderFileDeletion.NotFound
                && (!sameCredential || record.State == ProviderFileState.Refused))
            {
                await FailAsync(
                    record,
                    "The provider does not show this file to the current key.",
                    maxAttempts,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            await RemoveAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            // The provider's text is never stored or logged: it can quote the key it refused.
            var status = ProviderHttpStatus.Read(exception);
            var reason = status is null ? exception.GetType().Name : $"{exception.GetType().Name} (HTTP {status})";

            await FailAsync(record, reason, maxAttempts, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask RemoveAsync(ProviderFileRecord record, CancellationToken cancellationToken)
    {
        await files.RemoveAsync(record.Key.TenantId, record.Id, cancellationToken).ConfigureAwait(false);
        journal.Deleted(record);
    }

    private async ValueTask FailAsync(
        ProviderFileRecord record,
        string reason,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        var attempt = record.DeleteAttempts + 1;

        // 1, 2, 4 … minutes, at most an hour.
        var delay = TimeSpan.FromMinutes(Math.Pow(2, Math.Min(attempt - 1, 6)));
        var state = await files.RecordDeleteFailureAsync(
            record.Key.TenantId,
            record.Id,
            reason,
            delay < MaximumRetryDelay ? delay : MaximumRetryDelay,
            maxAttempts,
            cancellationToken).ConfigureAwait(false);

        var abandoned = state == ProviderFileState.Abandoned && record.State != ProviderFileState.Abandoned;

        await journal.FailedAsync(record, attempt, reason, abandoned, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Finds the provider client that may delete a copy: its row's tenant, credential and address.</summary>
internal sealed class ProviderFileDeleteTargets(
    IEnumerable<IModelProvider> providers,
    ITenantProviderBindingStore? bindings = null,
    TenantProviderCredentialResolver? credentialResolver = null)
{
    /// <summary>Opens the file service a row's copy can be deleted with.</summary>
    /// <param name="record">The row.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The service and whether it uses the credential the copy was uploaded with, or why the copy cannot be reached.
    /// </returns>
    public async ValueTask<(IProviderFileTarget? Target, bool SameCredential, string? Refusal)> OpenAsync(
        ProviderFileRecord record,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);

        var key = record.Key;

        if (providers.FirstOrDefault(provider => string.Equals(provider.Name, key.Provider, StringComparison.OrdinalIgnoreCase))
            is not IProviderFileGateway gateway)
        {
            return (null, false, "The provider is not registered or keeps no files.");
        }

        ModelProviderCredential? credential = null;
        var sameCredential = true;

        if (key.CredentialScope == ProviderCredentialScope.Tenant)
        {
            if (bindings is null || credentialResolver is null
                || await bindings.GetAsync(key.TenantId, key.Provider, cancellationToken).ConfigureAwait(false) is not { } binding)
            {
                return (null, false, "The tenant no longer has a key of its own for the provider.");
            }

            credential = credentialResolver.Resolve(binding);

            if (credential is null)
            {
                return (null, false, "The tenant's key has no value.");
            }

            sameCredential = ProviderFileResolver.Revision(binding.UpdatedAt) == key.CredentialRevision;
        }

        if (gateway.OpenFiles(credential) is not { } target)
        {
            return (null, false, "The provider keeps no files for this key.");
        }

        // A key is never sent to an address other than the one the copy was uploaded to.
        return string.Equals(target.Endpoint, key.Endpoint, StringComparison.Ordinal)
            ? (target, sameCredential, null)
            : (null, false, "The provider now points at another address.");
    }
}

/// <summary>What the collector writes about its deletes: the metric, the log and, when it gives up, the audit trail.</summary>
internal sealed class ProviderFileDeleteJournal(
    IAuditLog? auditLog = null,
    IAuditActorResolver? actorResolver = null,
    TraconMetrics? metrics = null,
    ILogger<ProviderFileReaper>? logger = null)
{
    /// <summary>Records a copy that is gone.</summary>
    /// <param name="record">The row.</param>
    public void Deleted(ProviderFileRecord record)
        => metrics?.RecordProviderFile(record.Key.Provider, "delete", "success", record.Key.TenantId);

    /// <summary>Records that a content guard keeps every attachment in its call.</summary>
    public void Guarded()
        => logger?.LogInformation(
            "Provider files are on and a content guard is registered: attachments are sent with each call, where the " +
            "guard inspects them, and no copy is uploaded.");

    /// <summary>Records a pass that failed as a whole.</summary>
    /// <param name="exception">The failure.</param>
    public void PassFailed(Exception exception)
        => logger?.LogWarning(exception, "The provider file collection pass failed.");

    /// <summary>Records a delete that failed; a copy given up on also goes to the audit trail.</summary>
    /// <param name="record">The row.</param>
    /// <param name="attempt">The number of the failed attempt.</param>
    /// <param name="reason">Why, with no provider text.</param>
    /// <param name="abandoned">Whether this failure gave the copy up.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the record is written.</returns>
    public async ValueTask FailedAsync(
        ProviderFileRecord record,
        int attempt,
        string reason,
        bool abandoned,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);

        var tenantId = record.Key.TenantId;
        metrics?.RecordProviderFile(record.Key.Provider, "delete", "failure", tenantId);

        if (!abandoned)
        {
            logger?.LogWarning(
                "Deleting a provider file failed (attempt {Attempt}) for provider {Provider}, tenant {TenantId}: {Reason}",
                attempt,
                record.Key.Provider,
                tenantId,
                reason);
            return;
        }

        metrics?.RecordProviderFile(record.Key.Provider, "delete", "abandoned", tenantId);
        logger?.LogError(
            "Gave up deleting provider file {ProviderFileId} of attachment {AttachmentId} at provider {Provider}, " +
            "tenant {TenantId}, after {Attempts} attempts: {Reason} Delete it at the provider.",
            record.ProviderFileId,
            record.Key.AttachmentId,
            record.Key.Provider,
            tenantId,
            attempt,
            reason);

        if (auditLog is null || actorResolver is null)
        {
            return;
        }

        var after = new JsonObject
        {
            ["provider"] = record.Key.Provider,
            ["providerFileId"] = record.ProviderFileId,
            ["attempts"] = attempt,
            ["reason"] = reason,
        };

        await AuditRecorder.WriteAsync(
            auditLog,
            actorResolver,
            (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            metrics,
            tenantId,
            action: "provider_file.abandoned",
            entity: $"attachment:{record.Key.AttachmentId}",
            before: null,
            after: after.ToJsonString(),
            cancellationToken).ConfigureAwait(false);
    }
}
