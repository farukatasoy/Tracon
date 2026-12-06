using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.VectorData;

namespace Tracon;

/// <summary>
/// Gives an agent the conversation memory of the user it is running for, and nobody else's.
/// </summary>
/// <remarks>
/// <para>
/// Wraps <see cref="ChatHistoryMemoryProvider"/>, which is <see langword="sealed"/> and keeps its scope
/// (tenant, agent, user, session) in the session state the first time it runs. That freeze is wrong here:
/// with session ownership off, two users can share a session id, and the first user's scope would
/// then read and write for the second. So the wrapper hands the inner provider NO session. The inner
/// provider builds its scope again on every call, from the run that is calling (<see cref="TraconRunContext"/>),
/// and keeps no state between calls.
/// </para>
/// <para>
/// Memory is off for a run that has no user or no session, and for a run of another tenant than the one the agent was
/// compiled for: the call goes through unchanged. A workflow's session has no record; its anchor is the root workflow run's
/// row, and a step below the workflow reads memory at once but writes only once that row is in the store, since session
/// delete and retention find the memory through it. The search scope is tenant, agent
/// and user, so a user is remembered across sessions; the write scope also carries the session, which is
/// what an erasure of the session deletes by.
/// </para>
/// <para>
/// What a run keeps is kept under its session, and a delete of the session, the retention policy and the erasure of a data
/// subject all begin at the session's record. The record is written when a run ends, after the memory, so a run whose own
/// write then fails (another request opened the same session first) would leave memory nothing can reach. The memory write
/// asks for the record first (<see cref="AgentSessionManager.EnsureRecordAsync"/>), and a refusal costs the run this one
/// memory and not its answer.
/// </para>
/// <para>
/// The search tool of <see cref="ConversationMemorySearch.OnDemand"/> is made by the inner provider and is not in the
/// tool registry, so the wrapper runs it through the tool chain (<see cref="BuiltInToolGovernance"/>) before the model
/// sees it. The inner provider makes a new function on every call, so the chain is built on every call too. A tool
/// the inner provider adds that the wrapper does not know is refused: it would run outside the chain. A transform given
/// at construction (a continuation's player) wraps the governed tool, so a continuation answers a search the interrupted
/// run recorded from the record.
/// </para>
/// </remarks>
// MAAI001: the context provider contexts are marked "evaluation purposes only" - the rationale is the
// same as in AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001
internal sealed class ConversationMemoryScopeProvider : AIContextProvider, IDisposable
{
    private readonly ChatHistoryMemoryProvider _inner;
    private readonly string _tenantId;
    private readonly string _agentName;
    private readonly ConversationMemorySearch _search;
    private readonly BuiltInToolGovernance? _governance;
    private readonly ILogger? _logger;
    private readonly IServiceProvider? _services;

    /// <summary>Creates the provider for one compiled agent.</summary>
    /// <param name="store">The vector store the host registered.</param>
    /// <param name="settings">The collection settings set with <c>UseConversationMemory</c>.</param>
    /// <param name="tenantId">The tenant the agent is compiled for.</param>
    /// <param name="agentName">The agent's name.</param>
    /// <param name="search">When the agent searches.</param>
    /// <param name="maxResults">The most records a search returns; <see langword="null"/> takes the framework's default.</param>
    /// <param name="governance">
    /// Runs the search tool through the tool chain. Required for <see cref="ConversationMemorySearch.OnDemand"/>,
    /// the only mode that has a tool; <see langword="null"/> is allowed otherwise.
    /// </param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="services">
    /// The services of the host, from which the provider reads the session manager that writes a session's record. When
    /// <see langword="null"/> memory is written without asking for the record, as it was.
    /// </param>
    /// <param name="toolTransform">
    /// The transform the compile applies to every server-side tool (a continuation's player), applied to the search tool
    /// after the chain. <see langword="null"/> for none.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="governance"/> is <see langword="null"/> for <see cref="ConversationMemorySearch.OnDemand"/>.</exception>
    public ConversationMemoryScopeProvider(
        VectorStore store,
        TraconConversationMemoryOptions settings,
        string tenantId,
        string agentName,
        ConversationMemorySearch search,
        int? maxResults,
        BuiltInToolGovernance? governance,
        ILoggerFactory? loggerFactory,
        IServiceProvider? services = null,
        Func<AIFunction, AIFunction>? toolTransform = null)
    {
        // A search tool with no chain to run through is not offered: the provider does not build.
        if (search == ConversationMemorySearch.OnDemand)
        {
            ArgumentNullException.ThrowIfNull(governance);
        }

        _tenantId = AmbientTenantScope.Normalize(tenantId);
        _agentName = agentName;
        _search = search;
        _governance = governance;
        _logger = loggerFactory?.CreateLogger<ConversationMemoryScopeProvider>();
        _services = services;
        ToolTransform = toolTransform;

        _inner = new ChatHistoryMemoryProvider(
            store,
            settings.CollectionName,
            settings.VectorDimensions,
            _ => new ChatHistoryMemoryProvider.State(
                CurrentScope(withSession: true) ?? throw new InvalidOperationException("Conversation memory was called outside a run with a user."),
                CurrentScope(withSession: false)),
            new ChatHistoryMemoryProviderOptions
            {
                SearchTime = search == ConversationMemorySearch.OnDemand
                    ? ChatHistoryMemoryProviderOptions.SearchBehavior.OnDemandFunctionCalling
                    : ChatHistoryMemoryProviderOptions.SearchBehavior.BeforeAIInvoke,
                MaxResults = maxResults,
                FunctionToolName = SearchToolName,
                FunctionToolDescription = "Searches what this user said to this agent in earlier conversations.",

                // What is stored is what a person and the agent said, as text. A tool result is large and can
                // carry data the user never saw; a message another context provider added (this one's own
                // memories included) would be stored back and grow on every turn.
                StorageInputRequestMessageFilter = static messages => messages.Where(static message =>
                    message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.External
                    && message.Role == ChatRole.User
                    && !string.IsNullOrWhiteSpace(message.Text)),
                StorageInputResponseMessageFilter = static messages => messages.Where(static message =>
                    message.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(message.Text)),
            },
            loggerFactory);
    }

    /// <summary>The name of the search tool of <see cref="ConversationMemorySearch.OnDemand"/>.</summary>
    public const string SearchToolName = "search_conversation_memory";

    /// <summary>Gets the transform applied to the search tool after the chain; <see langword="null"/> when there is none.</summary>
    internal Func<AIFunction, AIFunction>? ToolTransform { get; }

    /// <summary>Gets no state keys: the provider keeps nothing in the session.</summary>
    public override IReadOnlyList<string> StateKeys => [];

    /// <inheritdoc />
    protected override async ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        if (CurrentScope(withSession: true) is null)
        {
            return context.AIContext;
        }

        // The tools the caller has are read BEFORE the inner provider runs: a provider that changed the list it was
        // given in place would otherwise make its own tool look like one the caller already had.
        var before = _search == ConversationMemorySearch.OnDemand
            ? new AIContext { Tools = [.. context.AIContext.Tools ?? []] }
            : null;

        var provided = await _inner
            .InvokingAsync(new InvokingContext(context.Agent, session: null, context.AIContext), cancellationToken)
            .ConfigureAwait(false);

        return before is null
            ? provided
            : GovernAddedTools(before, provided, _governance!, ToolTransform);
    }

    /// <summary>
    /// Runs the tool the inner provider added through the tool chain, and refuses a tool it does not know.
    /// </summary>
    /// <param name="before">The context the inner provider was given.</param>
    /// <param name="after">The context the inner provider returned; its tools are replaced.</param>
    /// <param name="governance">Runs a tool through the tool chain.</param>
    /// <param name="toolTransform">
    /// Applied to the governed search tool, outside the chain; <see langword="null"/> for none. The inner provider makes a
    /// new tool on every call, so the transform is applied on every call too.
    /// </param>
    /// <returns><paramref name="after"/>, with the search tool wrapped.</returns>
    /// <exception cref="InvalidOperationException">
    /// The inner provider added a tool that is not <see cref="SearchToolName"/>. It would reach the model outside the
    /// tool chain (no authorization handler, no budget gate, no timeout), so the run stops instead of offering it.
    /// </exception>
    internal static AIContext GovernAddedTools(
        AIContext before,
        AIContext after,
        BuiltInToolGovernance governance,
        Func<AIFunction, AIFunction>? toolTransform = null)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(governance);

        if (after.Tools is null)
        {
            return after;
        }

        // The tools the caller already had are the framework's and the host's; they keep their identity. A tool
        // that is not among them was added by the inner provider.
        var known = new HashSet<AITool>(before.Tools ?? [], ReferenceEqualityComparer.Instance);
        var tools = new List<AITool>();

        foreach (var tool in after.Tools)
        {
            if (known.Contains(tool))
            {
                tools.Add(tool);

                continue;
            }

            if (tool is not AIFunction { Name: SearchToolName } search)
            {
                throw new InvalidOperationException(
                    $"Conversation memory added the tool '{tool.Name}', which Tracon does not know. It would run outside the tool " +
                    $"chain, so it is not offered. Tracon runs only '{SearchToolName}' through the chain; update Tracon with the framework.");
            }

            var governed = governance.Govern(search, ToolEffect.External, requiresApproval: false);

            tools.Add(toolTransform is not null && governed is AIFunction invocable ? toolTransform(invocable) : governed);
        }

        after.Tools = tools;

        return after;
    }

    /// <inheritdoc />
    protected override async ValueTask InvokedCoreAsync(InvokedContext context, CancellationToken cancellationToken = default)
    {
        if (context.InvokeException is not null || context.ResponseMessages is null || CurrentScope(withSession: true) is null)
        {
            return;
        }

        // A workflow's session has no record; what is kept under its id is found again through the root workflow run's row.
        // Before that row is in the store nothing could find the memory, so it is not written (it is still read: the search
        // names no session).
        if (TraconRunContext.Current is { SessionCanKeepContent: false })
        {
            return;
        }

        if (!await EnsureSessionRecordAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await _inner
            .InvokedAsync(new InvokedContext(context.Agent, session: null, context.RequestMessages, context.ResponseMessages), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _inner.Dispose();

    /// <summary>Gives the session of the running run its record before memory is kept under its identity.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the record exists or there is nothing to ask for (a restored session, a run with no session of
    /// its own to write); <see langword="false"/> when the record was refused and the memory is not written.
    /// </returns>
    /// <remarks>
    /// A refusal is that another request opened the same session first, or that ownership is on and no user can own it. The run's
    /// own save meets the same refusal a moment later, so the run is not failed here: it loses this one memory.
    /// </remarks>
    private async ValueTask<bool> EnsureSessionRecordAsync(CancellationToken cancellationToken)
    {
        if (TraconRunContext.Current?.RecordSession is not { } session
            || _services?.GetService(typeof(AgentSessionManager)) is not AgentSessionManager sessions)
        {
            return true;
        }

        try
        {
            await sessions.EnsureRecordAsync(session, cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (Exception exception) when (exception is TraconSessionConflictException or TraconSessionOwnerRequiredException)
        {
            if (_logger is not null && _logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(
                    exception,
                    "Conversation memory of agent {Agent} was not written: the record of the session could not be written first.",
                    _agentName);
            }

            return false;
        }
    }

    /// <summary>Reads the scope of the run that is calling.</summary>
    /// <param name="withSession">Whether the scope names the session: the write scope does, the search scope does not.</param>
    /// <returns>The scope, or <see langword="null"/> when this run has no memory.</returns>
    private ChatHistoryMemoryProviderScope? CurrentScope(bool withSession)
    {
        var run = TraconRunContext.Current;

        if (run is not { UserId: { Length: > 0 } userId, SessionId: { Length: > 0 } sessionId })
        {
            return null;
        }

        // The compiled agent is tenant-specific and is cached per tenant; this guards a compiler that
        // was handed to a second tenant by hand (the synchronous Compile path resolves no tenant).
        if (run.TenantId is { } runTenant && !string.Equals(AmbientTenantScope.Normalize(runTenant), _tenantId, StringComparison.Ordinal))
        {
            if (_logger is not null && _logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(
                    "Conversation memory of agent {Agent} skipped: the run belongs to another tenant than the agent was compiled for.",
                    _agentName);
            }

            return null;
        }

        return new ChatHistoryMemoryProviderScope
        {
            ApplicationId = _tenantId,
            AgentId = _agentName,
            UserId = userId,
            SessionId = withSession ? sessionId : null,
        };
    }
}
#pragma warning restore MAAI001
