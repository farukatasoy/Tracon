using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Validates <see cref="TraconKnowledgeOptions"/> when the application starts.
/// </summary>
/// <remarks>
/// The text splitter and the vector store refuse these values the first time a document is uploaded
/// or searched, long after the host started; the checks here move that failure to the start.
/// </remarks>
internal sealed class TraconKnowledgeOptionsValidator : IValidateOptions<TraconKnowledgeOptions>
{
    /// <summary>The longest embedding model name accepted.</summary>
    internal const int MaxEmbeddingModelLength = 200;

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, TraconKnowledgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string>? failures = null;

        AddWhenBelowOne(options.Dimensions, nameof(TraconKnowledgeOptions.Dimensions), ref failures);
        AddWhenBelowOne(options.ChunkSize, nameof(TraconKnowledgeOptions.ChunkSize), ref failures);
        AddWhenBelowOne(options.MaxResults, nameof(TraconKnowledgeOptions.MaxResults), ref failures);
        AddWhenUndefined(options.SearchMode, nameof(TraconKnowledgeOptions.SearchMode), ref failures);
        AddWhenUndefined(options.ChunkUnit, nameof(TraconKnowledgeOptions.ChunkUnit), ref failures);

        // The name is looked up at the first embedding call, long after start; a name of blanks finds no provider.
        OptionText.AddWhenOnlyWhiteSpace(
            options.EmbeddingProvider, nameof(TraconKnowledgeOptions), nameof(TraconKnowledgeOptions.EmbeddingProvider), ref failures);

        // A model name of blanks finds no price. The length is the one a tool's usage line allows for a model name.
        OptionText.AddWhenOnlyWhiteSpace(
            options.EmbeddingModel, nameof(TraconKnowledgeOptions), nameof(TraconKnowledgeOptions.EmbeddingModel), ref failures);

        if (options.EmbeddingModel is { Length: > MaxEmbeddingModelLength })
        {
            (failures ??= []).Add(
                $"{nameof(TraconKnowledgeOptions)}.{nameof(TraconKnowledgeOptions.EmbeddingModel)} must be at most " +
                $"{MaxEmbeddingModelLength} characters. Actual length: {options.EmbeddingModel.Length}.");
        }

        if (options.ChunkOverlap < 0 || options.ChunkOverlap >= Math.Max(1, options.ChunkSize))
        {
            // With an overlap of the chunk size or more the splitter cannot move forward.
            (failures ??= []).Add(
                $"{nameof(TraconKnowledgeOptions)}.{nameof(TraconKnowledgeOptions.ChunkOverlap)} " +
                $"must be at least 0 and less than {nameof(TraconKnowledgeOptions.ChunkSize)} ({options.ChunkSize}). " +
                $"Actual value: {options.ChunkOverlap}.");
        }

        return failures is null
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    // Configuration text that names no member is refused by the binder; this catches a number cast in code, which
    // would otherwise behave as the first member without a word.
    private static void AddWhenUndefined<TEnum>(TEnum value, string memberName, ref List<string>? failures)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            (failures ??= []).Add(
                $"{nameof(TraconKnowledgeOptions)}.{memberName} must be one of {string.Join(", ", Enum.GetNames<TEnum>())}. " +
                $"Actual value: {value}.");
        }
    }

    private static void AddWhenBelowOne(int value, string memberName, ref List<string>? failures)
    {
        if (value < 1)
        {
            (failures ??= []).Add($"{nameof(TraconKnowledgeOptions)}.{memberName} must be at least 1. Actual value: {value}.");
        }
    }
}
