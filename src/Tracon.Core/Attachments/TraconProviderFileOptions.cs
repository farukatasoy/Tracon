namespace Tracon;

/// <summary>
/// Keeps a large attachment in the model provider's Files API: it is uploaded once, and every later model call names
/// the copy instead of carrying the bytes. Read from <c>Tracon:Attachments:ProviderFiles</c>.
/// </summary>
/// <remarks>
/// <para>
/// Two shipped providers keep files: OpenAI (<c>openai</c> takes PDF files, <c>openai-responses</c> PDF files and
/// images) and Anthropic (PDF files, images and plain text). Every other provider, an OpenAI-compatible server and a
/// provider the application wrote keep receiving the bytes.
/// </para>
/// <para>
/// A copy is bound to the tenant, the provider, the credential and the address it was uploaded with. It is deleted
/// when the attachment is deleted, and the provider deletes it on its own after 30 days.
/// </para>
/// <para>
/// With a content guard registered nothing is uploaded and attachments are sent with each call, where the guard
/// inspects them before they leave. No upload is made once the run's budget is spent.
/// </para>
/// <para>
/// Turning the feature off stops new uploads and new references; the copies that exist are still deleted.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// builder.Services.Configure&lt;TraconOptions&gt;(options =&gt;
/// {
///     options.Attachments.ProviderFiles.Enabled = true;
///     options.Attachments.ProviderFiles.Providers.Add("openai-responses");
/// });
/// </code>
/// </example>
public sealed class TraconProviderFileOptions
{
    /// <summary>Gets or sets a value indicating whether attachments are uploaded to the provider. Defaults to off.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets the smallest attachment, in bytes, that is uploaded. A smaller one is sent with the call. Defaults
    /// to 1 MiB.
    /// </summary>
    public long MinimumBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// Gets the names of the providers that may keep files. Empty, the default, means every provider that can.
    /// </summary>
    public ISet<string> Providers { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets how many times deleting a copy is tried before it is left for an operator. Defaults to 10, spread
    /// over about four hours.
    /// </summary>
    public int MaxDeleteAttempts { get; set; } = 10;

    /// <summary>
    /// Gets or sets how often copies of deleted attachments are looked for. A delete through the HTTP API looks at
    /// once. Defaults to five minutes.
    /// </summary>
    public TimeSpan ReapInterval { get; set; } = TimeSpan.FromMinutes(5);
}
