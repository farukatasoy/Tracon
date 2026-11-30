using System.Text.Json;

namespace Tracon;

/// <summary>
/// Applies a host's default for the strict JSON schema setting to a model binding that does not say.
/// </summary>
/// <remarks>
/// <para>
/// The setting is a definition's (<c>openai.strictJsonSchema</c>, <c>azure-openai.strictJsonSchema</c>). A host that
/// wants every definition with a response schema to run strict sets the provider's default once instead of every
/// definition carrying the key; a definition that sets the key, <see langword="false"/> included, keeps its own value.
/// </para>
/// <para>
/// The default is written into the binding the provider works on, before anything reads it, so the request, the
/// response schema the validator describes and every reader of the binding see the same value.
/// </para>
/// </remarks>
internal static class StrictJsonSchemaDefault
{
    private static readonly JsonElement True = JsonDocument.Parse("true").RootElement.Clone();

    /// <summary>Returns the binding with the host's default when the binding names no value of its own.</summary>
    /// <param name="binding">The definition's binding.</param>
    /// <param name="settingKey">The provider's strict setting key.</param>
    /// <param name="strictByDefault">The host's default.</param>
    /// <returns><paramref name="binding"/> itself when nothing changes; a copy carrying the setting otherwise.</returns>
    public static ModelBinding Apply(ModelBinding binding, string settingKey, bool strictByDefault)
    {
        ArgumentNullException.ThrowIfNull(binding);

        // "Says" is the reader's own rule: a key in any letter case, and a null value that reads as no value. A check of the
        // exact spelling would add the default beside a definition's own "OpenAI.strictJsonSchema": false and override it.
        if (!strictByDefault || ModelProviderSettings.ReadBoolean(binding, settingKey) is not null)
        {
            return binding;
        }

        var settings = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        foreach (var (key, value) in binding.ProviderSettings)
        {
            // A key the reader matches is the setting with no value (null): it is replaced, not kept beside the default.
            if (!string.Equals(key, settingKey, StringComparison.OrdinalIgnoreCase))
            {
                settings[key] = value;
            }
        }

        settings[settingKey] = True;

        return binding with { ProviderSettings = settings };
    }
}
