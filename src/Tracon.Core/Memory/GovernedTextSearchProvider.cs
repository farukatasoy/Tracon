using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// The on-demand file text search (<see cref="TextSearchTime.OnDemand"/>): the framework offers the search as a
/// tool, and this provider runs that tool through the tool chain before the model sees it.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="TextSearchProvider"/> is <see langword="sealed"/> and adds its tool to the run's context, outside the
/// tool registry: it would run with no authorization handler, no tenant tool policy, no budget gate, no timeout,
/// no output limit and no record of the call. The wrapper hands the inner provider the run's own session and
/// reports the inner provider's state keys; only the tool changes.
/// </para>
/// <para>
/// A transform given at construction (a continuation's player) wraps the governed tool, so a continuation
/// answers a search the interrupted run recorded from the record.
/// </para>
/// </remarks>
// MAAI001: the context provider contexts are marked "evaluation purposes only" - the rationale is the
// same as in AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001
internal sealed class GovernedTextSearchProvider : AIContextProvider
{
    /// <summary>The name of the search tool.</summary>
    public const string SearchToolName = "search_files";

    private readonly TextSearchProvider _inner;
    private readonly BuiltInToolGovernance _governance;

    /// <summary>Creates the provider for one compiled agent.</summary>
    /// <param name="search">Searches the agent's files.</param>
    /// <param name="citationsPrompt">
    /// The instruction that follows the results; <see langword="null"/> takes the framework's own.
    /// </param>
    /// <param name="governance">Runs the search tool through the tool chain.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="toolTransform">
    /// The transform the compile applies to every server-side tool, applied to the search tool after the chain;
    /// <see langword="null"/> for none.
    /// </param>
    public GovernedTextSearchProvider(
        Func<string, CancellationToken, Task<IEnumerable<TextSearchProvider.TextSearchResult>>> search,
        string? citationsPrompt,
        BuiltInToolGovernance governance,
        ILoggerFactory? loggerFactory,
        Func<AIFunction, AIFunction>? toolTransform = null)
    {
        ArgumentNullException.ThrowIfNull(search);
        ArgumentNullException.ThrowIfNull(governance);

        _governance = governance;
        ToolTransform = toolTransform;
        _inner = new TextSearchProvider(
            // An empty pattern matches every line, so a search for nothing would hand the model every file of the agent.
            (query, cancellationToken) => string.IsNullOrWhiteSpace(query)
                ? Task.FromResult<IEnumerable<TextSearchProvider.TextSearchResult>>(
                    [new() { Text = "The search has no words to search for. Call it again with the words to look for." }])
                : search(query, cancellationToken),
            new TextSearchProviderOptions
            {
                SearchTime = TextSearchProviderOptions.TextSearchBehavior.OnDemandFunctionCalling,
                FunctionToolName = SearchToolName,
                FunctionToolDescription = "Searches the files of this agent for information that helps answer the request.",
                CitationsPrompt = citationsPrompt,
            },
            loggerFactory);
    }

    /// <summary>Gets the transform applied to the search tool after the chain; <see langword="null"/> when there is none.</summary>
    internal Func<AIFunction, AIFunction>? ToolTransform { get; }

    /// <summary>Gets the state keys of the framework's provider, which this one wraps.</summary>
    public override IReadOnlyList<string> StateKeys => _inner.StateKeys;

    /// <inheritdoc />
    protected override async ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Read before the framework's provider runs: a provider that changed the list in place would otherwise
        // make its own tool look like one the caller already had.
        var before = new AIContext { Tools = [.. context.AIContext.Tools ?? []] };
        var provided = await _inner.InvokingAsync(context, cancellationToken).ConfigureAwait(false);

        // The search reads the agent's own files and sends nothing outside the process.
        return _governance.GovernAddedTools(before, provided, SearchToolName, "The file text search", ToolEffect.Read, ToolTransform);
    }

    /// <inheritdoc />
    protected override ValueTask InvokedCoreAsync(InvokedContext context, CancellationToken cancellationToken = default)
        => _inner.InvokedAsync(context, cancellationToken);
}
#pragma warning restore MAAI001
