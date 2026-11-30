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

        if (!strictByDefault || binding.ProviderSettings.ContainsKey(settingKey))
        {
            return binding;
        }

        var settings = new Dictionary<string, JsonElement>(binding.ProviderSettings, StringComparer.Ordinal)
        {
            [settingKey] = True,
        };

        return binding with { ProviderSettings = settings };
    }
}
