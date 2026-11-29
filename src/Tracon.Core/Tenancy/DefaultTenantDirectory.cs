using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tracon;

/// <summary>
/// The tenant directory used when the host registers none: the registered tenants with their display names, joined
/// with the tenants the retention source names.
/// </summary>
/// <remarks>
/// The retention source already knows the host tenant and the tenants that own a retention policy, and a host that
/// keeps its tenants elsewhere often registers its own source; reading it here lets that one registration serve both.
/// </remarks>
internal sealed class DefaultTenantDirectory(
    ITenantStore tenantStore,
    IRetentionTenantSource? retentionTenantSource,
    ILogger<DefaultTenantDirectory>? logger = null) : ITenantDirectory
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<TenantDirectoryEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        var entries = new List<TenantDirectoryEntry>();

        foreach (var tenant in await tenantStore.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(new TenantDirectoryEntry { TenantId = tenant.Slug, DisplayName = tenant.DisplayName });
        }

        if (retentionTenantSource is not null)
        {
            await foreach (var tenantId in retentionTenantSource
                .ListTenantsAsync(cancellationToken)
                .WithCancellation(cancellationToken)
                .ConfigureAwait(false))
            {
                entries.Add(new TenantDirectoryEntry { TenantId = tenantId });
            }
        }

        return TenantDirectoryEntries.Canonicalize(entries, _logger);
    }
}

/// <summary>Brings a directory's answer to the one form the endpoint and the console read.</summary>
internal static partial class TenantDirectoryEntries
{
    /// <summary>
    /// Folds every identifier to its canonical form, drops the ones that are not valid, merges duplicates (the first non-empty
    /// display name wins) and sorts by identifier.
    /// </summary>
    /// <param name="entries">The entries as a directory returned them.</param>
    /// <param name="logger">Where a dropped identifier is reported; its value is never written.</param>
    /// <returns>The canonical list.</returns>
    public static IReadOnlyList<TenantDirectoryEntry> Canonicalize(IEnumerable<TenantDirectoryEntry?> entries, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(logger);

        var merged = new Dictionary<string, string?>(StringComparer.Ordinal);
        var dropped = 0;

        foreach (var entry in entries)
        {
            // The same rule the HTTP surface applies to a tenant it is sent: the alphabet and at most 64 characters.
            // A name a request could never select is no use in a list to select from.
            if (entry?.TenantId is not { Length: <= 64 } raw || !AmbientTenantScope.TryNormalize(raw, out var canonical))
            {
                dropped++;

                continue;
            }

            var displayName = string.IsNullOrWhiteSpace(entry.DisplayName) ? null : entry.DisplayName;

            if (!merged.TryGetValue(canonical, out var known) || known is null)
            {
                merged[canonical] = displayName;
            }
        }

        if (dropped > 0)
        {
            LogDropped(logger, dropped);
        }

        return merged
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => new TenantDirectoryEntry { TenantId = pair.Key, DisplayName = pair.Value })
            .ToList();
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The tenant directory named {Count} identifier(s) that are not valid tenant identifiers; they are left out of the list.")]
    private static partial void LogDropped(ILogger logger, int count);
}
