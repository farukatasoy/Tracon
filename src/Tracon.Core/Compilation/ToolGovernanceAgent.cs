using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Puts the tool rules of an agent that names extensions (<see cref="ExtensionToolGovernance"/>) above the chat client
/// middleware the framework adds to the agent, so that the framework decides about approvals on the governed tools.
/// </summary>
/// <remarks>
/// <para>
/// The framework answers a request for approval by itself, without showing it to anyone, when the tool it sees under
/// that name asks for no approval. It sees the tools as the agent's chat client receives them: what a context
/// provider or the run options added, before any ring of the model pipeline. A rule added only below that point
/// hides the request and runs the tool on the next turn (measured). This agent sits directly around the compiled
/// agent, below every wrapper of the extensions, and adds the governance ring as the innermost
/// <see cref="ChatClientAgentRunOptions.ChatClientFactory"/>: it receives the tools after a function middleware has
/// wrapped them and hands them to the framework's middleware already governed.
/// </para>
/// <para>
/// A tool that a ring of the model pipeline adds is below this point; the same ring inside the pipeline governs it,
/// and the framework never answers for a tool it did not see.
/// </para>
/// <para>
/// The run options carry a mark (<see cref="ToolRulesRun"/>) that says the run came through here. A wrapper that takes
/// the inner agent out and runs it has no mark; the agent's last context provider then applies the rules itself
/// (<see cref="ToolGovernanceContextProvider"/>).
/// </para>
/// <para>
/// A run that completes here reports the declarations that matched none of its tools
/// (<see cref="ExtensionToolGovernance.ReportUnmatchedDeclarations"/>); a run that fails, is canceled or whose stream
/// the caller leaves reports nothing.
/// </para>
/// </remarks>
/// <param name="innerAgent">The compiled agent.</param>
/// <param name="governance">The tool rules of the agent.</param>
internal sealed class ToolGovernanceAgent(AIAgent innerAgent, ExtensionToolGovernance governance) : DelegatingAIAgent(innerAgent)
{
    /// <inheritdoc />
    protected override async Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var run = Governed(options, out var mark);
        var response = await base.RunCoreAsync(messages, session, run, cancellationToken).ConfigureAwait(false);
        governance.ReportUnmatchedDeclarations(mark);
        return response;
    }

    /// <inheritdoc />
    protected override IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var run = Governed(options, out var mark);
        var updates = base.RunCoreStreamingAsync(messages, session, run, cancellationToken);
        return governance.ReportsDeclarations ? ReportAtTheEnd(updates, mark, cancellationToken) : updates;
    }

    private async IAsyncEnumerable<AgentResponseUpdate> ReportAtTheEnd(
        IAsyncEnumerable<AgentResponseUpdate> updates,
        ToolRulesRun mark,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var update in updates.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            governance.ReportUnmatchedDeclarations(mark);
        }
    }

    // A chat client agent reads the factory only from its own options type; the members of any other options it
    // reads are the base ones, which are carried over.
    private ChatClientAgentRunOptions Governed(AgentRunOptions? options, out ToolRulesRun mark)
    {
        ChatClientAgentRunOptions run;

        if (options is ChatClientAgentRunOptions chat)
        {
            run = (ChatClientAgentRunOptions)chat.Clone();
        }
        else
        {
            run = new ChatClientAgentRunOptions
            {
                ResponseFormat = options?.ResponseFormat,
                AllowBackgroundResponses = options?.AllowBackgroundResponses,
                AdditionalProperties = options?.AdditionalProperties,
            };
#pragma warning disable MEAI001 // The continuation token is experimental; it is carried over, not read.
            run.ContinuationToken = options?.ContinuationToken;
#pragma warning restore MEAI001
        }

        run.AdditionalProperties = run.AdditionalProperties?.Clone() ?? new AdditionalPropertiesDictionary();
        mark = new ToolRulesRun(governance);
        run.AdditionalProperties[ToolRulesRun.PropertyName] = mark;

        var factory = run.ChatClientFactory;

        run.ChatClientFactory = client =>
        {
            var governed = new ToolGovernanceChatClient(client, governance, aboveFramework: true);
            return factory is null ? governed : factory(governed);
        };

        return run;
    }
}
