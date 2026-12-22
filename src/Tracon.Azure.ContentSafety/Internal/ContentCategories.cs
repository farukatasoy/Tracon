using System.Globalization;

namespace Tracon;

/// <summary>The four harm categories and how a rating becomes a decision.</summary>
internal static class ContentCategories
{
    /// <summary>The severities 0, 2, 4 and 6, for text and images alike.</summary>
    internal const string OutputType = "FourSeverityLevels";

    private const string Hate = "Hate";
    private const string SelfHarm = "SelfHarm";
    private const string Sexual = "Sexual";
    private const string Violence = "Violence";

    /// <summary>Every category is asked for, so an answer that misses one is a partial answer.</summary>
    internal static IReadOnlyList<string> All { get; } = [Hate, SelfHarm, Sexual, Violence];

    /// <summary>
    /// Turns the ratings of one text or image into a decision: the highest rating at or above its threshold blocks.
    /// </summary>
    /// <param name="response">The service's answer.</param>
    /// <param name="options">The thresholds.</param>
    /// <param name="image">Whether the rated content is an image.</param>
    /// <returns>The decision.</returns>
    /// <exception cref="TraconException">
    /// The answer misses a category or a rating, or names a category that was not asked for: it cannot be judged.
    /// </exception>
    internal static ContentGuardResult Judge(AnalyzeResponse response, AzureContentSafetyOptions options, bool image)
    {
        var operation = image ? AzureContentSafetyClient.AnalyzeImageOperation : AzureContentSafetyClient.AnalyzeTextOperation;
        Span<int> ratings = stackalloc int[All.Count];
        ratings.Fill(-1);

        foreach (var analysis in response.CategoriesAnalysis ?? [])
        {
            var index = IndexOf(analysis?.Category);

            if (index < 0)
            {
                throw AzureContentSafetyClient.Failure(operation, "a category that was not asked for");
            }

            if (analysis!.Severity is not { } severity || severity is < 0 or > 7)
            {
                throw AzureContentSafetyClient.Failure(operation, "a category without a severity from 0 to 7");
            }

            ratings[index] = Math.Max(ratings[index], severity);
        }

        var worst = -1;

        for (var index = 0; index < All.Count; index++)
        {
            if (ratings[index] < 0)
            {
                throw AzureContentSafetyClient.Failure(operation, "no rating for one of the four categories");
            }

            if (ratings[index] >= Threshold(options, index) && (worst < 0 || ratings[index] > ratings[worst]))
            {
                worst = index;
            }
        }

        if (worst < 0)
        {
            return ContentGuardResult.Allow;
        }

        return ContentGuardResult.Block(
            RuleName(worst, image),
            string.Create(
                CultureInfo.InvariantCulture,
                $"Azure AI Content Safety rated the {(image ? "image" : "text")} {Label(worst)} severity {ratings[worst]} " +
                $"(threshold {Threshold(options, worst)})."));
    }

    internal static int Threshold(AzureContentSafetyOptions options, int category) => category switch
    {
        0 => options.HateThreshold ?? options.SeverityThreshold,
        1 => options.SelfHarmThreshold ?? options.SeverityThreshold,
        2 => options.SexualThreshold ?? options.SeverityThreshold,
        _ => options.ViolenceThreshold ?? options.SeverityThreshold,
    };

    private static int IndexOf(string? category)
    {
        for (var index = 0; index < All.Count; index++)
        {
            if (string.Equals(All[index], category, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private static string RuleName(int category, bool image) => category switch
    {
        0 => image ? AzureContentSafetyRuleNames.ImageHate : AzureContentSafetyRuleNames.TextHate,
        1 => image ? AzureContentSafetyRuleNames.ImageSelfHarm : AzureContentSafetyRuleNames.TextSelfHarm,
        2 => image ? AzureContentSafetyRuleNames.ImageSexual : AzureContentSafetyRuleNames.TextSexual,
        _ => image ? AzureContentSafetyRuleNames.ImageViolence : AzureContentSafetyRuleNames.TextViolence,
    };

    private static string Label(int category) => category switch
    {
        0 => "hate",
        1 => "self-harm",
        2 => "sexual",
        _ => "violence",
    };
}
