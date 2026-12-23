using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Tracon.Cli.Commands;

/// <summary>Applies pending migrations directly against the database, without starting the application.</summary>
internal static class MigrateCommand
{
    private const string CreatedByAnotherRun =
        "Another run created the column after this one had checked it; what this run applied stays applied.";

    /// <summary>Runs <c>tracon migrate</c>.</summary>
    /// <param name="args">The command arguments.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="beforeApply">
    /// Runs between the check of the vector column and the migrations, for a test that lets another run in between.
    /// </param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeApply = null)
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
                if (!await SqlDatabaseProbe.VerifyDimensionsAsync(services, target, "Nothing was written.", cancellationToken).ConfigureAwait(false))
                {
                    return 2;
                }

                // Also before anything is written, so that a cancellation here finds the schema untouched. Applying
                // adds no ledger row to a set the command does not include.
                await SqlDatabaseProbe.WarnAboutUnnamedSetsAsync(
                    services, target, connectionProven: false, cancellationToken).ConfigureAwait(false);

                if (beforeApply is not null)
                {
                    await beforeApply(cancellationToken).ConfigureAwait(false);
                }

                var applier = services.GetRequiredService<IMigrationApplier>();
                var applied = await applier.ApplyAsync(cancellationToken).ConfigureAwait(false);
                Console.WriteLine($"{applied} applied");

                // Read again: the check above runs outside the migration lock, so another run can have created the column
                // with its own size in between. Not cancellable: the migrations have committed, and "canceled" would say
                // that they had not.
                return await SqlDatabaseProbe.VerifyDimensionsAsync(services, target, CreatedByAnotherRun, CancellationToken.None).ConfigureAwait(false)
                    ? 0
                    : 2;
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
