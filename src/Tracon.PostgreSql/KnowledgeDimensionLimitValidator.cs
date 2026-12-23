using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Refuses a <see cref="TraconKnowledgeOptions.Dimensions"/> the knowledge tables of PostgreSQL cannot index, while
/// <see cref="TraconPostgreSqlOptions.EnableKnowledge"/> is on.
/// </summary>
/// <remarks>
/// The migration creates an HNSW index over a <c>vector</c> column, and pgvector takes at most 2,000 dimensions there. A larger
/// value used to fail inside the migration, with the database's words and no setting named. The limit belongs to these tables
/// only: a <c>VectorData</c> store and a store of the host's own have limits of their own.
/// </remarks>
internal sealed class KnowledgeDimensionLimitValidator(IOptions<TraconPostgreSqlOptions> postgres)
    : IValidateOptions<TraconKnowledgeOptions>
{
    /// <summary>The most dimensions the index over the embedding column takes.</summary>
    internal const int MaxDimensions = 2000;

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, TraconKnowledgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.Dimensions <= MaxDimensions || !postgres.Value.EnableKnowledge)
        {
            return ValidateOptionsResult.Success;
        }

        return ValidateOptionsResult.Fail(
            $"{nameof(TraconKnowledgeOptions)}.{nameof(TraconKnowledgeOptions.Dimensions)} must be at most {MaxDimensions} while " +
            $"{nameof(TraconPostgreSqlOptions)}.{nameof(TraconPostgreSqlOptions.EnableKnowledge)} is on: the pgvector index of " +
            $"the knowledge tables takes no larger vector. Actual value: {options.Dimensions}. Ask the embedding model for " +
            "fewer dimensions, or keep the knowledge base in another vector store (UseVectorDataKnowledgeStore) and turn " +
            $"{nameof(TraconPostgreSqlOptions.EnableKnowledge)} off.");
    }
}
