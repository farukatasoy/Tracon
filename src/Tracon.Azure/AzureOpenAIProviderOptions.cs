using Azure.Core;

namespace Tracon;

/// <summary>Tracon's Azure OpenAI provider options.</summary>
/// <remarks>
/// <para>
/// This type is deliberately a <c>class</c>, not a <c>record</c>: the
/// <c>ToString</c> a <c>record</c> generates writes every property, and a
/// single log line would expose the API key.
/// </para>
/// <para>
/// Validation is done by hand inside <see cref="AzureOpenAIProviderOptionsValidator"/>;
/// <c>DataAnnotations</c> relies on reflection and breaks AOT compatibility.
/// </para>
/// </remarks>
public sealed class AzureOpenAIProviderOptions
{
    /// <summary>The full path of the configuration section options are read from.</summary>
    public const string SectionName = "Tracon:Providers:AzureOpenAI";

    /// <summary>
    /// The Azure OpenAI resource's address. Example:
    /// <c>https://my-resource.openai.azure.com/</c>.
    /// </summary>
    /// <remarks>
    /// Required; Azure has no single global address, each resource has its own.
    /// The address is not a secret, but it exposes an organization's topology;
    /// it is <strong>not shown</strong> in error messages or health-check detail.
    /// </remarks>
    public Uri? Endpoint { get; set; }

    /// <summary>
    /// The name of the configuration key the resource's address is read from on every call, or <see langword="null"/>
    /// to use <see cref="Endpoint"/> for the life of the host.
    /// </summary>
    /// <remarks>
    /// Read together with <see cref="ApiKeyConfigurationName"/>, so a call never sends the old key to the new address. A
    /// value that is not an absolute address leaves the last valid one in use. The address you set up this way is your own
    /// decision and is not checked by the outbound address guard, the same as <see cref="Endpoint"/>. It works with a
    /// <see cref="CredentialFactory"/> too: the client is built again for the new address and the factory is called for it.
    /// </remarks>
    public string? EndpointConfigurationName { get; set; }

    /// <summary>
    /// The name of the configuration key the API key is read from on every call, or <see langword="null"/> to use
    /// <see cref="ApiKey"/> for the life of the host.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With a name, a key that changes in the configuration source (a file or a secret store that reloads) is used by the
    /// next call; the host does not restart. The value is read from <c>IConfiguration</c> and never stored or shown. A
    /// value that is missing, blank or unusable leaves the last valid key in use and writes one warning that names this
    /// configuration key. <see cref="ApiKey"/> is the key the host starts with when the name has no value yet. An
    /// environment variable does not reload.
    /// </para>
    /// <para>
    /// A <see cref="CredentialFactory"/> wins over a key, so a host that gives both a factory and this name is refused at
    /// start instead of ignoring the name.
    /// </para>
    /// </remarks>
    public string? ApiKeyConfigurationName { get; set; }

    /// <summary>The Azure OpenAI resource's API key.</summary>
    /// <remarks>
    /// <para>
    /// <strong>This value is a secret and is not written to a file.</strong> Use
    /// <c>dotnet user-secrets</c>, an environment variable, or a secret manager.
    /// </para>
    /// <para>
    /// When <see cref="CredentialFactory"/> is given, this field is
    /// <strong>not used</strong>. At least one of the two must be filled in.
    /// </para>
    /// <para>
    /// White space at both ends is removed before the key is sent. A key that still holds a
    /// control character, or another character an HTTP header cannot carry, stops the host at start.
    /// </para>
    /// </remarks>
    public string? ApiKey { get; set; }

    /// <summary>
    /// The factory that produces a Microsoft Entra credential. When given, this
    /// is used instead of the API key.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>The factory deliberately comes from the consumer.</strong> The
    /// <c>DefaultAzureCredential</c> type needed for a managed credential lives
    /// in the <c>Azure.Identity</c> package; that package is not small and pulls
    /// in the <c>Microsoft.Identity.Client</c> chain too. <c>Tracon.Azure</c>
    /// does not take it as a dependency; it only binds to the <c>Azure.Core</c>
    /// abstraction and leaves the credential choice to the consumer.
    /// </para>
    /// <example>
    /// <code>
    /// // In the consumer's project: &lt;PackageReference Include="Azure.Identity" /&gt;
    /// var options = new AzureOpenAIProviderOptions
    /// {
    ///     CredentialFactory = static () =&gt; new DefaultAzureCredential(),
    /// };
    /// </code>
    /// </example>
    /// <para>
    /// The factory is called <strong>once</strong> while the client is built.
    /// The returned <see cref="TokenCredential"/> manages token renewal itself.
    /// </para>
    /// </remarks>
    public Func<TokenCredential>? CredentialFactory { get; set; }

    /// <summary>
    /// The <strong>deployment</strong> name used when <see cref="ModelBinding.Model"/>
    /// is left empty.
    /// </summary>
    /// <remarks>
    /// What Azure calls is not a model name, it is a <strong>deployment
    /// name</strong>. The same model can be deployed under different names, and
    /// the person who sets up the resource chooses the deployment name. A
    /// binding's <see cref="ModelBinding.Model"/> is therefore a deployment name
    /// too, and the model catalog lists deployments, not models.
    /// </remarks>
    public string? DefaultDeployment { get; set; }

    /// <summary>
    /// The token scope (audience) requested with the Entra credential.
    /// The Azure public cloud is used when <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Affects only the <see cref="CredentialFactory"/> path; it is not used on
    /// the API key path. Sovereign clouds (Azure Government, Azure China)
    /// require a different scope.
    /// </para>
    /// <para>
    /// Public cloud value: <c>https://cognitiveservices.azure.com/.default</c>.
    /// Azure Government: <c>https://cognitiveservices.azure.us/.default</c>.
    /// </para>
    /// </remarks>
    public string? Audience { get; set; }

    /// <summary>The upper time limit for a single request. The library default is used when <see langword="null"/>.</summary>
    /// <remarks>Must be from one millisecond to about 24.8 days (<see cref="int.MaxValue"/> milliseconds) when set; any other value fails at startup.</remarks>
    public TimeSpan? Timeout { get; set; }

    /// <summary>
    /// Gets or sets how many times the client sends a call again after a failure it considers worth repeating.
    /// When <see langword="null"/>, three.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The client repeats the call itself, before Tracon sees a failure: with the default, a single call that the resource
    /// answers with <c>429</c>, <c>500</c> or <c>503</c> reaches it four times (measured), and a <c>400</c> or
    /// <c>401</c> once. The wait between two tries follows the <c>Retry-After</c> header when there is one, up to a
    /// minute. Tracon's own circuit breaker and fallback models see only the failure of the last try.
    /// </para>
    /// <para>
    /// Image generation shares this client, so an image call, which is billed, is sent again by the same count. A ceiling for
    /// image calls alone (<see cref="TraconImageProviderOptions.MaxRetries"/>,
    /// <c>Tracon:Images:Providers:azure-openai:MaxRetries</c>) lowers it for them and leaves chat as it is; a ceiling above
    /// this count changes nothing.
    /// </para>
    /// <para>
    /// Lower it (<c>0</c> sends the call once) when something above Tracon already retries, a job queue for example: the
    /// two multiply. Must be from <c>0</c> to <c>10</c> when set; any other value fails at startup. It applies to the
    /// credential the host started with and to a tenant's own key alike.
    /// </para>
    /// </remarks>
    public int? MaxRetries { get; set; }

    /// <summary>
    /// The model catalog shown to the UI. Each entry's <c>Name</c> field is the
    /// <strong>deployment name</strong>.
    /// </summary>
    /// <remarks>
    /// Tracon carries no built-in model list; the catalog comes entirely
    /// from here. This list is <em>not a validation list</em>: a deployment name
    /// absent from it can still be used.
    /// </remarks>
    public IList<ModelDescriptor> Models { get; } = [];

    /// <summary>
    /// Gets or sets whether a definition with a response schema runs in strict mode when it does not say: the default of
    /// the <c>azure-openai.strictJsonSchema</c> setting for every definition this registration runs.
    /// </summary>
    /// <remarks>
    /// A definition that sets <c>azure-openai.strictJsonSchema</c> keeps its own value, <see langword="false"/> included.
    /// The default is <see langword="false"/>. The validator describes the schema with the same value.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddTracon().UseAzureOpenAI(options =&gt; options.StrictJsonSchema = true);
    /// </code>
    /// </example>
    public bool StrictJsonSchema { get; set; }
}
