namespace Tracon;

/// <summary>Tells by its first bytes whether content is an image the service reads.</summary>
internal static class ImageSignature
{
    /// <summary>The largest image file the service takes: 4 MB.</summary>
    internal const int MaxImageBytes = 4 * 1024 * 1024;

    /// <summary>Whether the bytes start as a JPEG, PNG, GIF, BMP, TIFF or WEBP file.</summary>
    public static bool IsReadable(ReadOnlySpan<byte> data)
        => data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])
            || data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
            || data.StartsWith("GIF87a"u8)
            || data.StartsWith("GIF89a"u8)
            || data.StartsWith("BM"u8)
            || data.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0x2A, 0x00])
            || data.StartsWith((ReadOnlySpan<byte>)[0x4D, 0x4D, 0x00, 0x2A])
            || (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8));
}
