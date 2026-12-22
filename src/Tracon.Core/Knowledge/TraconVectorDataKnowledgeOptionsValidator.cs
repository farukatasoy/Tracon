using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Validates <see cref="TraconVectorDataKnowledgeOptions"/> when the application starts, so a wrong value stops the host
/// and not the first upload.
/// </summary>
internal sealed class TraconVectorDataKnowledgeOptionsValidator : IValidateOptions<TraconVectorDataKnowledgeOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, TraconVectorDataKnowledgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string>? failures = null;

        if (string.IsNullOrWhiteSpace(options.CollectionName))
        {
            (failures ??= []).Add(
                $"{nameof(TraconVectorDataKnowledgeOptions)}.{nameof(TraconVectorDataKnowledgeOptions.CollectionName)} must not be empty.");
        }

        // A number cast in code would otherwise create the collection with the similarity function without a word.
        if (!Enum.IsDefined(options.Distance))
        {
            (failures ??= []).Add(
                $"{nameof(TraconVectorDataKnowledgeOptions)}.{nameof(TraconVectorDataKnowledgeOptions.Distance)} must be one of " +
                $"{string.Join(", ", Enum.GetNames<VectorDataKnowledgeDistance>())}. Actual value: {options.Distance}.");
        }

        return failures is null
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
