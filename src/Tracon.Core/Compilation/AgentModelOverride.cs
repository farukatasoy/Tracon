namespace Tracon;

/// <summary>
/// Changes the model of a definition for a run that compiles it again outside the catalog: a replay and an eval run that
/// name a <c>modelId</c>.
/// </summary>
/// <remarks>
/// Only the model name of the definition's own binding changes: the provider and the request settings stay, so the name is
/// a model of the agent's provider, and the agents it calls keep their own definitions.
/// </remarks>
internal static class AgentModelOverride
{
    /// <summary>The definition with another model; a replay keeps its fallback chain, as the original run had it.</summary>
    /// <param name="definition">The definition.</param>
    /// <param name="modelId">The model name.</param>
    /// <returns>The changed copy.</returns>
    public static AgentDefinition Apply(AgentDefinition definition, string modelId)
        => definition with { Model = definition.Model with { Model = modelId } };

    /// <summary>
    /// The definition an eval run measures a model with: the model changes and the fallback chain is emptied, so every
    /// answer the run records comes from the model it names.
    /// </summary>
    /// <param name="definition">The definition.</param>
    /// <param name="modelId">The model to measure.</param>
    /// <returns>The changed copy.</returns>
    public static AgentDefinition ForMeasurement(AgentDefinition definition, string modelId)
    {
        var changed = Apply(definition, modelId);

        return changed with { Model = changed.Model with { Fallbacks = [] } };
    }
}
