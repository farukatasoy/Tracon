namespace Tracon;

/// <summary>
/// How a run that a judge of the control plane recorded is told apart from every other run.
/// </summary>
/// <remarks>
/// <para>
/// A judge records its own run with <see cref="RunKind.Eval"/> and an agent name that starts with
/// <see cref="AgentNamePrefix"/>. An eval suite's case runs share the kind but carry the agent's own name, so the kind alone
/// does not tell them apart. A judge run never reaches the run event sinks or the quota, at its start or at its end; a
/// case run does.
/// </para>
/// </remarks>
internal static class JudgeRuns
{
    /// <summary>The start of the agent name a judge records its runs under; the judge's name follows it.</summary>
    public const string AgentNamePrefix = "judge:";

    /// <summary>Gets the agent name a judge records its runs under.</summary>
    /// <param name="judgeName">The judge's name.</param>
    /// <returns>The agent name.</returns>
    public static string AgentName(string judgeName) => AgentNamePrefix + judgeName;

    /// <summary>Whether <paramref name="run"/> was recorded by a judge.</summary>
    /// <param name="run">The run.</param>
    /// <returns><see langword="true"/> for a judge's own run.</returns>
    public static bool IsJudgeRun(RunRecord run)
    {
        ArgumentNullException.ThrowIfNull(run);

        return run.Kind == RunKind.Eval && IsJudgeAgentName(run.AgentName);
    }

    /// <summary>Whether <paramref name="agentName"/> is the agent name of a judge's run.</summary>
    /// <param name="agentName">The agent name of a run.</param>
    /// <returns><see langword="true"/> when it starts with <see cref="AgentNamePrefix"/>.</returns>
    public static bool IsJudgeAgentName(string? agentName)
        => agentName is not null && agentName.StartsWith(AgentNamePrefix, StringComparison.Ordinal);
}
