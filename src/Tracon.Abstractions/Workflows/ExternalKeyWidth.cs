namespace Tracon;

/// <summary>
/// The width of the narrowest store column that holds an identifier Tracon hands back to Microsoft Agent Framework: the id of
/// a tool approval request, of a workflow request and its port, of a workflow checkpoint and its parent.
/// </summary>
/// <remarks>
/// <para>
/// A model provider, the framework or the code of a workflow chooses these ids, not a client of the API, and the framework
/// finds the waiting call, the waiting request or the checkpoint to resume from by the same id when it comes back. So a store
/// never shortens one: an id that does not fit is refused by name.
/// </para>
/// <para>
/// SQL Server holds them in <c>nvarchar(400)</c>; PostgreSQL and SQLite hold them at any length. It lives in this package
/// because two packages apply the one number: the SQL Server dialect, which refuses a longer id at the store, and the
/// workflow engine, which refuses a longer port name when it builds the graph, on every store, before a request is
/// published. A test reads the width from a migrated SQL Server schema and fails when it is no longer this number.
/// </para>
/// </remarks>
internal static class ExternalKeyWidth
{
    /// <summary>The longest identifier, in UTF-16 code units, every store holds.</summary>
    public const int MaxLength = 400;
}
