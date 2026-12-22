using System.Globalization;

namespace Tracon.Cli.Commands;

/// <summary>The SQL providers the database commands reach.</summary>
internal enum SqlProvider
{
    PostgreSql,
    SqlServer,
    Sqlite,
}

/// <summary>
/// The database a command works on, as its arguments describe it: the provider, the connection string and the storage
/// settings the application gives its own <c>Use*</c> call.
/// </summary>
/// <remarks>
/// The tool never reads the application's configuration, so every setting that differs from the default arrives as an
/// argument. An argument the provider has no setting for is refused, not ignored: ignored, it would let the command work
/// on another schema than the one asked for.
/// </remarks>
internal sealed record SqlTarget
{
    private const string ProviderOption = "--provider";
    private const string ConnectionOption = "--connection";
    private const string SchemaOption = "--schema";
    private const string TablePrefixOption = "--table-prefix";
    private const string ReadViewsOption = "--read-views";
    private const string KnowledgeOption = "--knowledge";
    private const string DimensionsOption = "--dimensions";

    public required SqlProvider Provider { get; init; }

    public required string ConnectionString { get; init; }

    /// <summary><c>SchemaName</c> of the server providers; <see langword="null"/> keeps the provider's default.</summary>
    public string? SchemaName { get; init; }

    /// <summary><c>TablePrefix</c> of SQLite; <see langword="null"/> keeps the provider's default.</summary>
    public string? TablePrefix { get; init; }

    /// <summary>Whether the read view migration set is part of the command.</summary>
    public bool ReadViews { get; init; }

    /// <summary>Whether the knowledge migration set is part of the command.</summary>
    public bool Knowledge { get; init; }

    /// <summary>The embedding dimensions of the knowledge set; set exactly when <see cref="Knowledge"/> is.</summary>
    public int? Dimensions { get; init; }

    /// <summary>The provider only: the text a record generates would carry the connection string.</summary>
    /// <returns>The provider name.</returns>
    public override string ToString() => Provider.ToString();

    /// <summary>Reads the arguments of <c>state-check</c>: the database and the storage names.</summary>
    /// <param name="args">The command arguments.</param>
    /// <returns>The database the command works on.</returns>
    /// <exception cref="CliArgumentException">
    /// An argument is missing, has no value, is not one the command takes, or the provider does not take it.
    /// </exception>
    public static SqlTarget Parse(IReadOnlyList<string> args)
    {
        CliArgs.RequireKnown(
            args, [ProviderOption, ConnectionOption, SchemaOption, TablePrefixOption, "--sample"], ["--json"]);

        return ReadDatabase(args);
    }

    /// <summary>
    /// Reads the arguments of <c>migrate</c> and <c>migrate status</c>: the database, the storage names and the optional
    /// migration sets.
    /// </summary>
    /// <param name="args">The command arguments.</param>
    /// <returns>The database the command works on.</returns>
    /// <exception cref="CliArgumentException">
    /// An argument is missing, has no value, is not one the command takes, or the provider does not take it.
    /// </exception>
    public static SqlTarget ParseWithMigrationSets(IReadOnlyList<string> args)
    {
        CliArgs.RequireKnown(
            args,
            [ProviderOption, ConnectionOption, SchemaOption, TablePrefixOption, DimensionsOption],
            [ReadViewsOption, KnowledgeOption]);

        var target = ReadDatabase(args);
        var readViews = CliArgs.HasFlag(args, ReadViewsOption);
        var knowledge = CliArgs.HasFlag(args, KnowledgeOption);
        var rawDimensions = ReadValue(args, DimensionsOption);

        if (knowledge && target.Provider != SqlProvider.PostgreSql)
        {
            throw new CliArgumentException($"{KnowledgeOption} is only supported by the postgres provider.");
        }

        if (knowledge && rawDimensions is null)
        {
            // No default on purpose: the column is created with this size and is not altered later.
            throw new CliArgumentException(
                $"{KnowledgeOption} requires {DimensionsOption} <n>. The vector column is created with that size, " +
                "so give the Tracon:Knowledge:Dimensions value your application runs with.");
        }

        if (!knowledge && rawDimensions is not null)
        {
            throw new CliArgumentException($"{DimensionsOption} applies only with {KnowledgeOption}.");
        }

        int? dimensions = null;

        if (rawDimensions is not null)
        {
            // The range is the application's own rule; it is checked with the other settings.
            dimensions = int.TryParse(rawDimensions, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : throw new CliArgumentException($"{DimensionsOption} must be a whole number.");
        }

        return target with { ReadViews = readViews, Knowledge = knowledge, Dimensions = dimensions };
    }

    private static SqlTarget ReadDatabase(IReadOnlyList<string> args)
    {
        var providerName = CliArgs.RequireOption(args, ProviderOption);
        var connectionString = CliArgs.RequireOption(args, ConnectionOption, "TRACON_CONNECTION");

        var provider = providerName.Trim().ToLowerInvariant() switch
        {
            "postgres" or "postgresql" => SqlProvider.PostgreSql,
            "sqlserver" => SqlProvider.SqlServer,
            "sqlite" => SqlProvider.Sqlite,
            _ => throw new CliArgumentException(
                (CliArgs.IsPlainName(providerName)
                    ? $"Unknown provider '{providerName}'."
                    : "Unknown provider; the value is not shown.") +
                " Use one of: postgres, sqlserver, sqlite."),
        };

        var schemaName = ReadValue(args, SchemaOption);
        var tablePrefix = ReadValue(args, TablePrefixOption);

        if (schemaName is not null && provider == SqlProvider.Sqlite)
        {
            throw new CliArgumentException(
                $"{SchemaOption} is not supported by the sqlite provider: SQLite has no schemas. Use {TablePrefixOption}.");
        }

        if (tablePrefix is not null && provider != SqlProvider.Sqlite)
        {
            throw new CliArgumentException(
                $"{TablePrefixOption} is only supported by the sqlite provider. Use {SchemaOption}.");
        }

        return new SqlTarget
        {
            Provider = provider,
            ConnectionString = connectionString,
            SchemaName = schemaName,
            TablePrefix = tablePrefix,
        };
    }

    // An empty value is not "absent": it would mean the default schema.
    private static string? ReadValue(IReadOnlyList<string> args, string name)
    {
        if (!CliArgs.HasFlag(args, name))
        {
            return null;
        }

        var value = CliArgs.GetOption(args, name);

        return string.IsNullOrEmpty(value) ? throw new CliArgumentException($"{name} needs a value.") : value;
    }
}
