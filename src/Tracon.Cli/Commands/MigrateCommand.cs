using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Tracon.Cli.Commands;

/// <summary>Applies pending migrations directly against the database, without starting the application.</summary>
internal static class MigrateCommand
{
    public static async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var target = SqlTarget.ParseWithMigrationSets(args);

        // await using var x = ...; puts ConfigureAwait(false) out of reach for
        // the compiler-generated dispose call (MA0004); declaring the variable
        // first and wrapping usage in `await using (x.ConfigureAwait(false))`
        // keeps the concrete type usable..
        var services = SqlProviderSelector.BuildProvider(target);
        await using (services.ConfigureAwait(false))
        {
            try
            {
                // Before anything is written: a refusal here leaves the database as it was.
                if (!await SqlDatabaseProbe.VerifyDimensionsAsync(services, target, cancellationToken).ConfigureAwait(false))
                {
                    return 2;
                }

                // Also before anything is written, so that a cancellation here finds the schema untouched. Applying
                // adds no ledger row to a set the command does not include.
                await SqlDatabaseProbe.WarnAboutUnnamedSetsAsync(services, target, cancellationToken).ConfigureAwait(false);

                var applier = services.GetRequiredService<IMigrationApplier>();
                var applied = await applier.ApplyAsync(cancellationToken).ConfigureAwait(false);
                Console.WriteLine($"{applied} applied");
                return 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Console.Error.WriteLine("Canceled; the schema is left as it was before this run started (each migration commits in its own transaction).");
                return 2;
            }
            catch (DbException ex)
            {
                // ADO.NET provider exceptions (Npgsql/SqlClient/Sqlite) do not embed
                // the connection string, so ex.Message is safe to print.
                Console.Error.WriteLine($"Migration failed: {ex.GetType().Name}: {ex.Message}");
                return 2;
            }
            catch (TraconException ex)
            {
                // A migration the database refuses arrives as this: the migration's name and the database's own
                // reason, never the connection string. The migrations before it stay applied.
                Console.Error.WriteLine($"Migration failed: {ex.Message}");
                return 2;
            }
        }
    }
}
