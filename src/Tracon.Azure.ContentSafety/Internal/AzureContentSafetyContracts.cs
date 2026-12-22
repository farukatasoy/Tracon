using System.Text.Json.Serialization;

namespace Tracon;

// The bodies of the three operations, api-version 2024-09-01, as the published specification defines them.

/// <summary>The body of <c>text:shieldPrompt</c>; only the input being checked is sent.</summary>
internal sealed record ShieldPromptRequest(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserPrompt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Documents);

/// <summary>The answer of <c>text:shieldPrompt</c>.</summary>
internal sealed record ShieldPromptResponse(
    AttackAnalysis? UserPromptAnalysis,
    IReadOnlyList<AttackAnalysis?>? DocumentsAnalysis);

/// <summary>Whether an attack was detected in one input.</summary>
internal sealed record AttackAnalysis(bool? AttackDetected);

/// <summary>The body of <c>text:analyze</c>.</summary>
internal sealed record AnalyzeTextRequest(string Text, IReadOnlyList<string> Categories, string OutputType);

/// <summary>The body of <c>image:analyze</c>.</summary>
internal sealed record AnalyzeImageRequest(ImagePayload Image, IReadOnlyList<string> Categories, string OutputType);

/// <summary>The image, sent as base64.</summary>
internal sealed record ImagePayload(ReadOnlyMemory<byte> Content);

/// <summary>The answer of <c>text:analyze</c> and <c>image:analyze</c>.</summary>
internal sealed record AnalyzeResponse(IReadOnlyList<CategoryAnalysis?>? CategoriesAnalysis);

/// <summary>The rating of one category.</summary>
internal sealed record CategoryAnalysis(string? Category, int? Severity);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ShieldPromptRequest))]
[JsonSerializable(typeof(ShieldPromptResponse))]
[JsonSerializable(typeof(AnalyzeTextRequest))]
[JsonSerializable(typeof(AnalyzeImageRequest))]
[JsonSerializable(typeof(AnalyzeResponse))]
internal sealed partial class AzureContentSafetyJsonContext : JsonSerializerContext;
