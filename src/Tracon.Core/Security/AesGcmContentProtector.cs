using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// The built-in <see cref="IContentProtector"/> — AES-256-GCM, from the base
/// class library.
/// </summary>
/// <remarks>
/// <para>
/// A key's raw material is never held in <see cref="TraconContentProtectionOptions"/>:
/// <see cref="TraconContentProtectionOptions.Keys"/> maps a key id to the
/// <strong>name</strong> of another configuration key, and the raw value is
/// read from <see cref="IConfiguration"/> only when a key is first needed,
/// then cached — the same indirection used for provider credentials
/// elsewhere in Tracon, so the settings object stays safe to log or inspect.
/// </para>
/// <para>
/// Key rotation is lazy: writes always use <see cref="TraconContentProtectionOptions.ActiveKeyId"/>;
/// reads use whatever key id the value's own envelope carries. Adding a new
/// active key does not touch existing rows, and an old key stays configured
/// for as long as any row still carries its id.
/// </para>
/// </remarks>
internal sealed class AesGcmContentProtector : IContentProtector
{
    private readonly IOptionsMonitor<TraconContentProtectionOptions> _options;
    private readonly IConfiguration? _configuration;
    private readonly ConcurrentDictionary<string, byte[]> _keyCache = new(StringComparer.Ordinal);

    /// <summary>Creates a new AES-GCM content protector.</summary>
    /// <param name="options">The settings, including the key map and the active key id.</param>
    /// <param name="configuration">
    /// The application's configuration root, used to resolve a key id's raw material.
    /// When <see langword="null"/>, protecting or reading a value always fails —
    /// there would be nowhere to read a key's value from.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public AesGcmContentProtector(IOptionsMonitor<TraconContentProtectionOptions> options, IConfiguration? configuration)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _configuration = configuration;
    }

    /// <inheritdoc />
    public bool IsEnabled => _options.CurrentValue.Enabled;

    /// <inheritdoc />
    /// <exception cref="TraconException">
    /// <see cref="TraconContentProtectionOptions.ActiveKeyId"/> is not set, or its key
    /// cannot be resolved (see <see cref="Unprotect(string)"/> for the resolution failures).
    /// </exception>
    public string Protect(string plaintext)
        => ProtectCore(plaintext, associatedData: default, useV2: false);

    /// <summary>Protects a text value using envelope v2 bound to <paramref name="associatedData"/>.</summary>
    internal string Protect(string plaintext, ReadOnlySpan<byte> associatedData)
        => ProtectCore(plaintext, associatedData, useV2: !associatedData.IsEmpty);

    private string ProtectCore(string plaintext, ReadOnlySpan<byte> associatedData, bool useV2)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        var (keyId, key) = ResolveActiveKey();
        var nonce = RandomNumberGenerator.GetBytes(ContentProtectionEnvelope.NonceSizeBytes);
        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        var ciphertext = new byte[plaintextBytes.Length];
        var tag = new byte[ContentProtectionEnvelope.TagSizeBytes];

        using (var aesGcm = new AesGcm(key, ContentProtectionEnvelope.TagSizeBytes))
        {
            aesGcm.Encrypt(nonce, plaintextBytes, ciphertext, tag, associatedData);
        }

        return ContentProtectionEnvelope.Wrap(
            keyId,
            nonce,
            ciphertext,
            tag,
            useV2 ? ContentProtectionEnvelope.FormatVersionV2 : ContentProtectionEnvelope.FormatVersion);
    }

    /// <inheritdoc />
    /// <exception cref="TraconException">
    /// <paramref name="stored"/> carries an envelope whose key id is not configured
    /// (removed, or never added), whose configured value does not resolve to a
    /// valid 32-byte AES-256 key, or whose configured key is well-formed but is not
    /// the key the value was written with.
    /// </exception>
    public string Unprotect(string stored)
        => Unprotect(stored, associatedData: default);

    /// <summary>Reverses <see cref="Protect(string, ReadOnlySpan{byte})"/>; reads v1 envelopes without AAD for backward compatibility.</summary>
    internal string Unprotect(string stored, ReadOnlySpan<byte> associatedData)
    {
        ArgumentNullException.ThrowIfNull(stored);

        if (!ContentProtectionEnvelope.TryUnwrap(stored, out var keyId, out var nonce, out var ciphertext, out var tag, out var version))
        {
            return stored;
        }

        var key = ResolveKey(keyId);
        var plaintextBytes = new byte[ciphertext.Length];

        Decrypt(keyId, key, nonce, ciphertext, tag, plaintextBytes, version == ContentProtectionEnvelope.FormatVersionV2 ? associatedData : default);

        return Encoding.UTF8.GetString(plaintextBytes);
    }

    /// <inheritdoc />
    /// <exception cref="TraconException">
    /// <see cref="TraconContentProtectionOptions.ActiveKeyId"/> is not set, or its key
    /// cannot be resolved.
    /// </exception>
    public byte[] ProtectBytes(ReadOnlySpan<byte> plaintext)
        => ProtectBytesCore(plaintext, associatedData: default, useV2: false);

    /// <summary>Protects binary data using binary envelope v2 bound to <paramref name="associatedData"/>.</summary>
    internal byte[] ProtectBytes(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
        => ProtectBytesCore(plaintext, associatedData, useV2: !associatedData.IsEmpty);

    private byte[] ProtectBytesCore(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData, bool useV2)
    {
        var (keyId, key) = ResolveActiveKey();
        var nonce = RandomNumberGenerator.GetBytes(ContentProtectionEnvelope.NonceSizeBytes);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[ContentProtectionEnvelope.TagSizeBytes];

        using (var aesGcm = new AesGcm(key, ContentProtectionEnvelope.TagSizeBytes))
        {
            aesGcm.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        }

        return ContentProtectionEnvelope.WrapBinary(
            keyId,
            nonce,
            ciphertext,
            tag,
            useV2 ? ContentProtectionEnvelope.BinaryFormatVersionV2 : ContentProtectionEnvelope.BinaryFormatVersion);
    }

    /// <inheritdoc />
    /// <exception cref="TraconException">
    /// <paramref name="stored"/> carries an envelope whose key id is not configured,
    /// whose configured value does not resolve to a valid 32-byte AES-256 key, or
    /// whose configured key is well-formed but is not the key the value was written with.
    /// </exception>
    public byte[] UnprotectBytes(ReadOnlySpan<byte> stored)
        => UnprotectBytes(stored, associatedData: default);

    /// <summary>Reverses <see cref="ProtectBytes(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>; reads v1 envelopes without AAD for backward compatibility.</summary>
    internal byte[] UnprotectBytes(ReadOnlySpan<byte> stored, ReadOnlySpan<byte> associatedData)
    {
        var bytes = stored.ToArray();

        if (!ContentProtectionEnvelope.TryUnwrapBinary(bytes, out var keyId, out var nonce, out var ciphertext, out var tag, out var version))
        {
            return bytes;
        }

        var key = ResolveKey(keyId);
        var plaintextBytes = new byte[ciphertext.Length];

        Decrypt(keyId, key, nonce, ciphertext, tag, plaintextBytes, version == ContentProtectionEnvelope.BinaryFormatVersionV2 ? associatedData : default);

        return plaintextBytes;
    }

    /// <summary>
    /// Decrypts one envelope, turning a verification failure into the same kind
    /// of diagnostic the key-resolution failures produce.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A key id can resolve to a perfectly valid 32-byte key that is simply not
    /// the key this value was written with — a rotation where an old id was
    /// pointed at new material, or a restored backup. <see cref="AesGcm"/>
    /// answers that with <c>AuthenticationTagMismatchException</c>, whose
    /// message names neither the key id nor the configuration key, so an
    /// operator reading the log has nothing to act on.
    /// </para>
    /// <para>
    /// The four resolution failures in <see cref="LoadKey"/> all name the key
    /// id; this fifth one now does too. The message carries the key id and the
    /// configuration key NAME only — never key material and never the protected
    /// value. The original exception stays as the inner exception.
    /// </para>
    /// </remarks>
    private void Decrypt(
        string keyId,
        byte[] key,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag,
        Span<byte> plaintext,
        ReadOnlySpan<byte> associatedData = default)
    {
        try
        {
            using var aesGcm = new AesGcm(key, ContentProtectionEnvelope.TagSizeBytes);
            aesGcm.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
        }
        catch (CryptographicException exception)
        {
            var configurationKeyName = _options.CurrentValue.Keys.TryGetValue(keyId, out var name)
                ? name
                : "(not configured)";

            throw new TraconException(
                $"Content protection key '{keyId}' (configuration key '{configurationKeyName}') did not decrypt a " +
                "value that carries its key id. The configured key is well-formed but is not the key this value " +
                "was written with — the usual cause is that the key id was pointed at new material instead of a " +
                "new key id being added. Restore the original value of that configuration key; a key id must keep " +
                "its material for as long as any stored value carries it.",
                exception);
        }
    }

    /// <summary>
    /// Reads the active key now, as the first protected write would, when the configuration holds a value for it, and keeps
    /// it for that write.
    /// </summary>
    /// <remarks>
    /// A key with NO value is left alone unless <paramref name="requireValue"/> is set: a host that runs on in-memory stores
    /// never calls the protector, and the reference host and the OpenAPI fuzz run ship the key name enabled for exactly those
    /// runs. A host with a database store calls it on every run, so there the missing value is the failure. The structure
    /// (an active key id that is set and listed) is the options validator's.
    /// </remarks>
    /// <param name="requireValue">
    /// Whether an active key without a value stops the start. Set when a storage provider replaced the in-memory stores.
    /// </param>
    /// <exception cref="TraconException">
    /// The value of the active key's configuration key is not Base64 or is not 32 bytes, or it is missing and
    /// <paramref name="requireValue"/> is set. The message names the configuration key and never carries a value.
    /// </exception>
    internal void ValidateActiveKey(bool requireValue)
    {
        var options = _options.CurrentValue;

        if (string.IsNullOrWhiteSpace(options.ActiveKeyId)
            || !options.Keys.TryGetValue(options.ActiveKeyId, out var configurationKeyName))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_configuration?[configurationKeyName]))
        {
            if (!requireValue)
            {
                return;
            }

            // Not LoadKey's text: at the start the operator also needs to know why the host stopped for a key nobody read.
            throw new TraconException(
                $"Content protection key '{options.ActiveKeyId}' points at configuration key '{configurationKeyName}', " +
                "which has no value, and a database store is registered: every run would fail to record its content. " +
                "Set the value with `dotnet user-secrets` or an environment variable, or turn content protection off.");
        }

        _ = ResolveActiveKey();
    }

    private (string KeyId, byte[] Key) ResolveActiveKey()
    {
        var keyId = _options.CurrentValue.ActiveKeyId;

        if (string.IsNullOrWhiteSpace(keyId))
        {
            throw new TraconException(
                $"Content protection is enabled but {nameof(TraconContentProtectionOptions)}." +
                $"{nameof(TraconContentProtectionOptions.ActiveKeyId)} is not set.");
        }

        return (keyId, ResolveKey(keyId));
    }

    private byte[] ResolveKey(string keyId) => _keyCache.GetOrAdd(keyId, static (id, self) => self.LoadKey(id), this);

    private byte[] LoadKey(string keyId)
    {
        if (!_options.CurrentValue.Keys.TryGetValue(keyId, out var configurationKeyName))
        {
            throw new TraconException(
                $"Content protection key '{keyId}' is not configured. Add it to " +
                $"{nameof(TraconContentProtectionOptions)}.{nameof(TraconContentProtectionOptions.Keys)}, " +
                "or register AddContentProtection with the same keys used to write this data.");
        }

        var rawValue = _configuration?[configurationKeyName];

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            throw new TraconException(
                $"Content protection key '{keyId}' points at configuration key '{configurationKeyName}', which has " +
                "no value. Set it with `dotnet user-secrets` or an environment variable.");
        }

        byte[] key;

        try
        {
            key = Convert.FromBase64String(rawValue);
        }
        catch (FormatException ex)
        {
            throw new TraconException(
                $"Content protection key '{keyId}' (configuration key '{configurationKeyName}') is not valid base64.", ex);
        }

        if (key.Length != ContentProtectionEnvelope.KeySizeBytes)
        {
            throw new TraconException(
                $"Content protection key '{keyId}' (configuration key '{configurationKeyName}') must decode to " +
                $"{ContentProtectionEnvelope.KeySizeBytes} bytes (AES-256); actual length {key.Length}.");
        }

        return key;
    }
}
