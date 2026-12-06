using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Validates <see cref="TraconRetentionOptions"/> when the application starts.
/// </summary>
/// <remarks>
/// This validation is handwritten. <c>ValidateDataAnnotations()</c> uses reflection
/// and produces <c>IL2026</c>.
/// </remarks>
internal sealed class TraconRetentionOptionsValidator : IValidateOptions<TraconRetentionOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, TraconRetentionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string>? failures = null;

        if (options.BatchSize < 1)
        {
            (failures ??= []).Add(
                $"{nameof(TraconRetentionOptions)}.{nameof(TraconRetentionOptions.BatchSize)} " +
                $"must be at least 1. Actual value: {options.BatchSize}.");
        }

        // Zero means "no pause"; any other value goes to Task.Delay, which has
        // the same ceiling as a timer.
        if (options.BatchDelay < TimeSpan.Zero || options.BatchDelay.TotalMilliseconds > TimerPeriod.MaxMilliseconds)
        {
            (failures ??= []).Add(
                $"{nameof(TraconRetentionOptions)}.{nameof(TraconRetentionOptions.BatchDelay)} " +
                $"must be between 0 and {TimerPeriod.MaxMilliseconds} milliseconds. Actual value: {options.BatchDelay}.");
        }

        foreach (var target in RetentionTargets.All)
        {
            if (options.ForTarget(target) is { MaxAgeDays: < 1 } invalid)
            {
                (failures ??= []).Add(
                    $"{nameof(TraconRetentionOptions)}.{target}.{nameof(RetentionTargetOptions.MaxAgeDays)} " +
                    $"must be at least 1 when specified. Actual value: {invalid.MaxAgeDays}.");
            }

            // A target that deletes no row has no row to hand to an archive sink.
            if (RetentionTargets.DeletesNoRows(target) && options.ForTarget(target) is { Archive: true })
            {
                (failures ??= []).Add(
                    $"{nameof(TraconRetentionOptions)}.{target}.{nameof(RetentionTargetOptions.Archive)} " +
                    "cannot be true: the target erases copies kept outside the database and deletes no row, so there is nothing to archive.");
            }
        }

        return failures is null
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
