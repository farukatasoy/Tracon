using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Combines code, run-time and disk skill sources with a precedence rule.</summary>
/// <remarks>
/// <para>
/// A name is looked up in code first, then in the tenant's store, then under the skill
/// roots (<see cref="TraconSkillScriptOptions.SkillRoots"/>). A disk skill is
/// installation-wide like a code skill: whoever deploys the application writes it, and
/// every tenant may name it. A stored skill under the same name shadows it for that
/// tenant, as the run's own sources do (the store before the disk).
/// </para>
/// <para>
/// <see cref="FindWithOriginAsync"/> does not look on disk: a script grant pins the
/// content of a code or stored skill, and a skill it does not find is granted for its
/// scripts on disk, without a pin. The skill list (<see cref="ListAsync"/>) and the skill
/// read (<see cref="FindForReadAsync"/>) do look on disk, so the console can name every
/// skill a run resolves; the grant endpoint keeps the member that does not.
/// </para>
/// </remarks>
internal sealed class AgentSkillCatalog
{
    private readonly Dictionary<string, AgentSkillDefinition> _codeSkills;
    private readonly IAgentSkillStore _store;
    private readonly ITenantContext _tenantContext;
    private readonly IOptions<TraconOptions> _options;
    private readonly SkillScriptSupport? _scripts;

    internal AgentSkillCatalog(
        IEnumerable<CodeSkillRegistration> codeSkills,
        IAgentSkillStore store,
        ITenantContext tenantContext,
        IOptions<TraconOptions> options,
        SkillScriptSupport? scripts = null)
    {
        ArgumentNullException.ThrowIfNull(codeSkills);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(tenantContext);
        ArgumentNullException.ThrowIfNull(options);

        _codeSkills = new Dictionary<string, AgentSkillDefinition>(StringComparer.Ordinal);
        foreach (var registration in codeSkills)
        {
            if (!_codeSkills.TryAdd(registration.Definition.Name, registration.Definition))
            {
                throw new TraconException(
                    $"More than one code skill is registered with name '{registration.Definition.Name}'.");
            }
        }

        _store = store;
        _tenantContext = tenantContext;
        _options = options;
        _scripts = scripts;
    }

    internal string TenantId => _tenantContext.TenantId;

    internal async ValueTask<ResolvedAgentSkills> ResolveAsync(
        AgentDefinition definition,
        CancellationToken cancellationToken)
    {
        if (definition.SkillNames.Count + definition.McpSkills.Count > _options.Value.Skills.MaxSkillsPerAgent)
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' can have at most {_options.Value.Skills.MaxSkillsPerAgent} skills.")
            {
                AgentName = definition.Name,
            };
        }

        var skills = new List<AgentSkillDefinition>(definition.SkillNames.Count);
        IReadOnlyDictionary<string, string>? disk = null;
        Dictionary<string, string>? fromDisk = null;

        foreach (var name in definition.SkillNames)
        {
            var skill = await FindAsync(name, cancellationToken).ConfigureAwait(false);
            if (skill is not { })
            {
                // Read once per resolution, and only when a name is neither in code nor in the store.
                disk ??= await ReadDiskSkillsAsync(cancellationToken).ConfigureAwait(false);

                if (disk.TryGetValue(name, out var contentHash))
                {
                    (fromDisk ??= new Dictionary<string, string>(StringComparer.Ordinal))[name] = contentHash;

                    continue;
                }

                throw new TraconCompilationException(
                    $"Agent '{definition.Name}' refers to skill '{name}', but the skill was not found.")
                {
                    AgentName = definition.Name,
                };
            }

            if (skill.Enabled)
            {
                skills.Add(skill);
            }
        }

        return new ResolvedAgentSkills(CreateFingerprint(definition.SkillNames, skills, fromDisk));
    }

    /// <summary>Determines whether a skill is registered in code or in the store, or found under a skill root.</summary>
    /// <remarks>
    /// Returns <see langword="true"/> for a disabled skill too. Absence and disabled
    /// status are separate conditions, and the validator reports them with different codes.
    /// </remarks>
    internal async ValueTask<bool> ExistsAsync(string name, CancellationToken cancellationToken)
        => await FindAsync(name, cancellationToken).ConfigureAwait(false) is not null
           || (await ReadDiskSkillsAsync(cancellationToken).ConfigureAwait(false)).ContainsKey(name);

    /// <summary>Determines whether the name belongs to a skill registered in code or saved in the store, enabled or not.</summary>
    /// <param name="name">The skill name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when a record owns the name; a disk skill of that name is not offered.</returns>
    internal async ValueTask<bool> HoldsRecordAsync(string name, CancellationToken cancellationToken)
        => await FindAsync(name, cancellationToken).ConfigureAwait(false) is not null;

    internal async ValueTask<IReadOnlyList<AgentSkillDefinition>> GetEnabledAsync(
        IReadOnlyList<string> names,
        CancellationToken cancellationToken)
    {
        var skills = new List<AgentSkillDefinition>(names.Count);
        foreach (var name in names)
        {
            var skill = await FindAsync(name, cancellationToken).ConfigureAwait(false);
            if (skill is { Enabled: true })
            {
                skills.Add(skill);
            }
        }

        return skills;
    }

    /// <summary>Determines whether a skill with this name is registered in code.</summary>
    /// <remarks>
    /// A code skill wins over a stored one with the same name, so a stored skill
    /// under such a name never runs. The save endpoint refuses to write one.
    /// </remarks>
    /// <param name="name">The skill name, compared exactly.</param>
    /// <returns><see langword="true"/> when <c>AddSkill</c> registered the name.</returns>
    internal bool IsDefinedInCode(string name) => _codeSkills.ContainsKey(name);

    /// <summary>
    /// Finds a skill the way the runtime resolves it - code first, then the store -
    /// and reports where it came from in <see cref="AgentSkillDefinition.Origin"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A disabled skill is returned too, unlike <see cref="GetEnabledAsync"/>. The
    /// script grant endpoint relies on that: filtering here would make a disabled
    /// stored skill look absent, and a grant for it would be written with no content
    /// pin and no platform check, and would then refuse every script once the skill
    /// is enabled again.
    /// </para>
    /// <para>
    /// The origin is set by where the definition was found, never taken from what a
    /// store returned: a custom store cannot make a stored skill read as code.
    /// </para>
    /// </remarks>
    /// <param name="name">The skill name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The resolved definition; <see langword="null"/> when neither source has the name.</returns>
    internal async ValueTask<AgentSkillDefinition?> FindWithOriginAsync(string name, CancellationToken cancellationToken)
    {
        if (_codeSkills.TryGetValue(name, out var code))
        {
            return code;
        }

        var stored = await _store.GetAsync(TenantId, name, cancellationToken).ConfigureAwait(false);

        return stored is null ? null : stored with { Origin = AgentSkillOrigin.Database };
    }

    /// <summary>
    /// Finds a skill the way the runtime resolves it - code, then the store, then the skill
    /// roots - for the skill read endpoint.
    /// </summary>
    /// <remarks>
    /// A code or stored name answers exactly as <see cref="FindWithOriginAsync"/>, a disabled
    /// stored skill included; only a name neither carries is looked up on disk. The grant
    /// endpoint does not call this member: a disk skill's content is not pinned, and a grant
    /// written against the hashes read here would protect nothing.
    /// </remarks>
    /// <param name="name">The skill name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The resolved definition; <see langword="null"/> when no source has the name.</returns>
    internal async ValueTask<AgentSkillDefinition?> FindForReadAsync(string name, CancellationToken cancellationToken)
    {
        if (await FindWithOriginAsync(name, cancellationToken).ConfigureAwait(false) is { } found)
        {
            return found;
        }

        return _scripts is null
            ? null
            : await _scripts.ReadDiskSkillDefinitionAsync(name, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists the skills the tenant can name: for each name the definition a run resolves,
    /// with the source it was taken from, ordered by name (ordinal).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A stored skill under a name registered in code never runs and is left out. A stored
    /// skill under a name found on disk takes that name's place for this tenant only,
    /// enabled or not: a disabled record keeps the disk skill out of a run too. Another
    /// tenant's records never appear and never hide anything here.
    /// </para>
    /// <para>
    /// The store's failure is not caught: a list of code and disk skills alone would read
    /// as "this tenant has no stored skill".
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One definition per name.</returns>
    internal async ValueTask<IReadOnlyList<AgentSkillDefinition>> ListAsync(CancellationToken cancellationToken)
    {
        var byName = new Dictionary<string, AgentSkillDefinition>(_codeSkills, StringComparer.Ordinal);

        foreach (var stored in await _store.ListAsync(TenantId, cancellationToken).ConfigureAwait(false))
        {
            // The origin is set by where the definition was found, as in FindWithOriginAsync.
            byName.TryAdd(stored.Name, stored with { Origin = AgentSkillOrigin.Database });
        }

        if (_scripts is not null)
        {
            foreach (var disk in await _scripts.ReadDiskSkillDefinitionsAsync(cancellationToken).ConfigureAwait(false))
            {
                byName.TryAdd(disk.Name, disk);
            }
        }

        return [.. byName.Values.OrderBy(static skill => skill.Name, StringComparer.Ordinal)];
    }

    /// <summary>Determines whether a skill root carries the name.</summary>
    /// <remarks>
    /// The delete endpoint asks this only after the store deleted nothing and the name is not
    /// registered in code, to tell "on disk, not deletable here" from "unknown".
    /// </remarks>
    /// <param name="name">The skill name, compared exactly.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when a skill root carries the name.</returns>
    internal async ValueTask<bool> IsOnDiskAsync(string name, CancellationToken cancellationToken)
        => (await ReadDiskSkillsAsync(cancellationToken).ConfigureAwait(false)).ContainsKey(name);

    private ValueTask<AgentSkillDefinition?> FindAsync(string name, CancellationToken cancellationToken)
        => _codeSkills.TryGetValue(name, out var skill)
            ? ValueTask.FromResult<AgentSkillDefinition?>(skill)
            : _store.GetAsync(TenantId, name, cancellationToken);

    private ValueTask<IReadOnlyDictionary<string, string>> ReadDiskSkillsAsync(CancellationToken cancellationToken)
        => _scripts?.ReadDiskSkillsAsync(cancellationToken) ?? ValueTask.FromResult(NoDiskSkills);

    private static readonly IReadOnlyDictionary<string, string> NoDiskSkills =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private string CreateFingerprint(
        IReadOnlyList<string> names,
        IReadOnlyList<AgentSkillDefinition> enabledSkills,
        Dictionary<string, string>? diskSkills)
    {
        var content = new StringBuilder(TenantId);
        foreach (var name in names)
        {
            content.Append('|').Append(name);
            var skill = enabledSkills.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));
            if (skill is not null)
            {
                content.Append(':').Append(skill.Version).Append(':').Append(skill.UpdatedAt.UtcTicks);
            }
            else if (diskSkills is not null && diskSkills.TryGetValue(name, out var contentHash))
            {
                // A disk skill has no version; what the model is shown for it does.
                content.Append(":disk:").Append(contentHash);
            }
            else
            {
                content.Append(":disabled");
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content.ToString())));
    }
}

internal readonly record struct ResolvedAgentSkills(string Fingerprint)
{
    public static ResolvedAgentSkills Empty { get; } = new(string.Empty);
}
