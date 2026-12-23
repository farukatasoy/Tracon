using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Tracon.Cli.Commands;

/// <summary>
/// What a migration command has to know about the database beyond the pending migrations. Both questions only read.
/// </summary>
internal static class SqlDatabaseProbe
{
    /// <summary>
    /// Refuses <c>--dimensions</c> when the schema holds a vector column of another size. The migration that created the
    /// column does not alter it, so without this the command would report success and the first upload of the
    /// application would fail.
    /// </summary>
    /// <param name="services">The service provider of the target.</param>
    /// <param name="target">The database and the settings.</param>
    /// <param name="outcome">The sentence of the refusal that says what has happened to the database.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="false"/> after writing the refusal to standard error.</returns>
    public static async Task<bool> VerifyDimensionsAsync(
        IServiceProvider services, SqlTarget target, string outcome, CancellationToken cancellationToken)
    {
        if (!target.Knowledge)
        {
            return true;
        }

        var schema = SqlProviderSelector.StorageName(services, target);
        var existing = await ReadVectorDimensionsAsync(target.ConnectionString, schema, cancellationToken).ConfigureAwait(false);

        if (existing is null || existing == target.Dimensions)
        {
            return true;
        }

        Console.Error.WriteLine(
            $"{schema}.document_embeddings.embedding has {existing} dimensions, but --dimensions is {target.Dimensions}. " +
            $"{outcome} Give the Tracon:Knowledge:Dimensions value your application runs with; " +
            "a column of another size needs a migration of your own and new embeddings.");

        return false;
    }

    /// <summary>
    /// Writes one warning line when the ledger holds rows of an optional set the arguments did not name: the database has
    /// that set, and what is pending in it is neither applied nor listed.
    /// </summary>
    /// <param name="services">The service provider of the target.</param>
    /// <param name="target">The database and the settings.</param>
    /// <param name="connectionProven">
    /// Whether the command has already had an answer from the database. If it has not, a connection that cannot be opened is
    /// thrown on: the command's own connection would only wait for the same timeout again.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the warning, if any, has been written.</returns>
    /// <exception cref="DbException">
    /// The database could not be reached and <paramref name="connectionProven"/> is <see langword="false"/>.
    /// </exception>
    public static async Task WarnAboutUnnamedSetsAsync(
        IServiceProvider services, SqlTarget target, bool connectionProven, CancellationToken cancellationToken)
    {
        var unnamed = new List<(string Set, string Option)>();

        if (target.Provider == SqlProvider.PostgreSql && !target.Knowledge)
        {
            unnamed.Add(("knowledge", "--knowledge --dimensions <n>"));
        }

        if (!target.ReadViews)
        {
            unnamed.Add(("views", "--read-views"));
        }

        if (unnamed.Count == 0)
        {
            return;
        }

        var applied = await ReadAppliedSetsAsync(
            target, SqlProviderSelector.StorageName(services, target), connectionProven, cancellationToken).ConfigureAwait(false);
        var missed = unnamed.Where(entry => applied.Contains(entry.Set)).ToArray();

        if (missed.Length == 0)
        {
            return;
        }

        Console.Error.WriteLine(
            $"Warning: this database has the optional migration set(s) {string.Join(", ", missed.Select(static entry => $"'{entry.Set}'"))}, " +
            "which this command does not include: what is pending in them is neither applied nor listed. " +
            $"Add {string.Join(' ', missed.Select(static entry => entry.Option))} to include them.");
    }

    private static async Task<int?> ReadVectorDimensionsAsync(
        string connectionString, string schema, CancellationToken cancellationToken)
    {
        var dataSource = NpgsqlDataSource.Create(connectionString);
        await using (dataSource.ConfigureAwait(false))
        {
            var command = dataSource.CreateCommand(
                "SELECT a.atttypmod FROM pg_catalog.pg_attribute a " +
                "JOIN pg_catalog.pg_class c ON c.oid = a.attrelid " +
                "JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace " +
                "WHERE n.nspname = $1 AND c.relname = 'document_embeddings' AND a.attname = 'embedding' " +
                "AND NOT a.attisdropped;");

            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = schema });

                // pgvector keeps the size of a vector(n) column in the type modifier itself.
                return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int size and > 0
                    ? size
                    : null;
            }
        }
    }

    private static async Task<IReadOnlySet<string>> ReadAppliedSetsAsync(
        SqlTarget target, string storageName, bool connectionProven, CancellationToken cancellationToken)
    {
        // The name has passed the provider's identifier rule: lower case letters, digits and underscores only.
        var ledger = target.Provider == SqlProvider.Sqlite ? $"{storageName}__migrations" : $"{storageName}.__migrations";
        var sets = new HashSet<string>(StringComparer.Ordinal);

        DbConnection connection = target.Provider switch
        {
            SqlProvider.PostgreSql => new NpgsqlConnection(target.ConnectionString),
            SqlProvider.SqlServer => new SqlConnection(target.ConnectionString),
            _ => new SqliteConnection(target.ConnectionString),
        };

        await using (connection.ConfigureAwait(false))
        {
            var opened = false;

            try
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                opened = true;

                var command = connection.CreateCommand();

                await using (command.ConfigureAwait(false))
                {
                    command.CommandText = $"SELECT DISTINCT set_name FROM {ledger};";

                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                    await using (reader.ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            sets.Add(reader.GetString(0));
                        }
                    }
                }
            }
            catch (DbException) when ((opened || connectionProven) && !cancellationToken.IsCancellationRequested)
            {
                // No ledger yet (nothing was ever applied). The warning is advice; the command's result stands.
            }
        }

        return sets;
    }
}
