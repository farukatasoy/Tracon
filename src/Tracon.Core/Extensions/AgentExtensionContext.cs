using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The agent an <see cref="IAgentExtension"/> is configuring: the definition, the
/// tenant, the one options object the compiler is about to build the agent from, and
/// the wrappers and chat client rings the extension adds.
/// </summary>
/// <remarks>
/// Exactly one of <see cref="ChatAgentOptions"/> and <see cref="HarnessAgentOptions"/>
/// is set. It is the one the agent's kind selects: a definition with
/// <see cref="AgentDefinition.Harness"/> is a harness agent. Change the options
/// object in place; do not keep it. The compiler reads it once after the last
/// extension has run.
/// </remarks>
public sealed class AgentExtensionContext
{
    private readonly List<Func<AIAgent, AIAgent>> _wrappers = [];
    private readonly List<(ChatClientSlot Slot, Func<IChatClient, IChatClient> Ring)> _rings = [];
    private readonly Dictionary<string, ExtensionToolOptions> _tools = new(StringComparer.Ordinal);

    internal AgentExtensionContext(
        AgentDefinition definition,
        string tenantId,
        IServiceProvider services,
        ChatClientAgentOptions? chatAgentOptions,
        HarnessAgentOptions? harnessAgentOptions)
    {
        Definition = definition;
        TenantId = tenantId;
        Services = services;
        ChatAgentOptions = chatAgentOptions;
        HarnessAgentOptions = harnessAgentOptions;
    }

    /// <summary>Gets the definition the agent is compiled from. Changing a copy of it has no effect.</summary>
    public AgentDefinition Definition { get; }

    /// <summary>Gets the tenant the agent is compiled for.</summary>
    public string TenantId { get; }

    /// <summary>
    /// Gets the application's root service provider. A scoped service is not available
    /// here: the compiled agent outlives the request that compiled it.
    /// </summary>
    public IServiceProvider Services { get; }

    /// <summary>
    /// Gets the options of a chat agent, or <see langword="null"/> when the agent is a
    /// harness agent.
    /// </summary>
    public ChatClientAgentOptions? ChatAgentOptions { get; }

    /// <summary>
    /// Gets the options of a harness agent, or <see langword="null"/> when the agent is a
    /// chat agent.
    /// </summary>
    // MAAI001: Microsoft.Agents.AI.HarnessAgentOptions members are marked "evaluation
    // purposes only". Naming the type here does not need the suppression; using its
    // members in the caller's own code does.
    public HarnessAgentOptions? HarnessAgentOptions { get; }

    /// <summary>
    /// Adds a wrapper that is put around the compiled agent. A Microsoft Agent
    /// Framework middleware (<c>AIAgentBuilder.Use</c>) belongs here.
    /// </summary>
    /// <param name="wrap">Receives the agent and returns the agent that replaces it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="wrap"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// A wrapper sits innermost: Tracon's own wrappers and the catalog's decorators (run
    /// recording, budget, tool approval) stay outside it. With several wrappers the
    /// first one added is the innermost.
    /// </para>
    /// <para>
    /// A wrapper is not checked. It sees what the model call sees and can change it;
    /// that is what a middleware is for. A tool that it passes to the agent in its run
    /// options runs through the tool chain, as every tool of an extension does (see
    /// <see cref="DescribeTool"/>). Run the agent the wrapper receives: a run of an inner agent
    /// taken out of it with <c>GetService</c> keeps the chain of the tools from context providers
    /// and run options, and refuses a tool that it cannot ask approval for.
    /// </para>
    /// <para>
    /// A function middleware is code inside a tool call. Around a tool of an extension it
    /// runs inside the chain, so a call that the chain refuses never reaches it. Around a
    /// tool registered in code it stands outside the chain and sees the call first. In both
    /// places a function that the middleware calls itself, in place of the tool it wraps,
    /// is the middleware's own code: the chain of that function does not run.
    /// </para>
    /// </remarks>
    public void Use(Func<AIAgent, AIAgent> wrap)
    {
        ArgumentNullException.ThrowIfNull(wrap);
        _wrappers.Add(wrap);
    }

    /// <summary>
    /// Adds a ring to the agent's model pipeline in the given slot. A
    /// <c>Microsoft.Extensions.AI</c> <see cref="DelegatingChatClient"/> belongs here, for
    /// example a client that the framework documents as one that sees every model call.
    /// </summary>
    /// <param name="slot">Where the ring sits in the pipeline.</param>
    /// <param name="ring">Receives the client below the ring and returns the ring.</param>
    /// <exception cref="ArgumentNullException"><paramref name="ring"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> is not a defined value.</exception>
    /// <remarks>
    /// <para>
    /// The agent keeps every Tracon ring around the one you add: the content guard, the run
    /// budget, the response cache and the <c>chat</c> span stay below it, and the circuit breaker,
    /// the fallback chain and error normalization stay above it. A fallback link that answers in
    /// place of the agent's model gets the same ring. The compaction summarizer and the judge of
    /// a loop criterion do not.
    /// </para>
    /// <para>
    /// With several rings in one slot the first one added is the innermost, as with
    /// <see cref="Use"/>. A ring is not checked. It sees what the model call sees and can
    /// change it. A tool that a <see cref="ChatClientSlot.Turn"/> ring adds to the request runs
    /// through the tool chain (see <see cref="DescribeTool"/>) and is in the fallback chain's
    /// ledger of completed calls, so its body does not run a second time when a fallback model
    /// asks for the same call. Send a changed copy of the options (<c>options.Clone()</c>), not a
    /// new object: new options drop what the pipeline put into the request, the ledger
    /// included. In a harness agent such a tool
    /// must not need approval: the harness loop does not know it, so the run fails before anyone
    /// is asked. The content guard still inspects
    /// the messages that it sends, a system message included. The guard does not inspect
    /// <c>ChatOptions.Instructions</c>, and the ring receives the response after the
    /// guard has inspected it.
    /// </para>
    /// <para>
    /// <paramref name="ring"/> runs each time the pipeline is built: when the agent is compiled,
    /// and when a fallback link is first used. Keep it cheap and keep state that belongs to one
    /// run out of it. Derive the ring from <see cref="DelegatingChatClient"/>: a
    /// <see cref="ChatClientSlot.Turn"/> ring that hides the tool-call loop below it from
    /// <see cref="IChatClient.GetService"/> fails the compilation.
    /// </para>
    /// <para>
    /// An exception that the ring throws while it serves a call is the host's own. It is not
    /// counted by the circuit breaker and not masked as a provider failure, as with a wrapper
    /// added by <see cref="Use"/>. A provider failure that passes up through the ring is still
    /// both.
    /// </para>
    /// <example>
    /// <code>
    /// builder.AddTracon()
    ///        .AddAgentExtension(
    ///            "model-call-log",
    ///            context => context.UseChatClient(
    ///                ChatClientSlot.ModelCall,
    ///                inner => new ModelCallLogChatClient(inner)));
    /// </code>
    /// </example>
    /// </remarks>
    public void UseChatClient(ChatClientSlot slot, Func<IChatClient, IChatClient> ring)
    {
        ArgumentNullException.ThrowIfNull(ring);

        if (slot is not (ChatClientSlot.ModelCall or ChatClientSlot.Turn))
        {
            throw new ArgumentOutOfRangeException(nameof(slot), slot, $"{slot} is not a {nameof(ChatClientSlot)} value.");
        }

        _rings.Add((slot, ring));
    }

    /// <summary>
    /// Declares how Tracon governs a tool that the extension brings into a run, by the tool's name.
    /// </summary>
    /// <param name="name">The name of the tool, as the model sees it.</param>
    /// <param name="options">The effect class, the approval requirement and the limits of the tool.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is empty or white space, or this context already describes a tool with that name.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A value of <paramref name="options"/> is not accepted: an effect class that is not defined, a timeout outside one
    /// millisecond to about 49 days, or an output limit that is too small to hold a shortened result.
    /// </exception>
    /// <remarks>
    /// <para>
    /// A tool that an extension brings into the tool-call loop runs through the same tool chain as a tool registered in
    /// code: the run budget, the tenant's tool policy, the authorization handler, the argument validator, the timeout,
    /// approval, output trimming and the call record. This holds for a tool a context provider adds, for a tool a
    /// <see cref="ChatClientSlot.Turn"/> ring adds and for a tool a wrapper passes in its run options. A tool that the
    /// extension does not describe gets the <see cref="ToolEffect.External"/> effect class, no approval requirement
    /// and the installation's limits. An approval policy registered for the name applies, as for any tool.
    /// </para>
    /// <para>
    /// A function of the extension around a registered tool or a framework tool is a tool of the extension, also when it
    /// keeps the name: it runs through the chain itself. The framework's function middleware is the exception (see
    /// <see cref="Use"/>).
    /// </para>
    /// <para>
    /// A declaration does not apply to a tool that is registered in code, to a hosted tool, or to a tool of a
    /// framework feature that the definition turns on (skills, the task list, the agent mode, file memory and
    /// background agents). The extension's tool must not use the name of such a tool, or of another tool that runs
    /// through the chain: a request with both fails.
    /// </para>
    /// <para>
    /// A declaration is matched by the exact name, so a misspelled one leaves the tool with the defaults. When the
    /// first completed run of a compiled agent offers no extension tool under a declared name, Tracon logs one warning
    /// per compilation that names the extension and the declared name. The run is not affected. A compiled agent is
    /// normally kept and reused, so the warning appears once; an agent that is compiled for every run, such as a run
    /// with parameter values or a run of a tenant that has its own provider key, logs it on every run. A tool that only
    /// some runs offer can cause the warning; its declaration still applies when it is offered.
    /// </para>
    /// <example>
    /// <code>
    /// builder.AddTracon()
    ///        .AddAgentExtension(
    ///            "order-tools",
    ///            context =>
    ///            {
    ///                // The context provider of this extension, not shown, adds the "cancel_order" tool.
    ///                context.DescribeTool(
    ///                    "cancel_order",
    ///                    new ExtensionToolOptions { Effect = ToolEffect.Destructive, RequiresApproval = true });
    ///            });
    /// </code>
    /// </example>
    /// </remarks>
    public void DescribeTool(string name, ExtensionToolOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(options);

        if (!Enum.IsDefined(options.Effect))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Effect, $"{options.Effect} is not a {nameof(ToolEffect)} value.");
        }

        if (options.Timeout is { } timeout && !TimerPeriod.IsValid(timeout))
        {
            throw new ArgumentOutOfRangeException(nameof(options), timeout, TimerPeriod.Failure(nameof(ExtensionToolOptions.Timeout), timeout));
        }

        if (options.MaxOutputBytes is { } maxOutputBytes && maxOutputBytes < TruncatingAIFunction.MinimumEnvelopeBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                maxOutputBytes,
                $"{nameof(ExtensionToolOptions.MaxOutputBytes)} must be at least {TruncatingAIFunction.MinimumEnvelopeBytes}.");
        }

        if (!_tools.TryAdd(name, options))
        {
            throw new ArgumentException($"The tool '{name}' is already described.", nameof(name));
        }
    }

    internal IReadOnlyList<Func<AIAgent, AIAgent>> Wrappers => _wrappers;

    internal IReadOnlyList<(ChatClientSlot Slot, Func<IChatClient, IChatClient> Ring)> Rings => _rings;

    internal IReadOnlyDictionary<string, ExtensionToolOptions> Tools => _tools;
}
