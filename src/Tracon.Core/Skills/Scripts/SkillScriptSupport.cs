using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// The compile-path handle for skill script execution: sets up MAF's
/// file-based skill source and produces the execution delegate for stored
/// scripts.
/// </summary>
/// <remarks>
/// <para>
/// This type is registered only when <c>UseSkillScripts</c> is called. If not
/// registered, the compiler runs without script support; this is the concrete
/// expression of the feature being <strong>disabled by default</strong>.
/// </para>
/// <para>
/// Two sources are kept separate:
/// </para>
/// <list type="bullet">
///   <item><description>
///     <strong>Skills on disk</strong> — scanned by MAF's <c>AgentFileSkillsSource</c>
///     type. Whoever deploys the application writes the content.
///   </description></item>
///   <item><description>
///     <strong>Skills in the database</strong> — go through Tracon's own
///     source. Using MAF's file source for database data would bypass tenant
///     isolation and cache fingerprinting.
///   </description></item>
/// </list>
/// </remarks>
internal sealed partial class SkillScriptSupport
{
    private readonly SandboxedSkillScriptRunner _runner;
    private readonly IOptions<TraconOptions> _options;
    private readonly ILoggerFactory? _loggerFactory;

    /// <summary>Creates a new script support instance.</summary>
    /// <param name="runner">The isolated runner.</param>
    /// <param name="options">The Tracon settings.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <exception cref="ArgumentNullException">One of the required dependencies is <see langword="null"/>.</exception>
    internal SkillScriptSupport(
        SandboxedSkillScriptRunner runner,
        IOptions<TraconOptions> options,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(options);

        _runner = runner;
        _options = options;
        _loggerFactory = loggerFactory;
    }

    private TraconSkillScriptOptions Options => _options.Value.Skills.Scripts;

    /// <summary>Whether stored scripts are visible to the model.</summary>
    internal bool StoredScriptsEnabled => Options.Enabled && Options.AllowStoredScripts;

    /// <summary>Produces the MAF source that scans skill roots on disk.</summary>
    /// <returns><see langword="null"/> if no root is defined.</returns>
    internal AgentFileSkillsSource? CreateFileSource() => CreateFileSource(_loggerFactory);

    /// <summary>
    /// Reads the skills under the skill roots: each skill's name and a hash of what the
    /// model is shown for it.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Name to hash; empty when no root is defined.</returns>
    /// <remarks>
    /// <para>
    /// The skill catalog asks this when a name is neither in code nor in the
    /// store, so an agent can name a skill that exists only on disk. The read is
    /// Microsoft Agent Framework's own file source, the one a run is served from: a
    /// skill MAF would not load (a bad frontmatter, a link) is not found here either.
    /// </para>
    /// <para>
    /// The hash covers the <c>SKILL.md</c> text and the names of the skill's scripts and
    /// resources (<c>AgentFileSkill.GetContentAsync</c>), so an edit compiles the agent
    /// again. A script's own text is read when it runs and is not part of the hash. The
    /// first root wins on a name that two roots carry, as it does in a run. The read logs
    /// nothing: it happens on every resolution, and the run's own source logs the scan.
    /// </para>
    /// </remarks>
    internal async ValueTask<IReadOnlyDictionary<string, string>> ReadDiskSkillsAsync(CancellationToken cancellationToken)
    {
        var skills = await ScanAsync(
                name: null,
                static (skill, content, _) => ValueTask.FromResult(
                    KeyValuePair.Create(skill.Frontmatter.Name, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))))),
                cancellationToken)
            .ConfigureAwait(false);

        return skills.Count == 0 ? EmptyDiskSkills : new Dictionary<string, string>(skills, StringComparer.Ordinal);
    }

    /// <summary>Reads the skills under the skill roots as complete definitions, for the skill list.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One definition per name, stamped <see cref="AgentSkillOrigin.Disk"/>; empty when no root is defined.</returns>
    /// <remarks>
    /// <para>
    /// The scan is the one <see cref="ReadDiskSkillsAsync"/> makes, so both find the same
    /// names and the first root wins on a name two roots carry. On top of it each skill's
    /// resources and scripts are read: a resource through the file source, a script as the
    /// file the runner would read. This reads every file of every skill on each call; there
    /// is no cache, the same as the read a resolution makes.
    /// </para>
    /// <para>
    /// The instructions are what the model is shown for the skill
    /// (<c>AgentFileSkill.GetContentAsync</c>): the <c>SKILL.md</c> text followed by the
    /// names of its resources and scripts. The resource and script names are taken from that
    /// text and each is confirmed by the file source, which exposes no list of its own; a
    /// name it does not confirm is left out.
    /// </para>
    /// </remarks>
    internal async ValueTask<IReadOnlyList<AgentSkillDefinition>> ReadDiskSkillDefinitionsAsync(CancellationToken cancellationToken)
        => await ScanAsync(name: null, ToDefinitionAsync, cancellationToken).ConfigureAwait(false);

    /// <summary>Reads one skill under the skill roots as a complete definition.</summary>
    /// <param name="name">The skill name, compared exactly.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The definition; <see langword="null"/> when no root carries the name.</returns>
    /// <remarks>
    /// The same scan as <see cref="ReadDiskSkillDefinitionsAsync"/>, with the files of only
    /// this skill read.
    /// </remarks>
    internal async ValueTask<AgentSkillDefinition?> ReadDiskSkillDefinitionAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);

        var skills = await ScanAsync(name, ToDefinitionAsync, cancellationToken).ConfigureAwait(false);

        return skills.Count == 0 ? null : skills[0];
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyDiskSkills =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// The one scan of the skill roots: Microsoft Agent Framework's own file source, the one a
    /// run is served from, so a skill it would not load (a bad frontmatter, a link) is not
    /// found here either. The first root wins on a name two roots carry, as it does in a run.
    /// The scan logs nothing: the run's own source logs it.
    /// </summary>
    private async ValueTask<List<T>> ScanAsync<T>(
        string? name,
        Func<AgentFileSkill, string, CancellationToken, ValueTask<T>> project,
        CancellationToken cancellationToken)
    {
        using var source = CreateFileSource(NullLoggerFactory.Instance);

        if (source is null)
        {
            return [];
        }

        // The file source does not read its context (Microsoft Agent Framework 1.20.0);
        // the catalog asks outside any run, where there is no agent or session to give.
        var skills = await source.GetSkillsAsync(null!, cancellationToken).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<T>();

        foreach (var skill in skills)
        {
            if (!seen.Add(skill.Frontmatter.Name)
                || (name is not null && !string.Equals(name, skill.Frontmatter.Name, StringComparison.Ordinal))
                || skill is not AgentFileSkill file)
            {
                continue;
            }

            var content = await file.GetContentAsync(cancellationToken).ConfigureAwait(false);

            results.Add(await project(file, content, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    private async ValueTask<AgentSkillDefinition> ToDefinitionAsync(
        AgentFileSkill skill,
        string content,
        CancellationToken cancellationToken)
    {
        var resources = new List<AgentSkillResourceDefinition>();

        foreach (var resourceName in ListedResourceNames(content))
        {
            if (await skill.GetResourceAsync(resourceName, cancellationToken).ConfigureAwait(false) is not { } resource)
            {
                continue;
            }

            // The file source's resource type keeps its path internal; the name it confirmed
            // is the path relative to the skill directory. A name that would leave the
            // directory is not read.
            var directory = Path.GetFullPath(skill.Path);
            var resourcePath = Path.GetFullPath(Path.Combine(directory, resource.Name));

            if (!resourcePath.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            var (text, refusal) = await ReadRootFileAsync(
                    resourcePath,
                    _options.Value.Skills.MaxResourceContentLength,
                    "resource",
                    cancellationToken)
                .ConfigureAwait(false);

            resources.Add(new AgentSkillResourceDefinition
            {
                Name = resource.Name,
                Description = Describe(resource.Description, refusal is null ? null : $"{refusal} Its content is not shown."),
                Content = text,
            });
        }

        var scripts = new List<AgentSkillScriptDefinition>();

        foreach (var scriptName in ListedScriptNames(content))
        {
            if (await skill.GetScriptAsync(scriptName, cancellationToken).ConfigureAwait(false) is not AgentFileSkillScript script)
            {
                continue;
            }

            // The file the runner reads when the script runs, under the runner's own rule
            // and limit: a file the runner refuses is listed with the reason and no content.
            var (text, refusal) = await ReadRootFileAsync(
                    script.FullPath,
                    Options.MaxScriptContentLength,
                    "script",
                    cancellationToken)
                .ConfigureAwait(false);

            scripts.Add(new AgentSkillScriptDefinition
            {
                Name = script.Name,
                Description = Describe(
                    script.Description,
                    refusal is null ? null : $"{refusal} Its content is not shown, and the runner refuses to run it."),
                Extension = Path.GetExtension(script.Name).TrimStart('.'),
                Content = text,
                ParametersSchema = script.ParametersSchema?.GetRawText(),
            });
        }

        var frontmatter = skill.Frontmatter;

        return new AgentSkillDefinition
        {
            // A disk skill belongs to the installation, not to a tenant.
            TenantId = string.Empty,
            Name = frontmatter.Name,
            Description = frontmatter.Description,
            Instructions = content,
            Compatibility = frontmatter.Compatibility,
            License = frontmatter.License,
            AllowedTools = frontmatter.AllowedTools,
            Metadata = ToJson(frontmatter.Metadata),
            Resources = resources,
            Scripts = scripts,
            Origin = AgentSkillOrigin.Disk,
        };
    }

    /// <summary>
    /// Reads one file of a disk skill for the list, under the rule the script runner reads
    /// a file script with (<see cref="SkillRootFile"/>).
    /// </summary>
    /// <remarks>
    /// A file the rule refuses (missing, empty, not a regular file such as a FIFO, over the
    /// limit), one that cannot be opened, and one that is not read within the script time
    /// limit give an empty text and the reason. The reason never fails the list: a
    /// deployment mistake under one skill would otherwise take the list away from every
    /// tenant. The sentences carry no path.
    /// </remarks>
    private async ValueTask<(string Text, string? Refusal)> ReadRootFileAsync(
        string path,
        int maxBytes,
        string kind,
        CancellationToken cancellationToken)
    {
        switch (SkillRootFile.Check(path, maxBytes))
        {
            case SkillRootFileRefusal.Missing:
                return (string.Empty, $"The {kind} file does not exist.");
            case SkillRootFileRefusal.NotRegular:
                return (string.Empty, $"The {kind} file is empty or is not a regular file.");
            case SkillRootFileRefusal.TooLarge:
                return (string.Empty, $"The {kind} file exceeds the {maxBytes}-byte limit.");
        }

        using var waitLimit = new CancellationTokenSource(Options.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, waitLimit.Token);

        try
        {
            var text = await SkillRootFile.ReadBoundedAsync(path, maxBytes, linked.Token).ConfigureAwait(false);

            return text is null
                ? (string.Empty, $"The {kind} file exceeds the {maxBytes}-byte limit.")
                : (text, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && waitLimit.IsCancellationRequested)
        {
            return (string.Empty, $"The {kind} file could not be read in time.");
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            return (string.Empty, $"The {kind} file could not be read.");
        }
    }

    private static string? Describe(string? description, string? refusal)
        => (string.IsNullOrEmpty(description), refusal) switch
        {
            (true, null) => null,
            (false, null) => description,
            (true, _) => refusal,
            (false, _) => $"{description} {refusal}",
        };

    /// <summary>The resource names the file source lists in a skill's content, unescaped, in order, once each.</summary>
    /// <param name="content">What <c>AgentFileSkill.GetContentAsync</c> returned.</param>
    /// <returns>The names; each is still to be confirmed by the file source.</returns>
    internal static IEnumerable<string> ListedResourceNames(string content) => ListedNames(content, ListedResource());

    /// <summary>The script names the file source lists in a skill's content, unescaped, in order, once each.</summary>
    /// <param name="content">What <c>AgentFileSkill.GetContentAsync</c> returned.</param>
    /// <returns>The names; each is still to be confirmed by the file source.</returns>
    internal static IEnumerable<string> ListedScriptNames(string content) => ListedNames(content, ListedScript());

    private static IEnumerable<string> ListedNames(string content, Regex pattern)
        => pattern.Matches(content)
            .Select(static match => WebUtility.HtmlDecode(match.Groups["name"].Value))
            .Distinct(StringComparer.Ordinal);

    // Only the name attribute is required: another attribute after it (a description, say)
    // must not hide the entry.
    [GeneratedRegex(@"<resource name=""(?<name>[^""]*)""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ListedResource();

    [GeneratedRegex(@"<script name=""(?<name>[^""]*)""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ListedScript();

    /// <summary>Turns the frontmatter's free-form metadata into JSON values without reflection.</summary>
    private static Dictionary<string, JsonElement> ToJson(AdditionalPropertiesDictionary? metadata)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        if (metadata is null)
        {
            return result;
        }

        foreach (var (key, value) in metadata)
        {
            var buffer = new ArrayBufferWriter<byte>();

            using (var writer = new Utf8JsonWriter(buffer))
            {
                switch (value)
                {
                    case null:
                        writer.WriteNullValue();
                        break;
                    case JsonElement element:
                        element.WriteTo(writer);
                        break;
                    case bool flag:
                        writer.WriteBooleanValue(flag);
                        break;
                    case long number:
                        writer.WriteNumberValue(number);
                        break;
                    case int number:
                        writer.WriteNumberValue(number);
                        break;
                    case double number:
                        writer.WriteNumberValue(number);
                        break;
                    case decimal number:
                        writer.WriteNumberValue(number);
                        break;
                    default:
                        writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                        break;
                }
            }

            using var document = JsonDocument.Parse(buffer.WrittenMemory);
            result[key] = document.RootElement.Clone();
        }

        return result;
    }


    private AgentFileSkillsSource? CreateFileSource(ILoggerFactory? loggerFactory)
    {
        var options = Options;

        if (!options.Enabled || options.SkillRoots.Count == 0)
        {
            return null;
        }

        var fileOptions = new AgentFileSkillsSourceOptions
        {
            SearchDepth = options.SearchDepth,

            // The extension allow-list is also enforced on MAF's side. An
            // extension with no counterpart in the interpreter dictionary
            // cannot be run anyway; filtering it here too ensures a script
            // that could never run is never even shown to the model.
            AllowedScriptExtensions = options.Interpreters.Keys
                .Select(static extension => "." + extension.TrimStart('.'))
                .ToArray(),
        };

        return new AgentFileSkillsSource(
            options.SkillRoots.ToArray(),
            RunFileScriptAsync,
            fileOptions,
            loggerFactory);
    }

    /// <summary>Produces the delegate that runs a stored or code-defined script.</summary>
    /// <param name="skill">The skill definition the agent was compiled with.</param>
    /// <param name="scriptName">The name of the script in <paramref name="skill"/>.</param>
    /// <returns>The delegate MAF will call.</returns>
    /// <remarks>
    /// The parameter's default value is deliberate: MAF's generator
    /// marks this field "required" in the argument schema (even though it is
    /// nullable) and rejects the model sending JSON `null` as "value missing"
    /// (<c>Microsoft.Agents.AI.AgentSkillsProvider</c>, <c>Throw.ArgumentException</c>)
    /// — for a script with no arguments, this would COMPLETELY block real
    /// execution. The default empty string lets MAF publish the field as
    /// "not required"; the body already handles empty/null the same way.
    /// <para>
    /// The delegate captures the whole skill definition: the runner computes the
    /// hashes the grant must pin from the definition that will actually run, not
    /// from a fresh store read that could return other content.
    /// </para>
    /// </remarks>
    internal Func<string, CancellationToken, Task<object?>> CreateStoredScriptDelegate(
        AgentSkillDefinition skill,
        string scriptName)
    {
        return RunStoredScript;

        Task<object?> RunStoredScript(string arguments = "", CancellationToken cancellationToken = default)
        {
            JsonElement? parsed = null;

            if (arguments is { Length: > 0 })
            {
                try
                {
                    using var document = JsonDocument.Parse(arguments);
                    parsed = document.RootElement.Clone();
                }
                catch (JsonException ex)
                {
                    throw new TraconException(
                        $"Script '{skill.Name}/{scriptName}' was given an invalid JSON argument.",
                        ex);
                }
            }

            return _runner.RunStoredScriptAsync(skill, scriptName, parsed, cancellationToken);
        }
    }

    private Task<object?> RunFileScriptAsync(
        AgentFileSkill skill,
        AgentFileSkillScript script,
        JsonElement? arguments,
        IServiceProvider? serviceProvider,
        CancellationToken cancellationToken)
        => _runner.RunFileScriptAsync(skill, script, arguments, serviceProvider, cancellationToken);
}
