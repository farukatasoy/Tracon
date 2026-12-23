namespace Tracon;

/// <summary>
/// The <c>tracon migrate</c> command that applies what is pending, for a message to an operator. An optional migration set
/// (the read views, the knowledge tables) is applied only when its option is given: without it the command reports
/// <c>0 applied</c> and the application stays as it was.
/// </summary>
internal static class MigrationCommandText
{
    private const string Command = "tracon migrate";

    /// <summary>Builds the command and the names of the optional sets it has to include.</summary>
    /// <param name="pendingMigrations">
    /// The pending migrations as <see cref="SqlPersistenceDiagnosticsSnapshot.PendingMigrations"/> lists them: a migration of
    /// an optional set is <c>set:name</c>.
    /// </param>
    /// <returns>
    /// The command line, without the database's own options, and a sentence part that names the optional sets; the part is
    /// empty when only the core set is pending.
    /// </returns>
    public static (string CommandLine, string OptionalSets) For(IReadOnlyList<string> pendingMigrations)
    {
        ArgumentNullException.ThrowIfNull(pendingMigrations);

        var sets = pendingMigrations
            .Select(static name => (Name: name, Separator: name.IndexOf(':', StringComparison.Ordinal)))
            .Where(static entry => entry.Separator > 0)
            .Select(static entry => entry.Name[..entry.Separator])
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (sets.Length == 0)
        {
            return (Command, string.Empty);
        }

        var options = sets.Select(OptionOf).OfType<string>();

        return (
            string.Join(' ', options.Prepend(Command)),
            $"optional migration set{(sets.Length == 1 ? string.Empty : "s")} " +
            string.Join(", ", sets.Select(static set => $"'{set}'")));
    }

    private static string? OptionOf(string set) => set switch
    {
        "knowledge" => "--knowledge --dimensions <n>",
        "views" => "--read-views",
        _ => null,
    };
}
