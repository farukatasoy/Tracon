using System.Data.Common;
using System.Globalization;

namespace Tracon;

/// <summary>Stores the map of provider file copies in the SQL database.</summary>
/// <remarks>
/// The behavior contract matches <c>InMemoryProviderFileStore</c> and is guarded by the shared contract tests. Leases
/// and expiry are judged on the database clock (the application clock on SQLite). The orphan claim reads Tracon's own
/// attachments table; the collector checks every candidate with the registered attachment store before it deletes.
/// </remarks>
internal sealed class SqlProviderFileStore : IProviderFileStore
{
    /// <summary>A copy that expires within this time is not reused.</summary>
    private static readonly TimeSpan ReuseMargin = TimeSpan.FromHours(1);

    // The number of times a claim starts over after another caller wrote the key first.
    private const int ClaimAttempts = 3;

    private readonly SqlStoreContext _context;
    private readonly SqlQueriesBase _sql;
    private readonly TimeProvider _clock;

    /// <summary>Creates a new SQL provider file store.</summary>
    /// <param name="context">The store context.</param>
    /// <param name="timeProvider">The application clock, read where the database has none (SQLite).</param>
    public SqlProviderFileStore(SqlStoreContext context, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        _context = context;
        _sql = context.Sql;
        _clock = timeProvider ?? TimeProvider.System;
    }

    private SqlDialect Dialect => _context.Dialect;

    /// <inheritdoc />
    public async ValueTask<ProviderFileClaim> ClaimAsync(
        ProviderFileKey key,
        TimeSpan uploadLease,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.TenantId, nameof(key));
        ArgumentException.ThrowIfNullOrWhiteSpace(key.Provider, nameof(key));
        ArgumentException.ThrowIfNullOrWhiteSpace(key.Endpoint, nameof(key));
        cancellationToken.ThrowIfCancellationRequested();

        key = key with { TenantId = AmbientTenantScope.Normalize(key.TenantId) };

        for (var attempt = 1; ; attempt++)
        {
            var current = await ReadCurrentAsync(key, cancellationToken).ConfigureAwait(false);

            if (current is { Record: var record } row)
            {
                var sameRevision = record.Key.CredentialRevision == key.CredentialRevision;

                if (sameRevision && record.State == ProviderFileState.Ready && !row.ExpiresSoon)
                {
                    return new ProviderFileClaim { Outcome = ProviderFileClaimOutcome.Ready, Record = record };
                }

                if (sameRevision && record.State == ProviderFileState.Uploading && row.LeaseHeld)
                {
                    return new ProviderFileClaim { Outcome = ProviderFileClaimOutcome.Busy, Record = record };
                }

                await RetireAsync(key.TenantId, record.Id, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                var claimed = await InsertAsync(key, uploadLease, cancellationToken).ConfigureAwait(false);

                return new ProviderFileClaim { Outcome = ProviderFileClaimOutcome.Claimed, Record = claimed };
            }
            catch (Exception exception) when (Dialect.IsUniqueViolation(exception) && attempt < ClaimAttempts)
            {
                // Another caller wrote the key between the read and the insert: read it.
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> CompleteAsync(
        string tenantId,
        Guid id,
        string providerFileId,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerFileId);

        var affected = await _context.ExecuteStatementAsync(
            _sql.CompleteProviderFile,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                Dialect.AddUuid(command, "id", id);
                DbHelpers.Add(command, "provider_file_id", providerFileId);
                Dialect.AddTimestamp(command, "expires_at", expiresAt);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);

        return affected > 0;
    }

    /// <inheritdoc />
    public async ValueTask ReleaseAsync(string tenantId, Guid id, bool stale, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        if (stale)
        {
            await _context.ExecuteStatementAsync(
                _sql.RefuseProviderFile,
                command =>
                {
                    DbHelpers.AddTenant(command, tenantId);
                    Dialect.AddUuid(command, "id", id);
                    Dialect.AddLeaseInstant(command, "at_now", _clock, TimeSpan.Zero);
                },
                DbHelpers.ExecuteAsync,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await ExecuteByIdAsync(_sql.DeleteEmptyProviderFile, tenantId, id, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    [TenantAgnostic("The collector of provider file copies is host-wide: it deletes each copy in its own row's tenant.")]
    public async ValueTask<IReadOnlyList<ProviderFileRecord>> ClaimOrphansAsync(
        int limit,
        TimeSpan lease,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        return await _context.ExecuteStatementAsync(
            _sql.ClaimOrphanedProviderFiles,
            command =>
            {
                DbHelpers.Add(command, "limit", limit);
                Dialect.AddLeaseInstant(command, "at_now", _clock, TimeSpan.Zero);
                Dialect.AddLeaseInstant(command, "claim_until", _clock, lease);
            },
            (command, token) => DbHelpers.ReadListAsync(command, Read, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask RemoveAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        await ExecuteByIdAsync(_sql.DeleteProviderFile, tenantId, id, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ProviderFileState?> RecordDeleteFailureAsync(
        string tenantId,
        Guid id,
        string reason,
        TimeSpan retryDelay,
        int maxAttempts,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(reason);

        var state = await _context.ExecuteStatementAsync(
            _sql.RecordProviderFileDeleteFailure,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                Dialect.AddUuid(command, "id", id);
                Dialect.AddText(command, "last_error", reason.Length > 400 ? reason[..400] : reason);
                DbHelpers.Add(command, "max_attempts", maxAttempts);
                Dialect.AddLeaseInstant(command, "claim_until", _clock, retryDelay);
            },
            DbHelpers.ExecuteScalarAsync,
            cancellationToken).ConfigureAwait(false);

        return state is null or DBNull ? null : (ProviderFileState)Convert.ToInt32(state, CultureInfo.InvariantCulture);
    }

    private async ValueTask<(ProviderFileRecord Record, bool LeaseHeld, bool ExpiresSoon)?> ReadCurrentAsync(
        ProviderFileKey key,
        CancellationToken cancellationToken)
    {
        var rows = await _context.ExecuteStatementAsync(
            _sql.SelectCurrentProviderFile,
            command =>
            {
                AddKey(command, key);
                Dialect.AddLeaseInstant(command, "at_now", _clock, TimeSpan.Zero);
                Dialect.AddLeaseInstant(command, "usable_until", _clock, ReuseMargin);
            },
            (command, token) => DbHelpers.ReadListAsync(
                command,
                reader => (Record: Read(reader), LeaseHeld: ReadFlag(reader, 13), ExpiresSoon: ReadFlag(reader, 14)),
                token),
            cancellationToken).ConfigureAwait(false);

        return rows.Count == 0 ? null : rows[0];
    }

    private async ValueTask<ProviderFileRecord> InsertAsync(
        ProviderFileKey key,
        TimeSpan uploadLease,
        CancellationToken cancellationToken)
    {
        var rows = await _context.ExecuteStatementAsync(
            _sql.InsertProviderFile,
            command =>
            {
                Dialect.AddUuid(command, "id", Guid.NewGuid());
                AddKey(command, key);
                Dialect.AddTimestamp(command, "credential_revision", key.CredentialRevision);
                Dialect.AddLeaseInstant(command, "at_now", _clock, TimeSpan.Zero);
                Dialect.AddLeaseInstant(command, "claim_until", _clock, uploadLease);
            },
            (command, token) => DbHelpers.ReadListAsync(command, Read, token),
            cancellationToken).ConfigureAwait(false);

        return rows[0];
    }

    private void AddKey(DbCommand command, ProviderFileKey key)
    {
        DbHelpers.AddTenant(command, key.TenantId);
        Dialect.AddUuid(command, "attachment_id", key.AttachmentId);
        DbHelpers.Add(command, "provider", key.Provider);
        Dialect.AddInt16(command, "credential_scope", (short)key.CredentialScope);
        DbHelpers.Add(command, "endpoint", key.Endpoint);
    }

    private async ValueTask RetireAsync(string tenantId, Guid id, CancellationToken cancellationToken)
        => await _context.ExecuteStatementAsync(
            _sql.RetireProviderFile,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                Dialect.AddUuid(command, "id", id);
                Dialect.AddLeaseInstant(command, "at_now", _clock, TimeSpan.Zero);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);

    private async ValueTask ExecuteByIdAsync(string sql, string tenantId, Guid id, CancellationToken cancellationToken)
        => await _context.ExecuteStatementAsync(
            sql,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                Dialect.AddUuid(command, "id", id);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);

    private static bool ReadFlag(DbDataReader reader, int ordinal)
        => Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture) == 1;

    private static ProviderFileRecord Read(DbDataReader reader)
        => new()
        {
            Id = DbHelpers.ToGuid(reader.GetValue(0)),
            Key = new ProviderFileKey
            {
                TenantId = reader.GetString(1),
                AttachmentId = DbHelpers.ToGuid(reader.GetValue(2)),
                Provider = reader.GetString(3),
                CredentialScope = (ProviderCredentialScope)Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
                CredentialRevision = DbHelpers.GetNullableTimestamp(reader, 5),
                Endpoint = reader.GetString(6),
            },
            ProviderFileId = DbHelpers.GetNullableString(reader, 7),
            State = (ProviderFileState)Convert.ToInt32(reader.GetValue(8), CultureInfo.InvariantCulture),
            CreatedAt = DbHelpers.GetTimestamp(reader, 9),
            ExpiresAt = DbHelpers.GetNullableTimestamp(reader, 10),
            IsRetired = !reader.IsDBNull(11),
            DeleteAttempts = Convert.ToInt32(reader.GetValue(12), CultureInfo.InvariantCulture),
        };
}
