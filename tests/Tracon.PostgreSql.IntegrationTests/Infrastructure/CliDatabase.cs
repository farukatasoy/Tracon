using Npgsql;

namespace Tracon.PostgreSql.IntegrationTests.Infrastructure;

/// <summary>A database of its own on the shared server, for a case that runs the <c>tracon</c> tool against it.</summary>
/// <remarks>The database is not dropped; it goes with the container.</remarks>
internal sealed class CliDatabase : IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;

    private CliDatabase(string name, string connectionString)
    {
        Name = name;
        ConnectionString = connectionString;
        _dataSource = NpgsqlDataSource.Create(connectionString);
    }

    /// <summary>Gets the database's name.</summary>
    public string Name { get; }

    /// <summary>Gets the connection string of the database, as the server's superuser.</summary>
    public string ConnectionString { get; }

    /// <summary>Gets the arguments every database command takes.</summary>
    public string[] Arguments => ["--provider", "postgres", "--connection", ConnectionString];

    /// <summary>Creates an empty database: no schema and no extension.</summary>
    /// <param name="fixture">The shared server.</param>
    /// <returns>The database.</returns>
    public static async Task<CliDatabase> CreateAsync(PostgresFixture fixture)
    {
        var name = $"cli_{Guid.NewGuid():N}";

        await using (var server = NpgsqlDataSource.Create(fixture.ConnectionString))
        await using (var command = server.CreateCommand($"CREATE DATABASE {name};"))
        {
            await command.ExecuteNonQueryAsync();
        }

        return new CliDatabase(name, new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name }.ConnectionString);
    }

    /// <summary>Runs one statement.</summary>
    /// <param name="sql">The statement.</param>
    /// <returns>A task.</returns>
    public async Task ExecuteAsync(string sql)
    {
        await using var command = _dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Reads one value.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="sql">The query.</param>
    /// <returns>The value.</returns>
    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = _dataSource.CreateCommand(sql);

        return (T)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Says whether a table or a view exists.</summary>
    /// <param name="qualifiedName">The name with its schema.</param>
    /// <returns><see langword="true"/> when the relation exists.</returns>
    public Task<bool> ExistsAsync(string qualifiedName) => ScalarAsync<bool>($"SELECT to_regclass('{qualifiedName}') IS NOT NULL;");

    /// <summary>Reads the migration ledger of one schema.</summary>
    /// <param name="schema">The schema.</param>
    /// <returns>The applied migrations, in set and number order.</returns>
    public async Task<IReadOnlyList<(string Set, int Id)>> LedgerAsync(string schema)
    {
        await using var command = _dataSource.CreateCommand($"SELECT set_name, id FROM {schema}.__migrations ORDER BY set_name, id;");
        await using var reader = await command.ExecuteReaderAsync();

        var rows = new List<(string Set, int Id)>();

        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetInt32(1)));
        }

        return rows;
    }

    /// <summary>Writes a stored session of one envelope generation.</summary>
    /// <param name="schema">The schema.</param>
    /// <param name="id">The session identifier.</param>
    /// <param name="generation">The envelope generation.</param>
    /// <returns>A task.</returns>
    public Task InsertSessionAsync(string schema, string id, int generation)
        => ExecuteAsync($$"""
            INSERT INTO {{schema}}.sessions (id, tenant_id, agent_name, state, state_schema_version, state_maf_version, created_at, updated_at, version)
            VALUES ('{{id}}', 'default', 'test-agent', '{}', {{generation}}, '1.18.0', now(), now(), 1);
            """);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}
