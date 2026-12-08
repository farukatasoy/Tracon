using System.Text.Json.Serialization;

namespace Tracon;

/// <summary>Tells where a skill definition came from.</summary>
/// <remarks>
/// <para>
/// The value is written <strong>as a name</strong> in JSON (<c>"Disk"</c>), not as a
/// number, and it is never stored: it is set when the skill is read, by where it was
/// found. A skill name resolves in code first, then in the tenant's store, then under
/// the skill roots on disk; the first source that carries the name wins.
/// </para>
/// <para>
/// It is a separate type from <see cref="AgentDefinitionOrigin"/>, which describes an
/// agent definition, and the two are not converted to each other: equal numbers do
/// not mean the same source.
/// </para>
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<AgentSkillOrigin>))]
public enum AgentSkillOrigin
{
    /// <summary>
    /// Registered in code with <c>AddSkill</c>. It wins over a stored or disk skill with
    /// the same name, and the console cannot change it.
    /// </summary>
    Code = 0,

    /// <summary>
    /// Stored for the tenant. It hides a disk skill with the same name for that tenant
    /// only, whether it is enabled or not.
    /// </summary>
    Database = 1,

    /// <summary>
    /// Read from a skill root on disk (<c>TraconSkillScriptOptions.SkillRoots</c>); every
    /// tenant sees it. Its scripts run as <see cref="SkillScriptOrigin.File"/>. A script
    /// grant does not pin a disk skill's content, so its hashes describe the files and no
    /// grant compares them.
    /// </summary>
    Disk = 2,
}
