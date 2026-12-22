namespace Tracon;

// The seam a shipped provider package implements to hold attachments in its provider's Files API. Internal on
// purpose: the upstream file clients are experimental, so no public signature carries them, and a provider written
// outside this repository keeps sending attachments inline until the seam is opened in Tracon's own types.

/// <summary>A model provider that can keep a copy of a file and be named it in a model call.</summary>
internal interface IProviderFileGateway
{
    /// <summary>Returns the file service a chat call made with this credential reads from.</summary>
    /// <param name="credential">The tenant's credential; <see langword="null"/> for the key set up at start.</param>
    /// <returns>
    /// The service bound to one client, key and address, or <see langword="null"/> when this provider keeps no files.
    /// </returns>
    IProviderFileTarget? OpenFiles(ModelProviderCredential? credential);
}

/// <summary>The file service of one provider client: one key, one address.</summary>
internal interface IProviderFileTarget
{
    /// <summary>Gets the address files are uploaded to and deleted from, without user information or a query.</summary>
    string Endpoint { get; }

    /// <summary>
    /// Gets the media types a chat call of this provider can name by file identifier, each with the largest size in
    /// bytes it takes.
    /// </summary>
    IReadOnlyDictionary<string, long> MediaTypeLimits { get; }

    /// <summary>Uploads a copy.</summary>
    /// <param name="content">The bytes; read once, not buffered.</param>
    /// <param name="mediaType">The media type, one of <see cref="MediaTypeLimits"/>.</param>
    /// <param name="fileName">The attachment's file name.</param>
    /// <param name="lifetime">When the provider should delete the copy on its own.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The provider's identifier and expiry of the copy.</returns>
    Task<ProviderFileUpload> UploadAsync(
        Stream content,
        string mediaType,
        string fileName,
        TimeSpan lifetime,
        CancellationToken cancellationToken);

    /// <summary>Deletes a copy.</summary>
    /// <param name="fileId">The provider's identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the copy was deleted or was not found.</returns>
    /// <remarks>Throws when the copy may still exist for any other reason.</remarks>
    Task<ProviderFileDeletion> DeleteAsync(string fileId, CancellationToken cancellationToken);
}

/// <summary>A copy a provider accepted.</summary>
/// <param name="FileId">The provider's identifier.</param>
/// <param name="ExpiresAt">When the provider deletes it on its own; <see langword="null"/> when it says nothing.</param>
internal sealed record ProviderFileUpload(string FileId, DateTimeOffset? ExpiresAt);

/// <summary>What a delete found.</summary>
internal enum ProviderFileDeletion
{
    /// <summary>The provider deleted the copy.</summary>
    Deleted,

    /// <summary>The provider shows no copy with this identifier to this credential.</summary>
    NotFound,
}

/// <summary>The form an address is recorded and compared in.</summary>
internal static class ProviderFileAddress
{
    /// <summary>Returns the scheme, host, port and path of an address.</summary>
    /// <param name="address">The absolute address.</param>
    /// <returns>The address without user information, query or fragment.</returns>
    /// <remarks>
    /// The address is written to the database, and a gateway can carry a key in the user information or the query: neither
    /// is ever stored.
    /// </remarks>
    public static string Of(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);

        return address.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    }
}

/// <summary>The file name a copy is uploaded under.</summary>
internal static class ProviderFileNames
{
    private const int MaxLength = 255;

    /// <summary>Returns a name both providers accept, ending in the extension of the media type.</summary>
    /// <param name="fileName">The attachment's file name.</param>
    /// <param name="mediaType">The media type of the content.</param>
    /// <returns>The name.</returns>
    /// <remarks>
    /// A provider reads the type of a file input from its extension, and refuses a name with path or control characters.
    /// </remarks>
    public static string For(string fileName, string mediaType)
    {
        ArgumentNullException.ThrowIfNull(mediaType);

        var (extension, alternative) = mediaType.ToUpperInvariant() switch
        {
            "APPLICATION/PDF" => (".pdf", ".pdf"),
            "IMAGE/PNG" => (".png", ".png"),
            "IMAGE/JPEG" => (".jpg", ".jpeg"),
            "IMAGE/WEBP" => (".webp", ".webp"),
            "IMAGE/GIF" => (".gif", ".gif"),
            "TEXT/PLAIN" => (".txt", ".txt"),
            _ => (string.Empty, string.Empty),
        };

        var name = new string((fileName ?? string.Empty)
            .Select(static character => char.IsControl(character) || "<>:\"|?*\\/".Contains(character, StringComparison.Ordinal)
                ? '_'
                : character)
            .ToArray()).Trim();

        if (name.Length == 0)
        {
            name = "attachment";
        }

        if (extension.Length > 0
            && !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(alternative, StringComparison.OrdinalIgnoreCase))
        {
            name += extension;
        }

        // The end is kept: it carries the extension.
        return name.Length <= MaxLength ? name : name[^MaxLength..];
    }
}
