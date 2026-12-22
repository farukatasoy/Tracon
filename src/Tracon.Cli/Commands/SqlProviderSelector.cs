using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Cli.Commands;

/// <summary>Wires a <see cref="SqlTarget"/> to the matching <c>Use*</c> extension. Shared by the database commands.</summary>
internal static class SqlProviderSelector
{
    /// <summary>
    /// Builds a minimal service provider with the target's SQL provider registered, ready to resolve
    /// <see cref="IMigrationApplier"/> or <see cref="ISqlPersistenceDiagnostics"/> from (not the concrete
    /// <c>MigrationRunner</c> type - it is compiled once per SQL provider package from shared source, so an
    /// unqualified reference to it is ambiguous the moment more than one provider assembly is loaded, as this
    /// project's does).
    /// </summary>
    /// <param name="target">The database and the settings.</param>
    /// <returns>The service provider. Nothing has connected to the database yet.</returns>
    /// <exception cref="CliArgumentException">The application's own validation refuses one of the settings.</exception>
    public static ServiceProvider BuildProvider(SqlTarget target)
    {
        var services = new ServiceCollection();
        services.AddLogging();

        var builder = services.AddTracon();

        switch (target.Provider)
        {
            case SqlProvider.PostgreSql:
                builder.UsePostgreSql(options =>
                {
                    options.ConnectionString = target.ConnectionString;
                    options.SchemaName = target.SchemaName ?? options.SchemaName;
                    options.EnableKnowledge = target.Knowledge;
                    options.EnableReadViews = target.ReadViews;
                });
                break;
            case SqlProvider.SqlServer:
                builder.UseSqlServer(options =>
                {
                    options.ConnectionString = target.ConnectionString;
                    options.SchemaName = target.SchemaName ?? options.SchemaName;
                    options.EnableReadViews = target.ReadViews;
                });
                break;
            default:
                builder.UseSqlite(options =>
                {
                    options.ConnectionString = target.ConnectionString;
                    options.TablePrefix = target.TablePrefix ?? options.TablePrefix;
                    options.EnableReadViews = target.ReadViews;
                });
                break;
        }

        if (target.Dimensions is { } dimensions)
        {
            services.Configure<TraconKnowledgeOptions>(options => options.Dimensions = dimensions);
        }

        var provider = services.BuildServiceProvider();

        try
        {
            Validate(provider, target);
        }
        catch (OptionsValidationException ex)
        {
            provider.Dispose();

            throw new CliArgumentException(Describe(ex, target));
        }

        return provider;
    }

    /// <summary>
    /// The schema the target's tables are in, or on SQLite the prefix of their names: what the arguments gave, or the
    /// provider's default.
    /// </summary>
    /// <param name="provider">A service provider <see cref="BuildProvider"/> returned for the target.</param>
    /// <param name="target">The database and the settings.</param>
    /// <returns>The schema name or the table prefix.</returns>
    public static string StorageName(IServiceProvider provider, SqlTarget target) => target.Provider switch
    {
        SqlProvider.PostgreSql => provider.GetRequiredService<IOptions<TraconPostgreSqlOptions>>().Value.SchemaName,
        SqlProvider.SqlServer => provider.GetRequiredService<IOptions<TraconSqlServerOptions>>().Value.SchemaName,
        _ => provider.GetRequiredService<IOptions<TraconSqliteOptions>>().Value.TablePrefix,
    };

    // Reading the options runs the validators an application's start runs. Nothing connects.
    private static void Validate(IServiceProvider provider, SqlTarget target)
    {
        _ = StorageName(provider, target);

        if (target.Knowledge)
        {
            _ = provider.GetRequiredService<IOptions<TraconKnowledgeOptions>>().Value;
        }
    }

    private static string Describe(OptionsValidationException exception, SqlTarget target)
    {
        var message = string.Join(' ', exception.Failures);

        // A connection string given where a name belongs (two variables of a script, swapped) is not printed back.
        foreach (var name in (string?[])[target.SchemaName, target.TablePrefix])
        {
            if (name is not null && name.Contains('=', StringComparison.Ordinal))
            {
                message = message.Replace(name, "<not shown>", StringComparison.Ordinal);
            }
        }

        return message;
    }
}
