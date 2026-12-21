using System.Data.Common;

namespace Tracon;

/// <summary>Tenant-isolated store for attachments in the SQL database.</summary>
/// <remarks>
/// When <see cref="IAttachmentStorage"/> is registered, the content lives there,
/// <c>attachments.content</c> stays <c>NULL</c>, and <c>external_uri</c> is filled
/// in. When it is not registered, the content is carried directly in the
/// <c>bytea</c> column. Either place takes the same bytes: the protection envelope
/// when <see cref="ProtectedColumn.AttachmentContent"/> is in scope.
/// </remarks>
internal sealed class SqlAttachmentStore : IAttachmentStore
{
    private readonly SqlStoreContext _context;
    private readonly SqlQueriesBase _sql;
    private readonly IAttachmentStorage? _storage;

    /// <summary>Creates a new attachment store.</summary>
    /// <param name="context">The store context.</param>
    /// <param name="storage">The external store the content is written to when registered.</param>
    /// <exception cref="ArgumentNullException">One of the dependencies is <see langword="null"/>.</exception>
    public SqlAttachmentStore(
        SqlStoreContext context,
        IAttachmentStorage? storage = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        _context = context;
        _sql = context.Sql;
        _storage = storage;
    }

    /// <summary>The gateway for provider-specific behavior.</summary>
    private SqlDialect Dialect => _context.Dialect;

    /// <inheritdoc />
    public async ValueTask<AttachmentDescriptor> SaveAsync(
        AttachmentContent content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        // Folded before anything is written: the external storage receives it, and the descriptor is built from it.
        // A tenant the store refuses must be refused before the content leaves, not after (the bytes would stay
        // with no row to find them by).
        var tenantId = AmbientTenantScope.Normalize(content.TenantId);
        var id = TraconId.NewId();
        var now = DateTimeOffset.UtcNow;
        var sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content.Data.Span));

        byte[]? dbContent = null;
        Uri? externalUri = null;

        if (_storage is not null)
        {
            // The external storage takes what the column would have taken: the protection envelope when the content is in
            // scope, the file itself otherwise. A storage that holds plaintext would make the protection a promise about
            // one of the two places the content can live.
            var payload = ProtectedValue.WriteBytes(_context, ProtectedColumn.AttachmentContent, content.Data.ToArray())!;
            using var stream = new MemoryStream(payload, writable: false);
            externalUri = await _storage
                .WriteAsync(tenantId, id, stream, content.MediaType, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            dbContent = content.Data.ToArray();
        }

        await _context.ExecuteStatementAsync(
            _sql.InsertAttachment,
            command =>
            {
                DbHelpers.Add(command, "id", id);
                DbHelpers.AddTenant(command, tenantId);
                Dialect.AddText(command, "session_id", content.SessionId);
                Dialect.AddUuid(command, "run_id", content.RunId);
                DbHelpers.Add(command, "file_name", content.FileName);
                DbHelpers.Add(command, "media_type", content.MediaType);
                DbHelpers.Add(command, "byte_size", content.Data.Length);
                DbHelpers.Add(command, "sha256", sha256);
                // The hash above is computed on PLAINTEXT before this call, on
                // purpose: it identifies the file's actual content and must not
                // change depending on whether protection is on.
                Dialect.AddBinary(command, "content", ProtectedValue.WriteBytes(_context, ProtectedColumn.AttachmentContent, dbContent));
                Dialect.AddText(command, "external_uri", externalUri?.ToString());
                Dialect.AddText(command, "created_by", content.CreatedBy);
                Dialect.AddTimestamp(command, "created_at", now);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);

        return new AttachmentDescriptor
        {
            Id = id,
            TenantId = tenantId,
            SessionId = content.SessionId,
            RunId = content.RunId,
            FileName = content.FileName,
            MediaType = content.MediaType,
            ByteSize = content.Data.Length,
            Sha256 = sha256,
            CreatedBy = content.CreatedBy,
            CreatedAt = now,
        };
    }

    /// <inheritdoc />
    public async ValueTask<AttachmentDescriptor?> GetAsync(
        string tenantId,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenantId);

        return await _context.ExecuteStatementAsync(
            _sql.SelectAttachment,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "id", id);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadDescriptor, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<Stream?> OpenReadAsync(
        string tenantId,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenantId);

        var row = await _context.ExecuteStatementAsync(
            _sql.SelectAttachmentContent,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "id", id);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadContentRow, token),
            cancellationToken).ConfigureAwait(false);

        if (row is null)
        {
            return null;
        }

        if (row.ExternalUri is { } externalUri && _storage is not null)
        {
            var external = await _storage.ReadAsync(new Uri(externalUri, UriKind.RelativeOrAbsolute), cancellationToken)
                .ConfigureAwait(false);

            if (external is null)
            {
                return null;
            }

            // Peek the 5-byte binary envelope prefix first. When the external object is not an envelope
            // (protection was off or out of scope), stream it straight through without buffering the whole
            // object into memory. Only an envelope is buffered whole to authenticate and decrypt.
            var header = new byte[5];
            var headerRead = 0;

            while (headerRead < header.Length)
            {
                var n = await external.ReadAsync(header.AsMemory(headerRead), cancellationToken).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                headerRead += n;
            }

            if (!ContentProtectionEnvelope.IsBinaryEnvelope(header.AsSpan(0, headerRead)))
            {
                return new PrefixedStream(header, headerRead, external);
            }

            await using (external.ConfigureAwait(false))
            {
                using var buffer = new MemoryStream();
                buffer.Write(header, 0, headerRead);
                await external.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);

                var stored = buffer.ToArray();

                return new MemoryStream(ProtectedValue.ReadBytes(_context, stored)!, writable: false);
            }
        }

        return row.Content is { } bytes ? new MemoryStream(ProtectedValue.ReadBytes(_context, bytes)!, writable: false) : null;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AttachmentDescriptor>> ListAsync(
        AttachmentQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        return await _context.ExecuteStatementAsync(
            _sql.SelectAttachments,
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId);
                Dialect.AddText(command, "session_id", query.SessionId);
                DbHelpers.Add(command, "skip", query.Skip);
                DbHelpers.Add(command, "take", query.Take);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadDescriptor, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// With <see cref="IAttachmentStorage"/> registered, the external content is
    /// deleted BEFORE the row. The row is the only record of where the content
    /// is, so a storage failure propagates and leaves the row in place. Without
    /// the storage, a row that points at external content is not deleted either:
    /// the call fails and the row stays (see <see cref="ExternalContentWithoutStorage"/>).
    /// </remarks>
    public async ValueTask<bool> DeleteAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenantId);

        var found = await _context.ExecuteStatementAsync(
            _sql.SelectAttachmentExternalUri,
            select =>
            {
                DbHelpers.AddTenant(select, tenantId);
                DbHelpers.Add(select, "id", id);
            },
            (select, token) => DbHelpers.ReadListAsync(select, static reader => DbHelpers.GetNullableString(reader, 0), token),
            cancellationToken).ConfigureAwait(false);

        if (found.Count == 0)
        {
            return false;
        }

        if (_storage is null)
        {
            if (found[0] is not null)
            {
                throw ExternalContentWithoutStorage(1);
            }

            return await DeleteRowAsync(tenantId, id, cancellationToken).ConfigureAwait(false);
        }

        return await DeleteContentThenRowAsync(_storage, tenantId, id, found[0], cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// With <see cref="IAttachmentStorage"/> registered, each attachment is
    /// deleted as <see cref="DeleteAsync"/> deletes it: content first, row
    /// second. The first storage failure propagates; the rows not yet reached
    /// stay, so a retry deletes them. Without the storage, a session that has an
    /// attachment with external content deletes nothing: the call fails and every
    /// row stays (see <see cref="ExternalContentWithoutStorage"/>).
    /// </remarks>
    public async ValueTask<int> DeleteBySessionAsync(
        string tenantId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenantId);
        ArgumentNullException.ThrowIfNull(sessionId);

        var rows = await _context.ExecuteStatementAsync(
            _sql.SelectAttachmentExternalUrisBySession,
            select =>
            {
                DbHelpers.AddTenant(select, tenantId);
                DbHelpers.Add(select, "session_id", sessionId);
            },
            (select, token) => DbHelpers.ReadListAsync(select, static reader => (Id: reader.GetGuid(0), ExternalUri: DbHelpers.GetNullableString(reader, 1)), token),
            cancellationToken).ConfigureAwait(false);

        if (_storage is null)
        {
            // Nothing is deleted when one row points at content this application can no longer reach: the row is the only
            // record of where the bytes are, and the session's other attachments wait for the call that can delete them all.
            var external = rows.Count(static row => row.ExternalUri is not null);

            if (external > 0)
            {
                throw ExternalContentWithoutStorage(external);
            }
        }

        if (_storage is not null)
        {
            var count = 0;

            foreach (var row in rows)
            {
                if (await DeleteContentThenRowAsync(_storage, tenantId, row.Id, row.ExternalUri, cancellationToken)
                        .ConfigureAwait(false))
                {
                    count++;
                }
            }

            return count;
        }

        var deleted = await _context.ExecuteStatementAsync(
            _sql.DeleteAttachmentsBySession,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "session_id", sessionId);
            },
            (command, token) => DbHelpers.ReadListAsync(command, static reader => DbHelpers.GetNullableString(reader, 0), token),
            cancellationToken).ConfigureAwait(false);

        return deleted.Count;
    }

    /// <summary>The failure of a delete that would leave external content with nothing that names it.</summary>
    /// <param name="count">How many attachments hold external content.</param>
    /// <returns>The exception to throw; nothing was deleted.</returns>
    /// <remarks>
    /// The text names no location and no tenant: it reaches the log of the caller and, through it, an operator who may not
    /// be allowed to read either.
    /// </remarks>
    private static TraconException ExternalContentWithoutStorage(int count)
        => new(
            $"{count} attachment(s) hold their content in external storage, but no IAttachmentStorage is registered, so the " +
            "content cannot be deleted. Nothing was deleted: the rows are the only record of where the content is. Register " +
            "the storage that holds it and delete again.");

    /// <summary>Deletes an attachment's external content, then its row.</summary>
    /// <param name="storage">The external content store.</param>
    /// <param name="tenantId">The tenant id.</param>
    /// <param name="id">The attachment id.</param>
    /// <param name="externalUri">The external location; <see langword="null"/> when the content is in the row.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the row was deleted.</returns>
    private async ValueTask<bool> DeleteContentThenRowAsync(
        IAttachmentStorage storage,
        string tenantId,
        Guid id,
        string? externalUri,
        CancellationToken cancellationToken)
    {
        if (externalUri is not null)
        {
            await storage.DeleteAsync(new Uri(externalUri, UriKind.RelativeOrAbsolute), cancellationToken)
                .ConfigureAwait(false);
        }

        return await DeleteRowAsync(tenantId, id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes an attachment row.</summary>
    /// <param name="tenantId">The tenant id.</param>
    /// <param name="id">The attachment id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when a row was deleted.</returns>
    private async ValueTask<bool> DeleteRowAsync(string tenantId, Guid id, CancellationToken cancellationToken)
    {
        var deleted = await _context.ExecuteStatementAsync(
            _sql.DeleteAttachment,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "id", id);
            },
            (command, token) => DbHelpers.ReadListAsync(command, static reader => DbHelpers.GetNullableString(reader, 0), token),
            cancellationToken).ConfigureAwait(false);

        return deleted.Count > 0;
    }

    private static AttachmentDescriptor ReadDescriptor(DbDataReader reader) => new()
    {
        Id = reader.GetGuid(0),
        TenantId = reader.GetString(1),
        SessionId = DbHelpers.GetNullableString(reader, 2),
        RunId = reader.IsDBNull(3) ? null : reader.GetGuid(3),
        FileName = reader.GetString(4),
        MediaType = reader.GetString(5),
        ByteSize = reader.GetInt64(6),
        Sha256 = reader.GetString(7),
        CreatedBy = DbHelpers.GetNullableString(reader, 8),
        CreatedAt = DbHelpers.GetTimestamp(reader, 9),
    };

    private static ContentRow ReadContentRow(DbDataReader reader) => new(
        reader.IsDBNull(0) ? null : (byte[])reader.GetValue(0),
        DbHelpers.GetNullableString(reader, 1));

    private sealed record ContentRow(byte[]? Content, string? ExternalUri);

    /// <summary>
    /// Streams the already-peeked header bytes followed directly by the remainder of the inner stream,
    /// avoiding buffering plaintext external attachments into memory.
    /// </summary>
    private sealed class PrefixedStream(byte[] prefix, int prefixLength, Stream inner) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_offset < prefixLength)
            {
                var toCopy = Math.Min(buffer.Length, prefixLength - _offset);
                prefix.AsSpan(_offset, toCopy).CopyTo(buffer);
                _offset += toCopy;
                return toCopy;
            }

            return inner.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < prefixLength)
            {
                var toCopy = Math.Min(buffer.Length, prefixLength - _offset);
                prefix.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
                _offset += toCopy;
                return ValueTask.FromResult(toCopy);
            }

            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
