using System.Globalization;

namespace Tracon;

/// <summary>Prompt Shields and the four-category text moderation, as one <see cref="IContentGuard"/>.</summary>
/// <remarks>
/// <para>
/// Prompt Shields reads what an attacker can write: the user prompt as a user prompt, and tool results, documents and
/// skill resources as documents. An earlier model turn on its way back to the model is read as a document too: a caller
/// can write the history it sends. The model's answer is not an attack on the model, so it is only moderated.
/// </para>
/// <para>
/// The two checks of a text run together; a block from either wins over a failure of the other, and a failure with no
/// block fails the inspection.
/// </para>
/// </remarks>
internal sealed class AzureContentSafetyTextGuard(
    AzureContentSafetyOptions options,
    AzureContentSafetyClient client,
    VerdictCache cache,
    AzureContentSafetyMetrics metrics) : IContentGuard
{
    internal const string GuardName = "azure-content-safety";

    // Segments of one text inspected at once: a long tool result must not open a hundred requests together.
    private const int SegmentsAtOnce = 4;

    public string Name => GuardName;

    public async ValueTask<ContentGuardResult> InspectAsync(
        ContentGuardContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var shield = options.PromptShields ? ShieldFor(context) : Shield.None;

        if ((shield == Shield.None && !options.TextModeration) || context.Text.Length == 0)
        {
            return ContentGuardResult.Allow;
        }

        if (TextSegmenter.Split(context.Text, options.MaxSegmentsPerText) is not { } segments)
        {
            return ContentGuardResult.Block(
                AzureContentSafetyRuleNames.TextTooLarge,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The text needs more than {options.MaxSegmentsPerText} segments of {TextSegmenter.MaxSegmentLength} characters to be inspected."));
        }

        var checks = new List<Task<ContentGuardResult>>(2);

        if (shield != Shield.None)
        {
            checks.Add(ShieldAsync(context, segments, shield == Shield.Document, cancellationToken));
        }

        if (options.TextModeration)
        {
            checks.Add(ModerateAsync(context, segments, cancellationToken));
        }

        return await Strictest(checks, cancellationToken).ConfigureAwait(false);
    }

    private static Shield ShieldFor(ContentGuardContext context)
    {
        if (context.Direction != ContentGuardDirection.Input)
        {
            return Shield.None;
        }

        return context.Source switch
        {
            ContentGuardSource.ToolResult or ContentGuardSource.Document or ContentGuardSource.SkillResource
                or ContentGuardSource.ModelOutput => Shield.Document,

            // A user message, and anything unclassified, is read as a user prompt.
            _ => Shield.UserPrompt,
        };
    }

    private Task<ContentGuardResult> ShieldAsync(
        ContentGuardContext context,
        IReadOnlyList<string> segments,
        bool isDocument,
        CancellationToken cancellationToken)
        => CheckAsync(
            context,
            segments,
            isDocument ? "prompt-shield/document" : "prompt-shield/user",
            AzureContentSafetyClient.ShieldPromptOperation,
            async segment => await client.DetectAttackAsync(segment, isDocument, cancellationToken).ConfigureAwait(false)
                ? ContentGuardResult.Block(
                    isDocument ? AzureContentSafetyRuleNames.DocumentAttack : AzureContentSafetyRuleNames.UserPromptAttack,
                    isDocument
                        ? "Azure AI Content Safety Prompt Shields detected a document attack."
                        : "Azure AI Content Safety Prompt Shields detected a user prompt attack.")
                : ContentGuardResult.Allow,
            cancellationToken);

    private Task<ContentGuardResult> ModerateAsync(
        ContentGuardContext context,
        IReadOnlyList<string> segments,
        CancellationToken cancellationToken)
        => CheckAsync(
            context,
            segments,
            "text",
            AzureContentSafetyClient.AnalyzeTextOperation,
            async segment => ContentCategories.Judge(
                await client.AnalyzeTextAsync(segment, cancellationToken).ConfigureAwait(false), options, image: false),
            cancellationToken);

    private async Task<ContentGuardResult> CheckAsync(
        ContentGuardContext context,
        IReadOnlyList<string> segments,
        string check,
        string operation,
        Func<string, Task<ContentGuardResult>> inspect,
        CancellationToken cancellationToken)
    {
        var key = VerdictCache.KeyFor(context.TenantId, check, Fingerprint(), context.Text);

        if (cache.Allowed(key))
        {
            metrics.RecordCacheHit(operation);

            return ContentGuardResult.Allow;
        }

        foreach (var batch in segments.Chunk(SegmentsAtOnce))
        {
            var verdict = await Strictest([.. batch.Select(inspect)], cancellationToken).ConfigureAwait(false);

            if (verdict.Action == ContentGuardAction.Block)
            {
                return verdict;
            }
        }

        cache.Allow(key);

        return ContentGuardResult.Allow;
    }

    private string Fingerprint() => AzureContentSafetyFingerprint.Of(options);

    /// <summary>A block from any check wins; otherwise a failed check fails the whole inspection.</summary>
    private static async Task<ContentGuardResult> Strictest(
        IReadOnlyList<Task<ContentGuardResult>> checks,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.WhenAll(checks).ConfigureAwait(false);
        }
        catch (Exception) when (checks.Any(IsBlock))
        {
            // The content is stopped either way; the block names why.
        }

        cancellationToken.ThrowIfCancellationRequested();

        return checks.FirstOrDefault(IsBlock) is { } blocked
            ? await blocked.ConfigureAwait(false)
            : ContentGuardResult.Allow;
    }

    private static bool IsBlock(Task<ContentGuardResult> check)
        => check.IsCompletedSuccessfully && check.Result.Action == ContentGuardAction.Block;

    private enum Shield
    {
        None,
        UserPrompt,
        Document,
    }
}
