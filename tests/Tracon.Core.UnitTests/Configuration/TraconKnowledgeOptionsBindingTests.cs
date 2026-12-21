using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Core.UnitTests.Configuration;

/// <summary>
/// Every scalar of <c>Tracon:Knowledge</c> really reaches
/// <see cref="TraconKnowledgeOptions"/>.
/// </summary>
/// <remarks>
/// The options said they were read from <c>Tracon:Knowledge</c>, and the
/// section was bound nowhere: a configured dimension, chunk size or result limit
/// was ignored. Found while adding <see cref="TraconKnowledgeOptions.EmbeddingProvider"/>,
/// which a tenant egress policy is judged against and therefore must come from
/// configuration. The same shape as <c>TraconImageOptions.Timeout</c>.
/// </remarks>
public sealed class TraconKnowledgeOptionsBindingTests
{
    private static TraconKnowledgeOptions Bind(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTracon(configuration.GetSection("Tracon"));

        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<TraconKnowledgeOptions>>().Value;
    }

    [Fact]
    public void Every_scalar_of_the_section_is_bound()
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Tracon:Knowledge:Dimensions"] = "3072",
            ["Tracon:Knowledge:ChunkSize"] = "800",
            ["Tracon:Knowledge:ChunkOverlap"] = "50",
            ["Tracon:Knowledge:MaxResults"] = "8",
            ["Tracon:Knowledge:EmbeddingProvider"] = "azure-openai",
            ["Tracon:Knowledge:EmbeddingModel"] = "text-embedding-3-small",
            ["Tracon:Knowledge:SearchMode"] = "Hybrid",
            ["Tracon:Knowledge:ChunkUnit"] = "tokens",
            ["Tracon:Knowledge:SplitOnMarkdownHeadings"] = "true",
        };

        var options = Bind(values);

        options.Dimensions.ShouldBe(3072);
        options.ChunkSize.ShouldBe(800);
        options.ChunkOverlap.ShouldBe(50);
        options.MaxResults.ShouldBe(8);
        string.Equals(options.EmbeddingProvider, "azure-openai", StringComparison.Ordinal).ShouldBeTrue();
        string.Equals(options.EmbeddingModel, "text-embedding-3-small", StringComparison.Ordinal).ShouldBeTrue();
        options.SearchMode.ShouldBe(KnowledgeSearchMode.Hybrid);
        options.ChunkUnit.ShouldBe(KnowledgeChunkUnit.Tokens);
        options.SplitOnMarkdownHeadings.ShouldBeTrue();
        OptionsKeyCoverage.ShouldCoverEveryMember(values, "Tracon:Knowledge", options);
    }

    [Fact]
    public void An_absent_section_leaves_the_shipped_defaults()
    {
        var options = Bind([]);

        options.Dimensions.ShouldBe(1536);
        options.ChunkSize.ShouldBe(1000);
        options.ChunkOverlap.ShouldBe(100);
        options.MaxResults.ShouldBe(5);
        options.EmbeddingProvider.ShouldBeNull();
        options.EmbeddingModel.ShouldBeNull();
        options.SearchMode.ShouldBe(KnowledgeSearchMode.Vector);
        options.ChunkUnit.ShouldBe(KnowledgeChunkUnit.Characters);
        options.SplitOnMarkdownHeadings.ShouldBeFalse();
    }

    [Theory]
    [InlineData("Tracon:Knowledge:SearchMode", "Fuzzy")]
    [InlineData("Tracon:Knowledge:SearchMode", "7")]
    [InlineData("Tracon:Knowledge:ChunkUnit", "Words")]
    [InlineData("Tracon:Knowledge:SplitOnMarkdownHeadings", "yes")]
    public void A_value_that_names_no_member_fails_at_start(string key, string value)
    {
        var exception = Should.Throw<OptionsValidationException>(
            () => Bind(new Dictionary<string, string?>(StringComparer.Ordinal) { [key] = value }));

        exception.Message.ShouldContain(key);
    }

    [Fact]
    public void An_undefined_value_set_in_code_fails_validation()
    {
        var validator = new TraconKnowledgeOptionsValidator();

        validator.Validate(null, new TraconKnowledgeOptions { SearchMode = (KnowledgeSearchMode)7 })
            .FailureMessage.ShouldNotBeNull().ShouldContain(nameof(TraconKnowledgeOptions.SearchMode));
        validator.Validate(null, new TraconKnowledgeOptions { ChunkUnit = (KnowledgeChunkUnit)7 })
            .FailureMessage.ShouldNotBeNull().ShouldContain(nameof(TraconKnowledgeOptions.ChunkUnit));
    }

    [Theory]
    [InlineData("   ")]
    [InlineData(null)]
    public void An_embedding_model_of_blanks_or_over_the_length_limit_fails_at_start(string? blanks)
    {
        var model = blanks ?? new string('m', TraconKnowledgeOptionsValidator.MaxEmbeddingModelLength + 1);

        var result = new TraconKnowledgeOptionsValidator().Validate(null, new TraconKnowledgeOptions { EmbeddingModel = model });

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain(nameof(TraconKnowledgeOptions.EmbeddingModel));
    }

    [Fact]
    public void An_embedding_model_at_the_length_limit_is_accepted()
        => new TraconKnowledgeOptionsValidator()
            .Validate(null, new TraconKnowledgeOptions { EmbeddingModel = new string('m', TraconKnowledgeOptionsValidator.MaxEmbeddingModelLength) })
            .Succeeded.ShouldBeTrue();
}
