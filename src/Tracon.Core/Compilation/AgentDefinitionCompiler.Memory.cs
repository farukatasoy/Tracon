using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Memory provider production: file memory, todo tracking, text search,
/// conversation memory, and semantic (vector) search.
/// </summary>
// MAAI001: Microsoft.Agents.AI.AgentFileStore and the memory provider types
// are marked "evaluation purposes only". Memory setup is kept in a single
// file; only this file is updated if MAF changes these APIs. Rationale:
#pragma warning disable MAAI001
public sealed partial class AgentDefinitionCompiler
{
    /// <summary>
    /// The minimum length a token must have for <see cref="BuildKeywordPattern"/>
    /// to count it as "meaningful" - excludes short filler words from the pattern.
    /// </summary>
    private const int MinKeywordLength = 3;

    /// <summary>The most records one conversation memory search may return (<see cref="MemorySettings.ConversationMemoryMaxResults"/>).</summary>
    internal const int MaxConversationMemoryResults = 20;

    /// <summary>Builds a list of <see cref="AIContextProvider"/> from a definition's memory settings.</summary>
    /// <param name="definition">The definition.</param>
    /// <param name="toolTransform">The transform the compile applies to every server-side tool; passed to the conversation memory.</param>
    private List<AIContextProvider> CreateMemoryProviders(AgentDefinition definition, Func<AIFunction, AIFunction>? toolTransform)
    {
        var memory = definition.Memory;

        if (memory is null)
        {
            return [];
        }

        var providers = new List<AIContextProvider>();

        if (memory.EnableFileMemory)
        {
            providers.Add(new FileMemoryProvider(RequireFileStore(definition), stateInitializer: null, options: null));
        }

        if (memory.EnableTodo)
        {
            providers.Add(new TodoProvider(new TodoProviderOptions()));
        }

        if (CreateTextSearchProvider(definition, toolTransform) is { } textSearch)
        {
            providers.Add(textSearch);
        }

        if (memory.EnableConversationMemory)
        {
            providers.Add(CreateConversationMemoryProvider(definition, memory, toolTransform));
        }

        return providers;
    }

    /// <summary>
    /// Builds the provider that gives the agent the conversation memory of the user it runs for
    /// (<see cref="MemorySettings.EnableConversationMemory"/>).
    /// </summary>
    /// <exception cref="TraconCompilationException">
    /// <c>UseConversationMemory</c> was not called, or no <c>VectorStore</c> is registered.
    /// </exception>
    private ConversationMemoryScopeProvider CreateConversationMemoryProvider(
        AgentDefinition definition,
        MemorySettings memory,
        Func<AIFunction, AIFunction>? toolTransform)
    {
        var settings = _context.ConversationMemoryOptions
            is { Value: { VectorDimensions: > 0 } configured }
            ? configured
            : throw new TraconCompilationException(
                $"Agent '{definition.Name}' wants conversation memory, but it is not set up: call " +
                "UseConversationMemory(options => options.VectorDimensions = ...) on the Tracon builder.")
            {
                AgentName = definition.Name,
            };

        var store = _context.VectorStore
            ?? throw new TraconCompilationException(
                $"Agent '{definition.Name}' wants conversation memory, but no Microsoft.Extensions.VectorData.VectorStore " +
                "is registered in the service collection.")
            {
                AgentName = definition.Name,
            };

        if (memory.ConversationMemoryMaxResults is { } maxResults and (< 1 or > MaxConversationMemoryResults))
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' sets ConversationMemoryMaxResults to {maxResults}; " +
                $"it must be between 1 and {MaxConversationMemoryResults}.")
            {
                AgentName = definition.Name,
            };
        }

        return new ConversationMemoryScopeProvider(
            store,
            settings,
            ResolveTenantId(definition),
            definition.Name,
            memory.ConversationMemorySearch,
            memory.ConversationMemoryMaxResults,
            memory.ConversationMemorySearch == ConversationMemorySearch.OnDemand
                ? RequireBuiltInToolGovernance(definition, "on-demand conversation memory")
                : null,
            _loggerFactory,
            _context.Provider,
            toolTransform);
    }

    /// <summary>Stops the compilation of an agent that carries more tools than <see cref="TraconToolOptions.MaxToolsPerAgent"/>.</summary>
    /// <param name="definition">The definition.</param>
    /// <param name="count">The tools the model would be sent: the selected ones, the vector search tool and the sub-agent tools.</param>
    /// <exception cref="TraconCompilationException">The agent carries too many tools.</exception>
    private void ThrowOnTooManyTools(AgentDefinition definition, int count)
    {
        if (count <= _maxToolsPerAgent)
        {
            return;
        }

        throw new TraconCompilationException(
            $"Agent '{definition.Name}' carries {count} tools, more than the {_maxToolsPerAgent} an agent may carry. " +
            "Every tool's definition goes into every model request, and some providers refuse a request with more than 128. " +
            "Select fewer tools, or raise the server's per-agent tool limit for a provider that accepts more.")
        {
            AgentName = definition.Name,
        };
    }

    /// <summary>
    /// Throws when the search tool of <see cref="TextSearchTime.OnDemand"/> would share its name with a tool the
    /// agent already has.
    /// </summary>
    /// <exception cref="TraconCompilationException">A tool of the agent is named <c>search_files</c>.</exception>
    private static void ThrowOnTextSearchToolConflict(AgentDefinition definition, List<AITool> tools)
    {
        if (definition.Memory is not { EnableTextSearch: true, TextSearchTime: TextSearchTime.OnDemand })
        {
            return;
        }

        if (tools.Any(static tool => string.Equals(tool.Name, GovernedTextSearchProvider.SearchToolName, StringComparison.Ordinal)))
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' has a tool named '{GovernedTextSearchProvider.SearchToolName}', which is the name " +
                "of the search tool of its on-demand text search. Rename the tool, or search before each turn.")
            {
                AgentName = definition.Name,
            };
        }
    }

    /// <summary>
    /// Throws when the search tool of <see cref="ConversationMemorySearch.OnDemand"/> would share its name with
    /// a tool the agent already has.
    /// </summary>
    /// <exception cref="TraconCompilationException">A tool of the agent is named <c>search_conversation_memory</c>.</exception>
    private static void ThrowOnConversationMemoryToolConflict(AgentDefinition definition, List<AITool> tools)
    {
        if (definition.Memory is not { EnableConversationMemory: true, ConversationMemorySearch: ConversationMemorySearch.OnDemand })
        {
            return;
        }

        if (tools.Any(static tool => string.Equals(tool.Name, ConversationMemoryScopeProvider.SearchToolName, StringComparison.Ordinal)))
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' has a tool named '{ConversationMemoryScopeProvider.SearchToolName}', which is the name " +
                "of the search tool of its on-demand conversation memory. Rename the tool, or search before each turn.")
            {
                AgentName = definition.Name,
            };
        }
    }

    private AIContextProvider? CreateTextSearchProvider(AgentDefinition definition, Func<AIFunction, AIFunction>? toolTransform)
    {
        if (definition.Memory is not { EnableTextSearch: true } memory)
        {
            return null;
        }

        var fileStore = RequireFileStore(definition);
        Task<IEnumerable<TextSearchProvider.TextSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
            => SearchFileStoreAsync(fileStore, query, cancellationToken);

        // On demand the search is a tool the framework adds, so it goes through the tool chain like any other, and what it
        // returns is a tool result. Before each turn it adds messages: reference material to the content guards, also
        // after history replays them.
        return memory.TextSearchTime == TextSearchTime.OnDemand
            ? new GovernedTextSearchProvider(
                SearchAsync,
                memory.TextSearchCitationsPrompt,
                RequireBuiltInToolGovernance(definition, "on-demand text search"),
                _loggerFactory,
                toolTransform)
            : new RetrievedContextProvider(new TextSearchProvider(
                SearchAsync,
                new TextSearchProviderOptions { CitationsPrompt = memory.TextSearchCitationsPrompt },
                _loggerFactory));
    }

    /// <summary>
    /// Adds the <c>search_knowledge</c> tool to <paramref name="tools"/> when
    /// <see cref="MemorySettings.EnableVectorSearch"/> is set.
    /// </summary>
    /// <exception cref="TraconCompilationException">
    /// Semantic search is requested but <see cref="IVectorSearchStore"/>, the
    /// embedding generator, or the tenant cannot be resolved, or the host asks for
    /// hybrid search from a store without keyword search.
    /// </exception>
    private void AddVectorSearchTool(AgentDefinition definition, List<AITool> tools)
    {
        if (definition.Memory is not { EnableVectorSearch: true } memory)
        {
            return;
        }

        if (_vectorSearchStore is null)
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' wants semantic search, but this host has no vector search store. " +
                "Turn on EnableKnowledge in UsePostgreSql() (the Tracon.PostgreSql package), call UseVectorDataKnowledgeStore() " +
                "with a registered VectorStore, or register your own IVectorSearchStore.")
            {
                AgentName = definition.Name,
            };
        }

        // An agent never searches by vector alone while the host asked for hybrid search.
        if (_knowledgeSearchMode == KnowledgeSearchMode.Hybrid && !_vectorSearchStore.SupportsKeywordSearch)
        {
            throw new TraconCompilationException($"Agent '{definition.Name}' wants semantic search. {KnowledgeSearchRefusal.Message}")
            {
                AgentName = definition.Name,
            };
        }

        if (_embeddingGenerator is null)
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' wants semantic search, but " +
                "IEmbeddingGenerator<string, Embedding<float>> is not registered.")
            {
                AgentName = definition.Name,
            };
        }

        var tenantId = _tenantContext?.TenantId ?? definition.TenantId
            ?? throw new TraconCompilationException(
                $"Agent '{definition.Name}' wants semantic search, but the tenant could not be resolved.")
            {
                AgentName = definition.Name,
            };

        var collection = memory.VectorCollection is { Length: > 0 } named ? named : definition.Name;

        // The registered check carries the policy and binding stores; a
        // compiler built without a container still applies the policy it was given
        // (it cannot build the tool without a container, though: see below).
        var access = _context.EmbeddingAccess
            ?? new EmbeddingProviderAccess(
                Microsoft.Extensions.Options.Options.Create(new TraconKnowledgeOptions()),
                _embeddingGenerator,
                _tenantEgressPolicies);

        // The registered meter prices the embedding for a budget that measures cost; a compiler built without a
        // container counts the tokens and prices nothing.
        var usageMeter = _context.EmbeddingUsage ?? new EmbeddingUsageMeter(access);

        // The search sends the tenant's query to the embedding provider, so it runs through the tool chain
        // like every other tool: the authorization handler, the argument validator, the budget gate and the timeout
        // decide before the query leaves the process. The effect is External for the same reason.
        var governance = RequireBuiltInToolGovernance(definition, "semantic search");

        tools.Add(governance.Govern(
            VectorSearchToolFactory.Create(
                _vectorSearchStore, _embeddingGenerator, tenantId, collection, _knowledgeMaxResults, _knowledgeSearchMode, access, usageMeter),
            ToolEffect.External,
            requiresApproval: false));
    }

    /// <summary>Gets the service that runs a tool Tracon adds to a run through the tool chain.</summary>
    /// <param name="definition">The definition that needs the tool.</param>
    /// <param name="feature">What the definition asked for, named in the error.</param>
    /// <returns>The governance.</returns>
    /// <exception cref="TraconCompilationException">
    /// The compiler has no service provider, or Tracon is not registered in it. A tool that cannot be put through the
    /// chain is not added without it: the chain is the rule that tools follow.
    /// </exception>
    private BuiltInToolGovernance RequireBuiltInToolGovernance(AgentDefinition definition, string feature)
        => _context.BuiltInToolGovernance
            ?? throw new TraconCompilationException(
                $"Agent '{definition.Name}' wants {feature}, but the services its tool needs are not registered. " +
                "Register Tracon with AddTracon.")
            {
                AgentName = definition.Name,
            };

    /// <remarks>
    /// Wraps with <see cref="TenantPrefixingAgentFileStore"/>: <see cref="_fileStore"/>
    /// is, by default, a SINGLE store shared process-wide. Without the wrapper,
    /// different tenants' file memory/text search would mix at the root "/"
    /// directory - a breach of tenant isolation.
    /// </remarks>
    private TenantPrefixingAgentFileStore RequireFileStore(AgentDefinition definition)
    {
        if (_fileStore is null)
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' wants a memory provider, but the file store is not registered.")
            {
                AgentName = definition.Name,
            };
        }

        var tenantId = _tenantContext?.TenantId ?? definition.TenantId
            ?? throw new TraconCompilationException(
                $"Agent '{definition.Name}' wants a memory provider, but the tenant could not be resolved.")
            {
                AgentName = definition.Name,
            };

        // 🚨 The session workspaces live in the directory "~workspace" below the tenant, next to
        // the directory of each agent. The file memory of an agent with that name would be the directory of
        // every workspace of the tenant, and it could read and write them all. Folded, because a disk that
        // ignores letter case or Unicode form opens that directory under such a spelling too.
        if (AgentFileMemoryPaths.IsReserved(definition.Name))
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' wants a memory provider, but a name that starts with '{SessionWorkspacePaths.RootName}', " +
                "in any letter case or Unicode form, is reserved for the session workspaces. Rename the agent.")
            {
                AgentName = definition.Name,
            };
        }

        // 🚨 The agent's name is one directory below the tenant. With a separator in it, the directory of
        // "support/v2" lies inside the one of "support", which then reads, searches and overwrites its files;
        // a trailing blank is dropped by a store that trims a path.
        if (!AgentFileMemoryPaths.IsOneSegment(definition.Name))
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' wants a memory provider, but its name holds a '/' or a '\\', or ends with a blank. " +
                "The name is the directory of its files, and such a directory is not the agent's alone. Rename the agent, or turn " +
                "off file memory and text search.")
            {
                AgentName = definition.Name,
            };
        }

        // 🚨 The agent name is part of the prefix as well (a defect): the
        // tenant boundary alone let one agent's private file be found by
        // another agent's text search inside the SAME tenant. The name is known
        // here, at compile time, and is already part of the CompiledAgentCache
        // key, so the boundary needs no ambient state.
        return new TenantPrefixingAgentFileStore(_fileStore, tenantId, definition.Name);
    }

    /// <summary>
    /// Maps <see cref="AgentFileStore.SearchAsync"/> results to
    /// <see cref="TextSearchProvider.TextSearchResult"/>.
    /// </summary>
    /// <remarks>
    /// Searches over whichever concrete <see cref="AgentFileStore"/> is
    /// registered (in-memory unless you register another); a persistent store
    /// falls through to persistent search with no code change here.
    /// </remarks>
    private static async Task<IEnumerable<TextSearchProvider.TextSearchResult>> SearchFileStoreAsync(
        AgentFileStore fileStore,
        string query,
        CancellationToken cancellationToken)
    {
        var matches = await fileStore
            .SearchAsync("/", regexPattern: BuildKeywordPattern(query), globPattern: null, recursive: true, cancellationToken)
            .ConfigureAwait(false);

        return matches.Select(static match => new TextSearchProvider.TextSearchResult
        {
            Text = match.Snippet,
            SourceName = match.FileName,
            SourceLink = match.FileName,
        });
    }

    /// <summary>
    /// Converts the natural-language query <see cref="TextSearchProvider"/>
    /// has the model write into a regex pattern as expected by
    /// <see cref="AgentFileStore.SearchAsync"/>.
    /// </summary>
    /// <remarks>
    /// <c>SearchAsync</c> expects a REGEX (via <c>~</c> in
    /// PostgreSQL, via <see cref="Regex"/> elsewhere), but
    /// <see cref="TextSearchProvider"/> has the model write a natural-language
    /// query (e.g. "is there a record about FILE-7841?"). Running this raw
    /// text as-is as a regex almost never matches (spaces and punctuation
    /// impose narrow constraints in regex terms) - instead, the query is split
    /// on whitespace into meaningful tokens (excluding short filler words),
    /// each is escaped and joined with "OR"; a line matches if it contains ANY
    /// of these tokens (e.g. "FILE-7841"). If zero tokens remain (the whole
    /// query consists of short words), the raw query is escaped and used
    /// as-is - this never makes the behavior worse than it is today.
    /// </remarks>
    private static string BuildKeywordPattern(string query)
    {
        var tokens = query
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(static token => token.Length >= MinKeywordLength)
            .Select(Regex.Escape)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return tokens.Length == 0 ? Regex.Escape(query) : string.Join('|', tokens);
    }
}
#pragma warning restore MAAI001
