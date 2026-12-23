using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.PackageOptions.UnitTests;

/// <summary>
/// The knowledge tables of PostgreSQL index their vectors with an index that takes at most 2,000 dimensions. A larger
/// <c>Tracon:Knowledge:Dimensions</c> is refused with the other settings, not by the migration that builds the index.
/// </summary>
public sealed class KnowledgeDimensionLimitTests
{
    [Theory]
    [InlineData(2000, true, true)]
    [InlineData(2001, true, false)]
    [InlineData(3072, true, false)]
    [InlineData(3072, false, true)]
    public void PostgreSql_with_knowledge_on_takes_at_most_2000_dimensions(int dimensions, bool enableKnowledge, bool accepted)
        => Check(
            builder => builder.UsePostgreSql(options =>
            {
                options.ConnectionString = "Host=probe.invalid;Database=probe;Username=probe";
                options.EnableKnowledge = enableKnowledge;
            }),
            dimensions,
            accepted);

    /// <summary>Neither has knowledge tables: their vectors are in a store of the host's own, with limits of its own.</summary>
    [Fact]
    public void SQLite_and_SQL_Server_set_no_limit()
    {
        Check(static builder => builder.UseSqlite("Data Source=probe.db"), 3072, accepted: true);
        Check(static builder => builder.UseSqlServer("Server=probe.invalid;Database=probe"), 3072, accepted: true);
    }

    private static void Check(Action<ITraconBuilder> persistence, int dimensions, bool accepted)
    {
        var services = new ServiceCollection();
        persistence(services.AddTracon());
        services.Configure<TraconKnowledgeOptions>(options => options.Dimensions = dimensions);
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<TraconKnowledgeOptions>>();

        if (accepted)
        {
            options.Value.Dimensions.ShouldBe(dimensions);

            return;
        }

        var failure = Should.Throw<OptionsValidationException>(() => _ = options.Value).Failures.ShouldHaveSingleItem();

        failure.ShouldContain($"{nameof(TraconKnowledgeOptions)}.{nameof(TraconKnowledgeOptions.Dimensions)}", Case.Sensitive);
        failure.ShouldContain("2000", Case.Sensitive);
        failure.ShouldContain(nameof(TraconPostgreSqlOptions.EnableKnowledge), Case.Sensitive);
        failure.ShouldContain($"Actual value: {dimensions}.", Case.Sensitive);
    }
}
