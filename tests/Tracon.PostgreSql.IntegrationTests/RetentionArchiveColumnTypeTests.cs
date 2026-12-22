using Tracon.PostgreSql.IntegrationTests.Infrastructure;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>
/// The archive of every retention target reads only column types the archive writer writes faithfully.
/// </summary>
/// <remarks>
/// The writer turns a row into JSON from the reader's runtime types: a type the driver cannot read at all (a
/// <c>vector</c>) fails the archive run, and one it reads as an array is written as the name of its CLR type. A new
/// column of such a type on a retention target fails here, not on an operator's archive run.
/// </remarks>
public sealed class RetentionArchiveColumnTypeTests(PostgresFixture fixture)
{
    private static readonly HashSet<string> WrittenFaithfully = new(StringComparer.Ordinal)
    {
        "uuid", "text", "character varying", "boolean", "smallint", "integer", "bigint", "numeric", "real",
        "double precision", "timestamp with time zone", "date", "json", "jsonb", "bytea",
    };

    [Fact]
    public async Task Every_column_an_archive_reads_has_a_type_the_writer_keeps()
    {
        await using var context = await PostgresTestContext.CreateAsync(fixture);
        var dialect = context.StoreContext.Dialect;
        var unreadable = new List<string>();
        var checkedTargets = 0;

        foreach (var target in RetentionTargets.All.Where(static target => !RetentionTargets.DeletesNoRows(target)))
        {
            var definition = RetentionTargetRegistry.Resolve(dialect, target);
            var sql = dialect.BuildRetentionArchiveSelectSql(definition.Table, "false", definition.OrderColumn, definition.ArchiveColumns);

            await using var command = context.DataSource.CreateCommand(sql);
            command.Parameters.AddWithValue("batchSize", 1);
            await using var reader = await command.ExecuteReaderAsync();

            for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
            {
                var type = reader.GetDataTypeName(ordinal);
                var bare = type.Contains('(', StringComparison.Ordinal) ? type[..type.IndexOf('(', StringComparison.Ordinal)] : type;

                if (!WrittenFaithfully.Contains(bare))
                {
                    unreadable.Add($"{target}.{reader.GetName(ordinal)}: {type}");
                }
            }

            checkedTargets++;
        }

        checkedTargets.ShouldBeGreaterThan(15);
        unreadable.ShouldBeEmpty();
    }
}
