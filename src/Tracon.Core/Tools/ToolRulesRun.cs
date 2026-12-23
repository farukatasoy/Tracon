using System.Collections.Concurrent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Marks one run of an agent that went through the agent's own tool rules (<see cref="ToolGovernanceAgent"/>), and
/// carries what the ring above the framework's chat client middleware saw to the ring inside the model pipeline.
/// </summary>
/// <remarks>
/// <para>
/// It travels in the run options' additional properties, which the framework copies into the request's
/// <see cref="ChatOptions.AdditionalProperties"/>. A run without it is a run of an inner agent that a wrapper took out
/// of the agent and ran itself; the rules then apply where the framework cannot skip them, and a tool that could not ask
/// for approval there is refused.
/// </para>
/// <para>
/// The value is this internal type and names the rules it belongs to, so another agent's run options never pass for it.
/// The ring inside the pipeline removes it before the request goes on. A chat client ring above that one can give the
/// request new additional properties; the ring then reads the mark from the run's own options.
/// </para>
/// </remarks>
/// <param name="rules">The tool rules of the agent the run is of.</param>
internal sealed class ToolRulesRun(ExtensionToolGovernance rules)
{
    /// <summary>The name of the property that carries the mark.</summary>
    internal const string PropertyName = "tracon.tool_rules_run";

    /// <summary>Gets the tool rules of the agent the run is of.</summary>
    public ExtensionToolGovernance Rules { get; } = rules;

    /// <summary>
    /// Gets or sets the names of the tools the loop the framework builds above the pipeline sees; <see langword="null"/>
    /// while no ring above the framework's middleware has run.
    /// </summary>
    public HashSet<string>? ToolsAboveThePipeline { get; set; }

    private ConcurrentDictionary<string, byte>? _offered;

    /// <summary>
    /// Gets the names of the extension tools the run's model requests offered; <see langword="null"/> while no
    /// request of the run has passed the rules. Filled only while the agent has declarations left to report on.
    /// </summary>
    public ConcurrentDictionary<string, byte>? ExtensionToolsOffered => _offered;

    /// <summary>Records that a model request of the run passed the rules.</summary>
    /// <returns>The set the request's extension tool names go into.</returns>
    public ConcurrentDictionary<string, byte> NoteModelRequest()
        => LazyInitializer.EnsureInitialized(ref _offered, static () => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));

    /// <summary>Reads the mark of the run of an agent with <paramref name="rules"/> from additional properties.</summary>
    /// <param name="properties">The run options' or the request's additional properties.</param>
    /// <param name="rules">The tool rules the mark must belong to.</param>
    /// <returns>The mark, or <see langword="null"/>.</returns>
    public static ToolRulesRun? Of(AdditionalPropertiesDictionary? properties, ExtensionToolGovernance rules)
        => properties is not null
            && properties.TryGetValue(PropertyName, out var value)
            && value is ToolRulesRun run
            && ReferenceEquals(run.Rules, rules)
                ? run
                : null;
}
