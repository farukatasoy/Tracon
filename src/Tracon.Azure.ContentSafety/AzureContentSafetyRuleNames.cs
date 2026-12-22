namespace Tracon;

/// <summary>
/// The rule names the Azure AI Content Safety guard writes into run events, audit entries and
/// <see cref="TraconContentBlockedException.RuleName"/>.
/// </summary>
public static class AzureContentSafetyRuleNames
{
    /// <summary>Prompt Shields detected an attack in a user message.</summary>
    public const string UserPromptAttack = "prompt-shield/user-attack";

    /// <summary>Prompt Shields detected an attack in a tool result, a document or a skill resource.</summary>
    public const string DocumentAttack = "prompt-shield/document-attack";

    /// <summary>A text was rated at or above the hate threshold.</summary>
    public const string TextHate = "text/hate";

    /// <summary>A text was rated at or above the self-harm threshold.</summary>
    public const string TextSelfHarm = "text/self-harm";

    /// <summary>A text was rated at or above the sexual threshold.</summary>
    public const string TextSexual = "text/sexual";

    /// <summary>A text was rated at or above the violence threshold.</summary>
    public const string TextViolence = "text/violence";

    /// <summary>A text is longer than the guard is set to inspect.</summary>
    public const string TextTooLarge = "text/too-large";

    /// <summary>An image was rated at or above the hate threshold.</summary>
    public const string ImageHate = "image/hate";

    /// <summary>An image was rated at or above the self-harm threshold.</summary>
    public const string ImageSelfHarm = "image/self-harm";

    /// <summary>An image was rated at or above the sexual threshold.</summary>
    public const string ImageSexual = "image/sexual";

    /// <summary>An image was rated at or above the violence threshold.</summary>
    public const string ImageViolence = "image/violence";

    /// <summary>
    /// An image the service cannot inspect: larger than 4 MB, not a JPEG, PNG, GIF, BMP, TIFF or WEBP image, or refused
    /// by the service.
    /// </summary>
    public const string ImageNotInspectable = "image/not-inspectable";
}
