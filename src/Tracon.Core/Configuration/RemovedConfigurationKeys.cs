using Microsoft.Extensions.Configuration;

namespace Tracon;

/// <summary>
/// The configuration keys an earlier version read and this one does not, each with what takes its place.
/// </summary>
/// <remarks>
/// <para>
/// A binder reads the keys it knows and is silent about the others, so a host that still sets a removed key would lose
/// the setting without a word: a ceiling that is gone, a model that is not chosen. The binder of a section names each of
/// its removed keys here, and a key that still has a value stops the host at startup with the message, like a value that
/// cannot be read (<see cref="UnreadableConfigurationReport"/>).
/// </para>
/// <para>
/// A key that moves or goes away gets a line in this list in the change that removes it.
/// </para>
/// </remarks>
internal static class RemovedConfigurationKeys
{
    // Section, key, and what to write instead. "{section}" stands for the path the host bound the section from.
    private static readonly (string Section, string Key, string Instead)[] Removed =
    [
        ("Tracon:Scheduling", "MaxLeasedPerTenant", LeaseCeiling),
        ("Tracon:Scheduling", "TenantCapHandlerKeys", LeaseCeiling),
        ("Tracon:Images", "Model", "Write the model of each image provider as {section}:Providers:<provider name>:Model."),
    ];

    private const string LeaseCeiling =
        "Write each per-tenant lease ceiling as an entry of {section}:TenantCaps: {section}:TenantCaps:0:HandlerKeys:0 and " +
        "{section}:TenantCaps:0:MaxLeasedPerTenant.";

    /// <summary>Gets the full paths of the removed keys, for the tests that keep the list honest.</summary>
    internal static IEnumerable<string> Paths => Removed.Select(static removed => $"{removed.Section}:{removed.Key}");

    /// <summary>Reports the removed keys of a section that still have a value.</summary>
    /// <param name="sectionName">The section's name in the documentation, such as <c>Tracon:Images</c>.</param>
    /// <param name="section">The section the host bound, wherever it put it.</param>
    /// <param name="options">The options instance the binder fills; its startup validation shows the message.</param>
    internal static void Report(string sectionName, IConfigurationSection section, object options)
    {
        ArgumentNullException.ThrowIfNull(section);

        var report = UnreadableConfigurationReport.For(options);

        foreach (var (owner, key, instead) in Removed)
        {
            if (!string.Equals(owner, sectionName, StringComparison.Ordinal))
            {
                continue;
            }

            var path = ConfigurationValueReader.PathOf(section, key);
            var value = section.GetSection(key);

            report.Clear(path);

            if (!string.IsNullOrWhiteSpace(value.Value) || value.GetChildren().Any())
            {
                report.RecordMessage(
                    path,
                    $"{path} is no longer read. {instead.Replace("{section}", section.Path, StringComparison.Ordinal)}",
                    static () => true);
            }
        }
    }
}
