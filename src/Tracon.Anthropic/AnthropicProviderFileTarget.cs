using System.Collections.Frozen;
using System.Globalization;
using System.Net.Http.Headers;
using Anthropic;
using Anthropic.Core;
using Anthropic.Exceptions;
using Anthropic.Models.Files;

namespace Tracon;

// The SDK's Files service and not Microsoft.Extensions.AI's hosted file client (measured 2026-12-22 on Anthropic
// 13.23.0): the adapter cannot set expires_in_seconds, so a copy whose record is lost would stay for ever. The Files API
// left beta on 2026-08-19; the service is the one outside the beta namespace and no beta header is sent.

/// <summary>Keeps copies of attachments in Anthropic's Files API, for one client: one key, one address.</summary>
internal sealed class AnthropicProviderFileTarget : IProviderFileTarget
{
    // The Files API takes 500 MB per file; an image block takes 10 MB.
    private const long MaxDocumentBytes = 500L * 1024 * 1024;
    private const long MaxImageBytes = 10L * 1024 * 1024;

    // What a document or an image block names by file identifier.
    private static readonly FrozenDictionary<string, long> Types = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
    {
        ["application/pdf"] = MaxDocumentBytes,
        ["text/plain"] = MaxDocumentBytes,
        ["image/png"] = MaxImageBytes,
        ["image/jpeg"] = MaxImageBytes,
        ["image/webp"] = MaxImageBytes,
        ["image/gif"] = MaxImageBytes,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly IAnthropicClient _client;

    /// <summary>Creates the file service of a client.</summary>
    /// <param name="client">The Anthropic client the chat calls use.</param>
    public AnthropicProviderFileTarget(IAnthropicClient client)
    {
        ArgumentNullException.ThrowIfNull(client);

        _client = client;
        Endpoint = ProviderFileAddress.Of(new Uri(client.BaseUrl));
    }

    /// <inheritdoc />
    public string Endpoint { get; }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, long> MediaTypeLimits => Types;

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

        var parameters = new FileUploadParams
        {
            File = new BinaryContent
            {
                Stream = content,
                FileName = ProviderFileNames.For(fileName, mediaType),
                ContentType = new MediaTypeHeaderValue(mediaType),
            },

            // Without it a copy stays until somebody deletes it, also one Tracon lost the record of.
            ExpiresInSeconds = (long)lifetime.TotalSeconds,
        };

        try
        {
            var file = await _client.Files.Upload(parameters, cancellationToken).ConfigureAwait(false);

            return new ProviderFileUpload(file.ID, file.ExpiresAt);
        }
        catch (AnthropicApiException exception)
        {
            throw Failure("upload", exception);
        }
    }

    /// <inheritdoc />
    public async Task<ProviderFileDeletion> DeleteAsync(string fileId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        try
        {
            await _client.Files.Delete(fileId, cancellationToken: cancellationToken).ConfigureAwait(false);

            return ProviderFileDeletion.Deleted;
        }
        catch (AnthropicNotFoundException)
        {
            return ProviderFileDeletion.NotFound;
        }
        catch (AnthropicApiException exception)
        {
            throw Failure("delete", exception);
        }
    }

    // The status and nothing else: the service's message can quote the key it refused.
    private static TraconException Failure(string operation, AnthropicApiException exception)
        => new(string.Create(
            CultureInfo.InvariantCulture,
            $"The Anthropic file {operation} failed with HTTP {(int)exception.StatusCode}."));
}
