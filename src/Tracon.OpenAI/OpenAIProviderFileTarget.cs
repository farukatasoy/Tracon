using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Frozen;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Tracon;

// Why the protocol level and not Microsoft.Extensions.AI's hosted file client (measured 2026-12-22 on
// Microsoft.Extensions.AI.OpenAI 11.1.0): its upload cannot set expires_after, so a copy whose record is lost would stay
// for ever; and its delete returns false both for a missing file and for a reply that says "deleted": false. The pipeline
// is the one the chat client uses: the same key, address, organization header, retries and transport (and so the same
// outbound guard on a tenant's address).

/// <summary>Keeps copies of attachments in OpenAI's Files API, for one client: one key, one address.</summary>
internal sealed class OpenAIProviderFileTarget : IProviderFileTarget
{
    // "Each file must be under 50 MB" for file inputs, per the file input guide.
    private const long MaxBytes = 50L * 1024 * 1024;

    // Chat Completions takes a file part for PDF files only.
    private static readonly FrozenDictionary<string, long> ChatCompletionsTypes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
    {
        ["application/pdf"] = MaxBytes,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // The Responses API reads a PDF as an input file and an image as an input image.
    private static readonly FrozenDictionary<string, long> ResponsesTypes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
    {
        ["application/pdf"] = MaxBytes,
        ["image/png"] = MaxBytes,
        ["image/jpeg"] = MaxBytes,
        ["image/webp"] = MaxBytes,
        ["image/gif"] = MaxBytes,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly OpenAIPipelineTarget _target;

    /// <summary>Creates the file service of a client.</summary>
    /// <param name="target">The client's pipeline and address.</param>
    /// <param name="surface">The API surface the chat call uses; it decides which media types can be named.</param>
    public OpenAIProviderFileTarget(OpenAIPipelineTarget target, OpenAIApiSurface surface)
    {
        _target = target;
        Endpoint = ProviderFileAddress.Of(target.Endpoint);
        MediaTypeLimits = surface is OpenAIApiSurface.Responses ? ResponsesTypes : ChatCompletionsTypes;
    }

    /// <inheritdoc />
    public string Endpoint { get; }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, long> MediaTypeLimits { get; }

    /// <inheritdoc />
    public async Task<ProviderFileUpload> UploadAsync(
        Stream content,
        string mediaType,
        string fileName,
        TimeSpan lifetime,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);

        using var form = new MultipartFormDataContent();

        var file = new StreamContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        form.Add(file, "file", ProviderFileNames.For(fileName, mediaType));
        form.Add(new StringContent(mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? "vision" : "user_data"), "purpose");

        // Without it a copy stays until somebody deletes it, also one Tracon lost the record of.
        form.Add(new StringContent("created_at"), "expires_after[anchor]");
        form.Add(new StringContent(((long)lifetime.TotalSeconds).ToString(CultureInfo.InvariantCulture)), "expires_after[seconds]");

        using var body = new MultipartBinaryContent(form);
        using var message = await SendAsync("POST", "files", body, form.Headers.ContentType!.ToString(), cancellationToken)
            .ConfigureAwait(false);
        var response = message.Response!;

        if (response.IsError)
        {
            throw Failure("upload", response.Status);
        }

        using var document = JsonDocument.Parse(response.Content);
        var root = document.RootElement;
        var id = root.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String
            ? idValue.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(id))
        {
            throw new TraconException("The OpenAI file upload returned no file identifier.");
        }

        var expiresAt = root.TryGetProperty("expires_at", out var expiry) && expiry.ValueKind == JsonValueKind.Number
            ? DateTimeOffset.FromUnixTimeSeconds(expiry.GetInt64())
            : (DateTimeOffset?)null;

        return new ProviderFileUpload(id, expiresAt);
    }

    /// <inheritdoc />
    public async Task<ProviderFileDeletion> DeleteAsync(string fileId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        using var message = await SendAsync("DELETE", $"files/{Uri.EscapeDataString(fileId)}", content: null, contentType: null, cancellationToken)
            .ConfigureAwait(false);
        var response = message.Response!;

        if (response.Status == 404)
        {
            return ProviderFileDeletion.NotFound;
        }

        if (response.IsError)
        {
            throw Failure("delete", response.Status);
        }

        using var document = JsonDocument.Parse(response.Content);

        return document.RootElement.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True
            ? ProviderFileDeletion.Deleted
            : throw new TraconException("The OpenAI file delete did not confirm the deletion.");
    }

    // The status and nothing else: the service's message can quote the key it refused.
    private static TraconException Failure(string operation, int status)
        => new(string.Create(CultureInfo.InvariantCulture, $"The OpenAI file {operation} failed with HTTP {status}."));

    private async Task<PipelineMessage> SendAsync(
        string method,
        string path,
        BinaryContent? content,
        string? contentType,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var message = _target.Pipeline.CreateMessage();

        try
        {
            message.Apply(new RequestOptions { CancellationToken = cancellationToken });

            var request = message.Request;
            request.Method = method;
            request.Uri = new Uri(_target.Endpoint, path);

            if (content is not null)
            {
                request.Headers.Set("Content-Type", contentType!);
                request.Content = content;
            }

            try
            {
                await _target.Pipeline.SendAsync(message, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (cancellationToken.IsCancellationRequested && exception is not OperationCanceledException)
            {
                // A call cancelled while the transport reads the request surfaces as the transport's own exception.
                throw new OperationCanceledException(cancellationToken);
            }

            return message.Response is null
                ? throw new TraconException("The OpenAI client returned no response.")
                : message;
        }
        catch
        {
            message.Dispose();
            throw;
        }
    }

    /// <summary>A multipart body written as the pipeline sends it, without a copy in memory.</summary>
    private sealed class MultipartBinaryContent(MultipartFormDataContent form) : BinaryContent
    {
        public override bool TryComputeLength(out long length)
        {
            var known = form.Headers.ContentLength;
            length = known ?? -1;
            return known is not null;
        }

        public override void WriteTo(Stream stream, CancellationToken cancellationToken = default)
            => form.CopyTo(stream, context: null, cancellationToken);

        public override Task WriteToAsync(Stream stream, CancellationToken cancellationToken = default)
            => form.CopyToAsync(stream, context: null, cancellationToken);

        public override void Dispose()
        {
            // The caller owns the form.
        }
    }
}
