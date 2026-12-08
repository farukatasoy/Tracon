using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tracon;

/// <summary>Produces and verifies the HMAC-SHA256 signature of webhook requests.</summary>
/// <remarks>
/// <para>
/// The signature is computed from the string: <c>{timestamp}.{body}</c>. The
/// timestamp is <strong>included</strong> in the signature; otherwise a
/// captured request could be replayed forever.
/// </para>
/// <para>
/// When verifying the signature, the recipient must also check that the
/// timestamp is within its own tolerance. Tracon cannot enforce this; it
/// is documented in the README.
/// </para>
/// </remarks>
public static class WebhookSigner
{
    /// <summary>The header that carries the event name, under the default identity.</summary>
    /// <remarks>
    /// The four header constants are the names of an installation that keeps the default identity. The names a delivery
    /// carries come from <see cref="TraconIdentityOptions"/> (<c>X-Acme-Event</c> for the name <c>acme</c>).
    /// </remarks>
    public const string EventHeader = "X-Tracon-Event";

    /// <summary>The header that carries the delivery identity under the default identity. Used to distinguish duplicate deliveries.</summary>
    public const string DeliveryHeader = "X-Tracon-Delivery";

    /// <summary>The header that carries the timestamp, in Unix seconds, under the default identity.</summary>
    public const string TimestampHeader = "X-Tracon-Timestamp";

    /// <summary>The header that carries the signature, under the default identity.</summary>
    public const string SignatureHeader = "X-Tracon-Signature";

    /// <summary>Reports whether a header name is one Tracon sets itself under the default identity.</summary>
    /// <param name="name">The header name to check.</param>
    /// <returns><see langword="true"/> if the name is reserved.</returns>
    /// <remarks>
    /// A subscription's extra headers are administrator input. Letting one of
    /// them carry a reserved name would append a second value to a header the
    /// recipient verifies, which the recipient cannot resolve.
    /// </remarks>
    public static bool IsReservedHeader(string? name)
        => string.Equals(name, EventHeader, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, DeliveryHeader, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, TimestampHeader, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, SignatureHeader, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reports whether a header name is one Tracon sets itself under the given identity.</summary>
    /// <param name="name">The header name to check.</param>
    /// <param name="identity">The installation's identity, which names the four headers a delivery carries.</param>
    /// <returns><see langword="true"/> if the name is reserved.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="identity"/> is <see langword="null"/>.</exception>
    public static bool IsReservedHeader(string? name, TraconIdentityOptions identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        return string.Equals(name, identity.EffectiveWebhookEventHeaderName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, identity.EffectiveWebhookDeliveryHeaderName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, identity.EffectiveWebhookTimestampHeaderName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, identity.EffectiveWebhookSignatureHeaderName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Produces a signature for a body and timestamp.</summary>
    /// <param name="body">The JSON body to send.</param>
    /// <param name="timestamp">The request's timestamp.</param>
    /// <param name="secret">The signing secret.</param>
    /// <returns>The signature, in the form <c>sha256=&lt;hex&gt;</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="secret"/> is empty.</exception>
    public static string Sign(string body, DateTimeOffset timestamp, string secret)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);

        var unixSeconds = timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signedPayload = $"{unixSeconds}.{body}";

        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(signedPayload));

        // Lowercase hex, the form a receiver verifies against.
        return $"sha256={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    /// <summary>Verifies a signature.</summary>
    /// <param name="body">The received body.</param>
    /// <param name="timestamp">The timestamp in the request.</param>
    /// <param name="secret">The signing secret.</param>
    /// <param name="signature">The signature in the request.</param>
    /// <returns><see langword="true"/> if the signature is valid.</returns>
    /// <remarks>
    /// The comparison is constant-time, using
    /// <see cref="CryptographicOperations.FixedTimeEquals(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>:
    /// an ordinary string comparison would let the signature be guessed byte
    /// by byte from the time taken until the first differing byte.
    /// </remarks>
    public static bool Verify(string body, DateTimeOffset timestamp, string secret, string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature))
        {
            return false;
        }

        var expected = Sign(body, timestamp, secret);

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(signature));
    }
}
