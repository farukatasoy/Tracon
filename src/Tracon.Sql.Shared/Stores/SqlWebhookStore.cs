using System.Data.Common;
using System.Text.Json;

namespace Tracon;

/// <summary>Stores webhook subscriptions and delivery history in the SQL database.</summary>
/// <remarks>
/// This store never writes or reads a <strong>secret</strong>; it only holds
/// the <em>name</em> of the configuration key the secret will be read from.
/// The database backup, audit trail, and UI response therefore carry
/// no secret.
/// </remarks>
internal sealed class SqlWebhookStore : IWebhookStore
{
    private readonly SqlStoreContext _context;
    private readonly SqlQueriesBase _sql;

    /// <summary>Creates a new webhook store.</summary>
    /// <param name="context">The store context.</param>
    /// <exception cref="ArgumentNullException">One of the dependencies is <see langword="null"/>.</exception>
    public SqlWebhookStore(SqlStoreContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        _context = context;
        _sql = context.Sql;
    }

    /// <summary>The gateway for provider-specific behavior.</summary>
    private SqlDialect Dialect => _context.Dialect;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WebhookSubscription>> ListSubscriptionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        return await _context.ExecuteStatementAsync(
            _sql.SelectWebhookSubscriptions,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadSubscription, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WebhookSubscription?> GetSubscriptionAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return await _context.ExecuteStatementAsync(
            _sql.SelectWebhookSubscription,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "name", name);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadSubscription, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WebhookSubscription>> FindForEventAsync(
        string tenantId,
        string eventType,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);

        return await _context.ExecuteStatementAsync(
            _sql.SelectWebhookSubscriptionsForEvent,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "event_type", eventType);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadSubscription, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WebhookSubscription> SaveSubscriptionAsync(
        WebhookSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        var saved = await _context.ExecuteUpsertAsync(
            _sql.UpsertWebhookSubscription,
            command =>
            {
                DbHelpers.Add(command, "id", subscription.Id);
                DbHelpers.AddTenant(command, subscription.TenantId);
                DbHelpers.Add(command, "name", subscription.Name);
                DbHelpers.Add(command, "url", subscription.Url);
                Dialect.AddTextArray(command, "events", subscription.Events);
                Dialect.AddText(command, "secret_configuration_key", subscription.SecretConfigurationKey);
                Dialect.AddJsonb(command, "headers", SerializeHeaders(subscription.Headers));
                Dialect.AddJsonb(command, "header_configuration_keys", SerializeHeaders(subscription.HeaderConfigurationKeys));
                DbHelpers.Add(command, "enabled", subscription.Enabled);
                DbHelpers.Add(command, "consecutive_failures", subscription.ConsecutiveFailures);
                Dialect.AddTimestamp(command, "created_at", subscription.CreatedAt);
                Dialect.AddTimestamp(command, "updated_at", subscription.UpdatedAt);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadSubscription, token),
            cancellationToken).ConfigureAwait(false);

        return saved ?? subscription;
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteSubscriptionAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        // The delivery history is deleted along with it via ON DELETE CASCADE (migration 0012).

        return await _context.ExecuteStatementAsync(
            _sql.DeleteWebhookSubscription,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "name", name);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "The delivery worker processes the outcome using the subscription id carried by the delivery; there is no separate tenant intent in the call.")]
    public async ValueTask<bool> RecordSubscriptionOutcomeAsync(
        Guid subscriptionId,
        Guid deliveryId,
        bool succeeded,
        int disableThreshold,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
    {
        if (deliveryId == Guid.Empty)
        {
            throw new ArgumentException("A delivery id is required: an empty one would make every delivery the same one.", nameof(deliveryId));
        }

        // One call shape for every provider: the SQLite text is two statements that must not be interleaved with
        // another writer's, so the call runs in a transaction. On PostgreSQL and SQL Server the text is one
        // statement and the transaction costs two round trips on a path that runs once per delivery that ran out
        // of attempts.
        return await _context.ExecuteInTransactionAsync(
            async (connection, transaction) =>
            {
                var command = _context.CreateCommand(_sql.UpdateWebhookSubscriptionOutcome, connection, transaction);
                DbHelpers.Add(command, "id", subscriptionId);

                // One parameter is both written and compared: on SQLite the GUID's text is the same in both places.
                DbHelpers.Add(command, "delivery_id", deliveryId);
                DbHelpers.Add(command, "succeeded", succeeded);
                DbHelpers.Add(command, "threshold", disableThreshold);
                Dialect.AddTimestamp(command, "updated_at", updatedAt);

                var answer = await DbHelpers.ExecuteScalarAsync(command, cancellationToken).ConfigureAwait(false);

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

                return answer is not null && DbHelpers.ToBoolean(answer);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WebhookDelivery> CreateDeliveryAsync(
        WebhookDelivery delivery,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);

        // Folded here, not only inside AddTenant: it is the form the row holds whichever spelling the caller wrote.
        var tenantId = AmbientTenantScope.Normalize(delivery.TenantId);

        // The record that goes back to the caller is the row, read in the transaction that wrote it: the text and the
        // times as the store holds them (U+0000 is stored as U+FFFD, PostgreSQL keeps microseconds), the same record
        // GetDeliveryAsync reports an instant later.
        return await _context.ExecuteInTransactionAsync(
            async (connection, transaction) =>
            {
                var insert = _context.CreateCommand(_sql.InsertWebhookDelivery, connection, transaction);
                DbHelpers.Add(insert, "id", delivery.Id);
                DbHelpers.Add(insert, "subscription_id", delivery.SubscriptionId);
                DbHelpers.AddTenant(insert, tenantId);
                DbHelpers.Add(insert, "event_type", delivery.EventType);
                DbHelpers.Add(insert, "payload", delivery.Payload);
                DbHelpers.Add(insert, "status", (short)delivery.Status);
                DbHelpers.Add(insert, "attempt", (short)delivery.Attempt);
                Dialect.AddInt32(insert, "response_code", delivery.ResponseCode);
                Dialect.AddText(insert, "error", delivery.Error);
                Dialect.AddTimestamp(insert, "created_at", delivery.CreatedAt);
                Dialect.AddTimestamp(insert, "delivered_at", delivery.DeliveredAt);
                await DbHelpers.ExecuteAsync(insert, cancellationToken).ConfigureAwait(false);

                var select = _context.CreateCommand(_sql.SelectWebhookDelivery, connection, transaction);
                DbHelpers.Add(select, "id", delivery.Id);

                var stored = await DbHelpers.ReadSingleAsync(select, ReadDelivery, cancellationToken).ConfigureAwait(false)
                    ?? throw new TraconException($"The webhook delivery {delivery.Id} could not be read back after it was written.");

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

                return stored;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "The delivery job reads the delivery whose id it carries, which carries its own tenant. An endpoint that takes the id from a caller compares the record's tenant and subscription with the caller's before it uses it.")]
    public async ValueTask<WebhookDelivery?> GetDeliveryAsync(
        Guid deliveryId,
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteStatementAsync(
            _sql.SelectWebhookDelivery,
            command =>
            {
                DbHelpers.Add(command, "id", deliveryId);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadDelivery, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "The delivery id comes from the job queue, or from a redelivery that already matched the record against the caller's tenant.")]
    public async ValueTask RecordDeliveryResultAsync(
        WebhookDeliveryResult result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        await _context.ExecuteStatementAsync(
            _sql.UpdateWebhookDeliveryResult,
            command =>
            {
                DbHelpers.Add(command, "id", result.DeliveryId);
                DbHelpers.Add(command, "status", (short)result.Status);
                DbHelpers.Add(command, "attempt", (short)result.Attempt);
                Dialect.AddInt32(command, "response_code", result.ResponseCode);
                Dialect.AddText(command, "error", result.Error);
                Dialect.AddTimestamp(command, "recorded_at", result.RecordedAt);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryReopenDeliveryAsync(
        string tenantId,
        Guid deliveryId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        // One conditional UPDATE: of two concurrent calls, the database lets only the first see the delivery ended.
        return await _context.ExecuteStatementAsync(
            _sql.ReopenWebhookDelivery,
            command =>
            {
                DbHelpers.Add(command, "id", deliveryId);
                DbHelpers.AddTenant(command, tenantId);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WebhookDelivery>> QueryDeliveriesAsync(
        WebhookDeliveryQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        return await _context.ExecuteStatementAsync(
            _sql.SelectWebhookDeliveries,
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId);
                // 🚨 In the `(@p IS NULL OR col = @p)` pattern, when the parameter is
                // NULL the driver cannot infer its type (`42P08`). Optional filter
                // parameters are therefore typed EXPLICITLY.
                Dialect.AddUuid(command, "subscription_id", query.SubscriptionId);
                Dialect.AddInt16(command, "status", query.Status is { } status ? (short?)status : null);
                DbHelpers.Add(command, "skip", Math.Max(0, query.Skip));
                DbHelpers.Add(command, "take", Math.Max(1, query.Take));
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadDelivery, token),
            cancellationToken).ConfigureAwait(false);
    }

    private static string SerializeHeaders(IReadOnlyDictionary<string, string> headers)
    {
        if (headers.Count == 0)
        {
            return "{}";
        }

        // 🚨 Copied with the indexer, not ToDictionary: an Ordinal source that
        // carries 'X-A' and 'x-a' made ToDictionary throw ArgumentException and
        // the save answered 500. The last spelling wins, as it does when the
        // record is read back; the HTTP save rejects such a pair with 400
        // before it gets here.
        var copy = new Dictionary<string, string>(headers.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var (name, value) in headers)
        {
            copy[name] = value;
        }

        // Source-generated context: reflection-based serialization is not
        // used, for AOT compatibility.
        return JsonSerializer.Serialize(copy, TraconJsonContext.Default.DictionaryStringString);
    }

    private static Dictionary<string, string> DeserializeHeaders(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var parsed = JsonSerializer.Deserialize(json, TraconJsonContext.Default.DictionaryStringString);

        return parsed is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
    }

    private WebhookSubscription ReadSubscription(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            TenantId = reader.GetString(1),
            Name = reader.GetString(2),
            Url = reader.GetString(3),
            Events = Dialect.ReadTextArray(reader, 4),
            SecretConfigurationKey = DbHelpers.GetNullableString(reader, 5),
            Headers = DeserializeHeaders(DbHelpers.GetNullableString(reader, 6)),
            Enabled = reader.GetBoolean(7),
            ConsecutiveFailures = reader.GetInt32(8),
            CreatedAt = DbHelpers.GetTimestamp(reader, 9),
            UpdatedAt = DbHelpers.GetTimestamp(reader, 10),

            // Last in the column list (WebhookSubscriptionColumns): the column
            // arrived with its own migration, and the reader addresses
            // columns by position.
            HeaderConfigurationKeys = DeserializeHeaders(DbHelpers.GetNullableString(reader, 11)),
        };

    private static WebhookDelivery ReadDelivery(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            SubscriptionId = reader.GetGuid(1),
            TenantId = reader.GetString(2),
            EventType = reader.GetString(3),
            Payload = reader.GetString(4),
            Status = (WebhookDeliveryStatus)reader.GetInt16(5),
            Attempt = reader.GetInt16(6),
            ResponseCode = reader.IsDBNull(7) ? null : reader.GetInt32(7),
            Error = DbHelpers.GetNullableString(reader, 8),
            CreatedAt = DbHelpers.GetTimestamp(reader, 9),
            DeliveredAt = DbHelpers.GetNullableTimestamp(reader, 10),
        };
}
