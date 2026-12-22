using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Reads the parameter values a caller supplies with the content guards before they are written into an agent's
/// instructions or handed to a workflow, which no guard reads afterwards.
/// </summary>
/// <remarks>
/// <para>
/// Nothing is recorded here: an agent is compiled before its run has a record, and a run event written before its run
/// row exists disables the run's writer. A value a guard masks is bound masked. For an agent the verdict travels on the
/// compiled agent (<see cref="GuardedParameterAgent"/>); a workflow run records it on its own row.
/// </para>
/// <para>Only what a caller wrote is read: a value equal to the parameter's default is the author's own text.</para>
/// </remarks>
internal static class ParameterValueGuard
{
    /// <summary>Reads the values one schema binds.</summary>
    /// <param name="pipeline">The guard pipeline; <see langword="null"/> when the host has none.</param>
    /// <param name="schema">The parameter schema the values are bound with.</param>
    /// <param name="values">The values to bind.</param>
    /// <param name="agentName">The agent, or the workflow, the values are read for.</param>
    /// <param name="modelId">The model the values reach; <see langword="null"/> when no single one does.</param>
    /// <param name="runId">The run the values belong to; <see langword="null"/> before there is one.</param>
    /// <param name="tenantId">The run's tenant; <see langword="null"/> reads the ambient one.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="null"/> when no guard asked for anything: the values are bound as given.</returns>
    public static async ValueTask<ParameterVerdict?> InspectAsync(
        ContentGuardPipeline? pipeline,
        IReadOnlyList<AgentParameter> schema,
        IReadOnlyDictionary<string, string>? values,
        string agentName,
        string? modelId,
        Guid? runId,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        if (pipeline is not { HasTextGuards: true } || !pipeline.Options.InspectInput || values is not { Count: > 0 })
        {
            return null;
        }

        var written = schema
            .Where(parameter => values.TryGetValue(parameter.Name, out var value)
                && !string.Equals(value, parameter.DefaultValue, StringComparison.Ordinal))
            .Select(static parameter => parameter.Name)
            .ToList();
        var replaced = new Dictionary<string, string>(StringComparer.Ordinal);
        var decisions = new List<ContentGuardDecision>();

        foreach (var name in written)
        {
            ContentGuardEvaluation evaluation;

            try
            {
                evaluation = await pipeline
                    .EvaluateAsync(
                        ContentGuardDirection.Input, values[name], ContentGuardSource.UserMessage, toolName: null,
                        modelId, runId, tenantId, agentName, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
            {
                // Nothing is known about a value no guard finished reading, so none of the caller's values is bound.
                return new ParameterVerdict(
                    values,
                    written.ToDictionary(static key => key, static _ => ContentGuardMessageMasker.ContentBlockedText, StringComparer.Ordinal),
                    decisions,
                    ExceptionDispatchInfo.Capture(exception));
            }

            if (evaluation.Decisions.Count == 0)
            {
                continue;
            }

            decisions.AddRange(evaluation.Decisions);
            replaced[name] = evaluation.Blocked ? ContentGuardMessageMasker.ContentBlockedText : evaluation.Masked ?? values[name];
        }

        return decisions.Count == 0 ? null : new ParameterVerdict(values, replaced, decisions, failure: null);
    }
}

/// <summary>What the content guards decided about the values of one compilation.</summary>
/// <param name="values">The values the caller supplied.</param>
/// <param name="replaced">The names whose value a guard changed or withheld, with the text that stands for it.</param>
/// <param name="decisions">The decisions to record when the agent runs.</param>
/// <param name="failure">The exception of a guard that threw; <see langword="null"/> when every guard answered.</param>
internal sealed class ParameterVerdict(
    IReadOnlyDictionary<string, string> values,
    IReadOnlyDictionary<string, string> replaced,
    IReadOnlyList<ContentGuardDecision> decisions,
    ExceptionDispatchInfo? failure)
{
    /// <summary>Gets the decisions to record when the agent runs.</summary>
    public IReadOnlyList<ContentGuardDecision> Decisions => decisions;

    /// <summary>Gets the exception of a guard that threw.</summary>
    public ExceptionDispatchInfo? Failure => failure;

    /// <summary>
    /// The exception the run ends with: that of a guard that threw, or the block of the first blocking decision;
    /// <see langword="null"/> when the run goes on.
    /// </summary>
    /// <returns>The exception to throw, or <see langword="null"/>.</returns>
    public ExceptionDispatchInfo? Refusal()
    {
        if (failure is not null)
        {
            return failure;
        }

        var block = decisions.FirstOrDefault(static decision => decision.Result.Action == ContentGuardAction.Block);

        return block is null
            ? null
            : ExceptionDispatchInfo.Capture(ContentGuardPipeline.Refusal(block, ContentGuardDirection.Input));
    }

    /// <summary>Gets the values to write into the instructions.</summary>
    public IReadOnlyDictionary<string, string> Bound => Replace(values);

    /// <summary>
    /// The values a run record and a tool of the run may see for <paramref name="supplied"/>.
    /// </summary>
    /// <param name="supplied">The values the run was given.</param>
    /// <returns>
    /// The values with each replaced one in place; <see langword="null"/> when a guard threw, because a value no guard
    /// finished reading is not recorded.
    /// </returns>
    public IReadOnlyDictionary<string, string>? Recorded(IReadOnlyDictionary<string, string>? supplied)
        => failure is null && supplied is not null ? Replace(supplied) : null;

    private Dictionary<string, string> Replace(IReadOnlyDictionary<string, string> source)
        => source.ToDictionary(
            static pair => pair.Key,
            pair => replaced.TryGetValue(pair.Key, out var replacement) ? replacement : pair.Value,
            StringComparer.Ordinal);
}

/// <summary>
/// An agent bound to values a content guard had something to say about. Every run of it records the decisions, and a
/// blocked or unread value ends the run before the agent is called.
/// </summary>
/// <remarks>
/// The refusal lives on the agent and not on the run wrapper, so it holds with recording off and for an agent the
/// compiler hands out with no wrapper at all.
/// </remarks>
/// <param name="innerAgent">The agent compiled with the guarded values.</param>
/// <param name="pipeline">The pipeline that records the decisions.</param>
/// <param name="verdict">The verdict on the values.</param>
internal sealed class GuardedParameterAgent(AIAgent innerAgent, ContentGuardPipeline pipeline, ParameterVerdict verdict)
    : DelegatingAIAgent(innerAgent)
{
    /// <summary>Gets the verdict the run record reads its values through.</summary>
    public ParameterVerdict Verdict => verdict;

    /// <inheritdoc />
    protected override async Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        await EnforceAsync(cancellationToken).ConfigureAwait(false);

        return await base.RunCoreAsync(messages, session, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await EnforceAsync(cancellationToken).ConfigureAwait(false);

        await foreach (var update in base.RunCoreStreamingAsync(messages, session, options, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    private async ValueTask EnforceAsync(CancellationToken cancellationToken)
    {
        foreach (var decision in verdict.Decisions)
        {
            await pipeline
                .RecordDecisionAsync(decision, ContentGuardDirection.Input, TraconRunContext.Current, cancellationToken)
                .ConfigureAwait(false);
        }

        verdict.Refusal()?.Throw();
    }
}
