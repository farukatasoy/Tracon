using Azure.Core;

namespace Tracon;

/// <summary>Settings of the Azure AI Content Safety guard.</summary>
/// <remarks>
/// <para>
/// Read from the <c>Tracon:ContentGuard:AzureContentSafety</c> section when the host starts;
/// <see cref="AzureContentSafetyBuilderExtensions.AddAzureContentSafetyGuard"/> then applies its argument, so a value set
/// in code wins. An invalid value stops the host at start.
/// </para>
/// <para>
/// This type is deliberately a <c>class</c>, not a <c>record</c>: the <c>ToString</c> a <c>record</c> generates writes
/// every property, and a single log line would expose the API key.
/// </para>
/// </remarks>
public sealed class AzureContentSafetyOptions
{
    /// <summary>The configuration section name.</summary>
    public const string SectionName = "Tracon:ContentGuard:AzureContentSafety";

    /// <summary>The address of the Content Safety resource, such as <c>https://my-resource.cognitiveservices.azure.com/</c>.</summary>
    /// <remarks>
    /// Required. It is the installation's own choice, so no outbound address guard is applied to it. Every text and image
    /// the guard inspects is sent there, so the resource's region decides where that content is processed.
    /// </remarks>
    public Uri? Endpoint { get; set; }

    /// <summary>The API key of the resource.</summary>
    /// <remarks>
    /// <strong>This value is a secret.</strong> Keep it in <c>dotnet user-secrets</c>, an environment variable or a secret
    /// manager. Not used when <see cref="CredentialFactory"/> is set. White space at both ends is removed.
    /// </remarks>
    public string? ApiKey { get; set; }

    /// <summary>The name of a configuration key that holds the API key, read before every request.</summary>
    /// <remarks>
    /// With a name, a key that changes in a reloading configuration source is used by the next request.
    /// <see cref="ApiKey"/> is used while the name has no value.
    /// </remarks>
    public string? ApiKeyConfigurationName { get; set; }

    /// <summary>The Microsoft Entra scope the credential's token is requested for.</summary>
    /// <remarks>
    /// <see langword="null"/> or empty asks for the public cloud's <c>https://cognitiveservices.azure.com/.default</c>. A
    /// resource in a sovereign cloud needs its cloud's scope: <c>https://cognitiveservices.azure.us/.default</c> in Azure
    /// Government, <c>https://cognitiveservices.azure.cn/.default</c> in Azure operated by 21Vianet. Used only with
    /// <see cref="CredentialFactory"/>; an API key needs none.
    /// </remarks>
    public string? Audience { get; set; }

    /// <summary>Produces the Microsoft Entra credential used instead of an API key.</summary>
    /// <remarks>
    /// <para>
    /// The token is requested for <see cref="Audience"/>. It requires an <c>https</c> <see cref="Endpoint"/>. The factory is
    /// called once; the credential's tokens are reused until shortly before they expire.
    /// </para>
    /// <para>
    /// A managed credential such as <c>DefaultAzureCredential</c> lives in <c>Azure.Identity</c>, which this package does
    /// not reference: add it to your own project.
    /// </para>
    /// </remarks>
    public Func<TokenCredential>? CredentialFactory { get; set; }

    /// <summary>
    /// Checks the request for prompt attacks with Prompt Shields: a caller's messages as a user prompt; tool results,
    /// documents, text files, retrieved context and earlier model turns as documents. Default <see langword="true"/>.
    /// </summary>
    public bool PromptShields { get; set; } = true;

    /// <summary>Rates every inspected text for hate, self-harm, sexual and violent content. Default <see langword="true"/>.</summary>
    public bool TextModeration { get; set; } = true;

    /// <summary>
    /// Rates every image whose bytes a model call carries for hate, self-harm, sexual and violent content; the service
    /// reads the first frame of an animated image. Default <see langword="true"/>.
    /// </summary>
    public bool ImageModeration { get; set; } = true;

    /// <summary>The severity at which content is blocked, from 1 to 6. Default 4.</summary>
    /// <remarks>
    /// The service rates each category 0, 2, 4 or 6. A rating at or above the threshold blocks the content.
    /// </remarks>
    public int SeverityThreshold { get; set; } = 4;

    /// <summary>The threshold of the hate category, from 1 to 6; <see cref="SeverityThreshold"/> when <see langword="null"/>.</summary>
    public int? HateThreshold { get; set; }

    /// <summary>The threshold of the self-harm category, from 1 to 6; <see cref="SeverityThreshold"/> when <see langword="null"/>.</summary>
    public int? SelfHarmThreshold { get; set; }

    /// <summary>The threshold of the sexual category, from 1 to 6; <see cref="SeverityThreshold"/> when <see langword="null"/>.</summary>
    public int? SexualThreshold { get; set; }

    /// <summary>The threshold of the violence category, from 1 to 6; <see cref="SeverityThreshold"/> when <see langword="null"/>.</summary>
    public int? ViolenceThreshold { get; set; }

    /// <summary>The time limit of one request to the service. Default 10 seconds.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How many times a request that was throttled, timed out or failed on the server is sent again, from 0 to 10. Default 2.</summary>
    /// <remarks>
    /// A <c>Retry-After</c> of up to 60 seconds is honored; without one the wait doubles from 500 milliseconds. When the
    /// last try fails, the guard fails and so does the run: content that could not be inspected is not sent.
    /// </remarks>
    public int MaxRetries { get; set; } = 2;

    /// <summary>The most segments one text is split into, from 1 to 10000. Default 128.</summary>
    /// <remarks>
    /// The service takes at most 10,000 characters in a request. A longer text is split into overlapping segments, each
    /// inspected by its own requests; a text that needs more segments than this is blocked with
    /// <see cref="AzureContentSafetyRuleNames.TextTooLarge"/>. The default takes a tool result of Tracon's default output
    /// budget, one mebibyte.
    /// </remarks>
    public int MaxSegmentsPerText { get; set; } = 128;

    /// <summary>How many allowed verdicts are remembered, per process. Default 10,000; 0 turns the cache off.</summary>
    /// <remarks>
    /// Only an allowed verdict is remembered, under a SHA-256 of the tenant, the check, the settings and the content; the
    /// content itself is not kept. The cache is what keeps a long conversation from being inspected again on every model
    /// call.
    /// </remarks>
    public int VerdictCacheSize { get; set; } = 10_000;

    /// <summary>How long an allowed verdict is remembered. Default 10 minutes.</summary>
    public TimeSpan VerdictCacheDuration { get; set; } = TimeSpan.FromMinutes(10);
}
