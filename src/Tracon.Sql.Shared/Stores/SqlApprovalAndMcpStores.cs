using System.Data.Common;
using System.Text;
using System.Text.Json;

namespace Tracon;

/// <summary>
/// Stores persistent approval rules in the SQL database.
/// </summary>
/// <remarks>
/// Rules are read on every tool call; the query goes through the
/// <c>(tenant_id, created_at)</c> index. The tenant filter applies on
/// <strong>every</strong> operation.
/// </remarks>
internal sealed class SqlToolApprovalRuleStore : IToolApprovalRuleStore
{
    private readonly SqlStoreContext _context;
    private readonly SqlQueriesBase _sql;

    /// <summary>Creates a new rule store.</summary>
    /// <param name="context">The store context.</param>
    /// <exception cref="ArgumentNullException">One of the dependencies is <see langword="null"/>.</exception>
    public SqlToolApprovalRuleStore(
        SqlStoreContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        _context = context;
        _sql = context.Sql;
    }

    /// <summary>The gateway for provider-specific behavior.</summary>
    private SqlDialect Dialect => _context.Dialect;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ToolApprovalRule>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        return await _context.ExecuteStatementAsync(
            _sql.SelectToolApprovalRules,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadRule, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ToolApprovalRule> AddAsync(
        ToolApprovalRule rule,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);

        // Uses ON CONFLICT ... DO UPDATE (with a no-op assignment): DO NOTHING
        // does not return a row, which would require a second query to read
        // the existing rule.
        var saved = await _context.ExecuteUpsertAsync(
            _sql.InsertToolApprovalRule,
            command =>
            {
                DbHelpers.Add(command, "id", rule.Id == Guid.Empty ? TraconId.NewId() : rule.Id);
                DbHelpers.AddTenant(command, rule.TenantId);
                AddNullableText(command, "agent_name", rule.AgentName);
                DbHelpers.Add(command, "tool_name", rule.ToolName);
                AddNullableText(command, "arguments_hash", rule.ArgumentsHash);
                Dialect.AddJsonb(
                    command,
                    "argument_conditions",
                    rule.ArgumentConditions.Count == 0
                        ? null
                        : JsonSerializer.Serialize(rule.ArgumentConditions, TraconJsonContext.Default.IReadOnlyListToolArgumentCondition));
                AddNullableText(command, "conditions_hash", ToolArgumentConditionFingerprint.Compute(rule.ArgumentConditions));
                AddNullableText(command, "source_fingerprint", rule.SourceFingerprint);
                AddNullableText(command, "created_by", rule.CreatedBy);
                Dialect.AddTimestamp(command, "created_at", rule.CreatedAt);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadRule, token),
            cancellationToken).ConfigureAwait(false);

        return saved ?? rule;
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(
        string tenantId,
        Guid ruleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        return await _context.ExecuteStatementAsync(
            _sql.DeleteToolApprovalRule,
            command =>
            {
                DbHelpers.Add(command, "id", ruleId);
                DbHelpers.AddTenant(command, tenantId);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;
    }

    // 🚨 New columns are ALWAYS appended at the end:
    // argument_conditions reads by fixed ordinal 7, after the original seven columns,
    // and source_fingerprint by ordinal 8 after it.
    private static ToolApprovalRule ReadRule(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            TenantId = reader.GetString(1),
            AgentName = DbHelpers.GetNullableString(reader, 2),
            ToolName = reader.GetString(3),
            ArgumentsHash = DbHelpers.GetNullableString(reader, 4),
            CreatedBy = DbHelpers.GetNullableString(reader, 5),
            CreatedAt = DbHelpers.GetTimestamp(reader, 6),
            ArgumentConditions = ReadConditions(DbHelpers.GetNullableString(reader, 7)),
            SourceFingerprint = DbHelpers.GetNullableString(reader, 8),
        };

    private static IReadOnlyList<ToolArgumentCondition> ReadConditions(string? json)
        => string.IsNullOrEmpty(json)
            ? []
            : JsonSerializer.Deserialize(json, TraconJsonContext.Default.IReadOnlyListToolArgumentCondition) ?? [];

    private void AddNullableText(DbCommand command, string name, string? value)
        => Dialect.AddText(command, name, value);
}

/// <summary>
/// Stores MCP server definitions in the SQL database.
/// </summary>
/// <remarks>
/// <strong>Carries no secret.</strong> Only the name of the configuration key
/// whose value resolves the authorization credential is stored; the value
/// itself is never written to this table.
/// </remarks>
internal sealed class SqlMcpServerStore : IMcpServerStore
{
    private readonly SqlStoreContext _context;
    private readonly SqlQueriesBase _sql;

    /// <summary>Creates a new MCP server store.</summary>
    /// <param name="context">The store context.</param>
    /// <exception cref="ArgumentNullException">One of the dependencies is <see langword="null"/>.</exception>
    public SqlMcpServerStore(
        SqlStoreContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        _context = context;
        _sql = context.Sql;
    }

    /// <summary>The gateway for provider-specific behavior.</summary>
    private SqlDialect Dialect => _context.Dialect;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<McpServerDefinition>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        return await _context.ExecuteStatementAsync(
            _sql.SelectMcpServers,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadServer, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<McpServerDefinition?> GetAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return await _context.ExecuteStatementAsync(
            _sql.SelectMcpServer,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "name", name);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadServer, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<McpServerDefinition> SaveAsync(
        McpServerDefinition server,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);

        var saved = await _context.ExecuteUpsertAsync(
            _sql.UpsertMcpServer,
            command =>
            {
                DbHelpers.Add(command, "id", server.Id == Guid.Empty ? TraconId.NewId() : server.Id);
                DbHelpers.AddTenant(command, server.TenantId);
                DbHelpers.Add(command, "name", server.Name);
                AddNullableText(command, "description", server.Description);
                DbHelpers.Add(command, "endpoint", server.Endpoint.ToString());
                DbHelpers.Add(command, "transport", (short)server.Transport);
                Dialect.AddJsonb(command, "headers", WriteHeaders(server.Headers));
                Dialect.AddJsonb(command, "header_configuration_keys", WriteHeaders(server.HeaderConfigurationKeys));
                DbHelpers.Add(command, "enabled", server.Enabled);
                DbHelpers.Add(command, "requires_approval", server.RequiresApproval);
                Dialect.AddTimestamp(command, "now", DateTimeOffset.UtcNow);
                DbHelpers.Add(command, "oauth_enabled", server.OAuthEnabled);
                AddNullableText(command, "oauth_client_id", StoredClientId(server));
                AddNullableText(command, "oauth_client_secret_configuration_key", server.OAuthClientSecretConfigurationKey);
                AddNullableText(command, "oauth_scopes", server.OAuthScopes);
                DbHelpers.Add(command, "oauth_authorization_mode", (short)server.OAuthAuthorizationMode);
                DbHelpers.Add(command, "oauth_client_registration", (short)server.OAuthClientRegistration);
                AddNullableText(command, "oauth_issuer", string.IsNullOrEmpty(server.OAuthIssuer) ? null : server.OAuthIssuer);
                DbHelpers.Add(command, "keep_oauth_issuer", server.OAuthIssuer is null);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadServer, token),
            cancellationToken).ConfigureAwait(false);

        return saved ?? server;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TrySetOAuthIssuerAsync(
        string tenantId,
        Guid serverId,
        string? expected,
        string issuer,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);

        return await _context.ExecuteStatementAsync(
            _sql.UpdateMcpServerOAuthIssuer,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "id", serverId);
                AddNullableText(command, "expected", expected);
                AddNullableText(command, "oauth_issuer", issuer);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return await _context.ExecuteStatementAsync(
            _sql.DeleteMcpServer,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "name", name);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <summary>
    /// What the <c>oauth_client_id</c> column holds for a document client with no id: a build that does not know the
    /// <c>oauth_client_registration</c> column reads the id alone, and an empty one would make its MCP SDK register a
    /// client dynamically and keep the client secret that returns. With this value it presents an id the provider
    /// refuses instead.
    /// </summary>
    internal const string DocumentClientPlaceholder = "tracon:client-id-metadata-document";

    private static string? StoredClientId(McpServerDefinition server)
        => server.OAuthClientRegistration == McpOAuthClientRegistration.ClientMetadataDocument
            && string.IsNullOrWhiteSpace(server.OAuthClientId)
                ? DocumentClientPlaceholder
                : server.OAuthClientId;

    private static string? ReadClientId(DbDataReader reader, McpOAuthClientRegistration registration)
    {
        var value = DbHelpers.GetNullableString(reader, 12);

        return registration == McpOAuthClientRegistration.ClientMetadataDocument
            && string.Equals(value, DocumentClientPlaceholder, StringComparison.Ordinal)
                ? null
                : value;
    }

    // Headers are a flat string dictionary; written by hand with Utf8JsonWriter
    // (reflection-free, AOT-compatible). jsonb is safe here because the value
    // carries no polymorphic type discriminator.
    private static string WriteHeaders(IReadOnlyDictionary<string, string> headers)
    {
        var buffer = new MemoryStream();
        var writer = new Utf8JsonWriter(buffer);

        writer.WriteStartObject();

        foreach (var pair in headers)
        {
            writer.WriteString(pair.Key, pair.Value);
        }

        writer.WriteEndObject();
        writer.Flush();

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static Dictionary<string, string> ReadHeaders(string? json, StringComparer comparer)
    {
        var headers = new Dictionary<string, string>(comparer);

        if (string.IsNullOrEmpty(json))
        {
            return headers;
        }

        using var document = JsonDocument.Parse(json);

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return headers;
        }

        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                headers[property.Name] = property.Value.GetString() ?? string.Empty;
            }
        }

        return headers;
    }

    private static McpServerDefinition ReadServer(DbDataReader reader)
    {
        // Near the end of the column list (McpServerColumns): the reader addresses columns by position.
        var registration = (McpOAuthClientRegistration)reader.GetInt16(17);

        return new()
        {
            Id = reader.GetGuid(0),
            TenantId = reader.GetString(1),
            Name = reader.GetString(2),
            Description = DbHelpers.GetNullableString(reader, 3),
            Endpoint = new Uri(reader.GetString(4)),
            Transport = (McpTransportMode)reader.GetInt16(5),
            Headers = ReadHeaders(DbHelpers.GetNullableString(reader, 6), StringComparer.Ordinal),
            Enabled = reader.GetBoolean(7),
            RequiresApproval = reader.GetBoolean(8),
            CreatedAt = DbHelpers.GetTimestamp(reader, 9),
            UpdatedAt = DbHelpers.GetTimestamp(reader, 10),
            OAuthEnabled = reader.GetBoolean(11),
            OAuthClientId = ReadClientId(reader, registration),
            OAuthClientSecretConfigurationKey = DbHelpers.GetNullableString(reader, 13),
            OAuthScopes = DbHelpers.GetNullableString(reader, 14),
            OAuthAuthorizationMode = (McpOAuthAuthorizationMode)reader.GetInt16(15),

            // The indexer keeps the last spelling if a
            // hand-written row repeats a name in another case; the save path
            // rejects that for new records.
            HeaderConfigurationKeys = ReadHeaders(DbHelpers.GetNullableString(reader, 16), StringComparer.OrdinalIgnoreCase),
            OAuthClientRegistration = registration,
            OAuthIssuer = DbHelpers.GetNullableString(reader, 18),
        };
    }

    private void AddNullableText(DbCommand command, string name, string? value)
        => Dialect.AddText(command, name, value);
}

/// <summary>
/// Stores tenant records in the SQL database.
/// </summary>
/// <remarks>
/// A tenant record is not mandatory: <c>tenant_id</c> in other tables is the
/// same text as this table's <c>slug</c> value, but it is not linked by a
/// foreign key. Deleting the record does not delete the tenant's data.
/// </remarks>
internal sealed class SqlTenantStore : ITenantStore
{
    private readonly SqlStoreContext _context;
    private readonly SqlQueriesBase _sql;

    /// <summary>Creates a new tenant store.</summary>
    /// <param name="context">The store context.</param>
    /// <exception cref="ArgumentNullException">One of the dependencies is <see langword="null"/>.</exception>
    public SqlTenantStore(
        SqlStoreContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        _context = context;
        _sql = context.Sql;
    }

    /// <summary>The gateway for provider-specific behavior.</summary>
    private SqlDialect Dialect => _context.Dialect;

    /// <inheritdoc />
    [TenantAgnostic(
        "The tenant registry itself sits ABOVE tenants: listing returns every tenant in the installation and exists for the management surface (Admin policy). A tenant filter here reduces to 'list yourself' and is meaningless.")]
    public async ValueTask<IReadOnlyList<TenantDescriptor>> ListAsync(CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteStatementAsync(
            _sql.SelectTenants,
            static command => { },
            (command, token) => DbHelpers.ReadListAsync(command, ReadTenant, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "The tenant registry itself sits ABOVE tenants; saving OPENS a new tenant and does not touch an existing tenant's data.")]
    public async ValueTask<TenantDescriptor> SaveAsync(
        TenantDescriptor tenant,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenant);

        var saved = await _context.ExecuteUpsertAsync(
            _sql.UpsertTenantDescriptor,
            command =>
            {
                DbHelpers.Add(command, "id", tenant.Id == Guid.Empty ? TraconId.NewId() : tenant.Id);
                // The slug IS the tenant identifier — the same text every other table
                // stores as tenant_id — so it is folded the same way. Without this a
                // record saved as 'Acme' would name a tenant the runtime never
                // resolves, and DELETE with the canonical spelling would answer 404.
                DbHelpers.Add(command, "slug", AmbientTenantScope.Normalize(tenant.Slug));
                DbHelpers.Add(command, "display_name", tenant.DisplayName);
                Dialect.AddTimestamp(command, "created_at", tenant.CreatedAt == default ? DateTimeOffset.UtcNow : tenant.CreatedAt);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadTenant, token),
            cancellationToken).ConfigureAwait(false);

        return saved ?? tenant;
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "The tenant registry itself sits ABOVE tenants; deleting removes a tenant's RECORD and exists for the management surface.")]
    public async ValueTask<bool> DeleteAsync(string slug, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);

        return await _context.ExecuteStatementAsync(
            _sql.DeleteTenant,
            command =>
            {
                DbHelpers.Add(command, "slug", AmbientTenantScope.Normalize(slug));
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;
    }

    private static TenantDescriptor ReadTenant(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            Slug = reader.GetString(1),
            DisplayName = reader.GetString(2),
            CreatedAt = DbHelpers.GetTimestamp(reader, 3),
        };
}
