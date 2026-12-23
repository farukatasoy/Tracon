using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// The tool rules of one compiled agent that names extensions: which tools of a model request already run under
/// Tracon's rules, and how the others are put into the tool chain.
/// </summary>
/// <remarks>
/// <para>
/// A tool of a request is left as it is when it has no server-side body (a hosted tool, a client-side declaration),
/// when it carries Tracon's tool chain, when it is the tool of a sub-agent (its own wrapper holds the depth, budget,
/// tenant and wait limits) and when it is a tool of a framework feature the definition turns on. Every other function
/// is wrapped in the chain, with what the extension declared for its name or with the defaults.
/// </para>
/// <para>
/// The answer is about the outermost object, because that is the body the loop calls. A function around a governed
/// tool is somebody's own code and is governed itself, even when it keeps the tool's name. Only a wrapper that the
/// framework or Tracon puts around a tool on its own is looked through: the framework's function middleware and its
/// other wrappers, the approval marker, and the ledger a fallback chain keeps.
/// </para>
/// <para>
/// A framework tool is recognised by two facts together: the definition turns the feature on, so its name is in the
/// list the compiler computed, and the function's method belongs to the framework's assembly. An extension's own tool
/// with such a name is therefore governed, and then collides with the framework's.
/// </para>
/// <para>
/// The rules are applied in three places that share one instance: above the framework's chat client middleware
/// (<see cref="ToolGovernanceAgent"/>), inside the model pipeline for what a chat client ring adds
/// (<see cref="ToolGovernanceChatClient"/>), and as the agent's last context provider for a run that skipped the first
/// of the three (<see cref="ToolGovernanceContextProvider"/>). One instance serves every run of the compiled agent, so
/// it holds no run state: the chain reads the tenant, the user and the run at the call, and the names a run offered are
/// kept on the run's mark (<see cref="ToolRulesRun"/>). A function instance is wrapped once; a provider that makes a new
/// instance on every call has each one wrapped again, and the wrapper is collected with it.
/// </para>
/// <para>
/// The first completed run of each compiled agent also reports the declarations that matched no tool
/// (<see cref="ReportUnmatchedDeclarations"/>).
/// </para>
/// </remarks>
internal sealed class ExtensionToolGovernance
{
    private static readonly ExtensionToolOptions Undeclared = new();

#pragma warning disable MAAI001 // The framework's provider types are "evaluation purposes only"; only their assembly is read.
    private static readonly Assembly[] FrameworkAssemblies =
    [
        typeof(AIAgent).Assembly,
        typeof(TodoProvider).Assembly,
        typeof(AgentModeProvider).Assembly,
        typeof(FileMemoryProvider).Assembly,
        typeof(AgentSkillsProvider).Assembly,
        typeof(BackgroundAgentsProvider).Assembly,
    ];
#pragma warning restore MAAI001

    private readonly string _agentName;
    private readonly BuiltInToolGovernance? _governance;
    private readonly IReadOnlyDictionary<string, ExtensionToolOptions> _declarations;
    private readonly IReadOnlyDictionary<string, string> _describedBy;
    private readonly ILogger? _logger;
    private int _declarationsChecked;
    private readonly HashSet<string> _frameworkToolNames;
    private readonly bool _harness;
    private readonly ConditionalWeakTable<AIFunction, AIFunction> _wrapped = [];

    /// <summary>Creates the rules of one compiled agent.</summary>
    /// <param name="agentName">The agent's name, for the error.</param>
    /// <param name="governance">
    /// The tool chain, or <see langword="null"/> when the services it needs are not registered; a tool that needs it then
    /// fails the request.
    /// </param>
    /// <param name="declarations">What the extensions declared about their tools, by name.</param>
    /// <param name="frameworkToolNames">The names of the tools of the framework features the definition turns on.</param>
    /// <param name="harness">Whether the agent is a harness agent, which builds a tool-call loop of its own.</param>
    /// <param name="describedBy">The extension that declared each name of <paramref name="declarations"/>.</param>
    /// <param name="logger">The logger unmatched declarations are reported to.</param>
    public ExtensionToolGovernance(
        string agentName,
        BuiltInToolGovernance? governance,
        IReadOnlyDictionary<string, ExtensionToolOptions> declarations,
        IEnumerable<string> frameworkToolNames,
        bool harness = false,
        IReadOnlyDictionary<string, string>? describedBy = null,
        ILogger? logger = null)
    {
        _agentName = agentName;
        _describedBy = describedBy ?? new Dictionary<string, string>(StringComparer.Ordinal);
        _logger = logger;
        _governance = governance;
        _declarations = declarations;
        _frameworkToolNames = new HashSet<string>(frameworkToolNames, StringComparer.Ordinal);
        _harness = harness;
    }

    /// <summary>Gets a value that tells whether a run has declarations left to report on.</summary>
    public bool ReportsDeclarations => _declarations.Count > 0 && _logger is not null && Volatile.Read(ref _declarationsChecked) == 0;

    /// <summary>
    /// Logs, once per compiled agent, the declarations that no extension tool of a completed run matched. A declaration
    /// is matched by name, so a misspelled one leaves the real tool with the defaults. An agent compiled for every run
    /// (parameter values, a tenant's own provider key) has an instance of these rules per run and logs per run.
    /// </summary>
    /// <param name="run">The mark of a run that completed.</param>
    /// <remarks>
    /// A run that made no model request through these rules says nothing about the tools, so the next run is judged
    /// instead. It warns and does not refuse: the tools a provider offers can change from one call to the next.
    /// </remarks>
    public void ReportUnmatchedDeclarations(ToolRulesRun run)
    {
        ArgumentNullException.ThrowIfNull(run);

        if (!ReportsDeclarations || run.ExtensionToolsOffered is not { } offered)
        {
            return;
        }

        var unmatched = _declarations.Keys
            .Where(name => !offered.ContainsKey(name))
            .Order(StringComparer.Ordinal)
            .Select(name => $"'{name}' (extension '{_describedBy.GetValueOrDefault(name)}')")
            .ToList();

        // The claim is one atomic step: two runs that end at the same time both get here, and one of them reports.
        if (Interlocked.Exchange(ref _declarationsChecked, 1) != 0 || unmatched.Count == 0)
        {
            return;
        }

        var seen = offered.Keys.Order(StringComparer.Ordinal).Select(static name => $"'{name}'").ToList();

        _logger!.LogWarning(
            "Agent '{Agent}': no tool of its agent extensions matched the DescribeTool declaration(s) {Declarations} in the " +
            "first completed run of this compiled agent. Extension tools that run offered: {Offered}. A declaration is matched " +
            "by the exact name; a tool under another name runs as External, with no approval and the installation's limits. " +
            "Ignore this when the tool is only offered in some runs. This is logged once per compiled agent; an agent that is " +
            "compiled for every run, such as one run with parameter values, logs it on every run.",
            _agentName,
            string.Join(", ", unmatched),
            seen.Count == 0 ? "none" : string.Join(", ", seen));
    }

    /// <summary>Puts every tool of a request that needs it into the tool chain.</summary>
    /// <param name="options">The options of the model request.</param>
    /// <returns><paramref name="options"/> itself when no tool changes; otherwise a copy with the governed list.</returns>
    /// <exception cref="TraconException">A tool to govern has the name of another tool of the request.</exception>
    public ChatOptions? Apply(ChatOptions? options) => Apply(options, refuseApprovals: false);

    /// <summary>
    /// Applies the rules above the framework's chat client middleware, and notes the tools the framework's own loop will
    /// see for the ring inside the pipeline.
    /// </summary>
    /// <param name="options">The options of the request, before the framework's middleware.</param>
    /// <returns>The governed options.</returns>
    public ChatOptions? ApplyAboveFramework(ChatOptions? options)
    {
        var governed = Apply(options);

        if (ToolRulesRun.Of(governed?.AdditionalProperties, this) is { } run)
        {
            Note(run, options, governed);
            run.ToolsAboveThePipeline = governed!.Tools?.OfType<AIFunction>().Select(static tool => tool.Name).ToHashSet(StringComparer.Ordinal)
                ?? new HashSet<string>(StringComparer.Ordinal);
        }

        return governed;
    }

    /// <summary>
    /// Applies the rules inside the model pipeline, above the tool-call loop, and removes the run's mark from the request.
    /// </summary>
    /// <param name="options">The options of the request.</param>
    /// <returns>The governed options.</returns>
    /// <remarks>
    /// A tool this ring governs was not there above the framework's middleware. When no ring above it ran (an inner agent
    /// taken out of the configured one and run on its own), the framework could answer an approval request for it by
    /// itself, so a tool that needs approval is refused instead. The loop of a harness agent answers approvals with its
    /// own list, so in such a run every tool that needs approval and that the loop was not given is refused, also one
    /// that already runs under the chain.
    /// </remarks>
    /// <exception cref="TraconException">
    /// A tool to govern has the name of another tool of the request, or a harness agent is offered a tool that needs
    /// approval and that its own loop does not know.
    /// </exception>
    public ChatOptions? ApplyInPipeline(ChatOptions? options)
    {
        // A chat client ring can give the request new additional properties; the run's own options still hold the mark.
        var run = ToolRulesRun.Of(options?.AdditionalProperties, this)
            ?? ToolRulesRun.Of(AIAgent.CurrentRunContext?.RunOptions?.AdditionalProperties, this);

        if (options?.AdditionalProperties?.ContainsKey(ToolRulesRun.PropertyName) == true)
        {
            options = options.Clone();
            options.AdditionalProperties!.Remove(ToolRulesRun.PropertyName);

            if (options.AdditionalProperties.Count == 0)
            {
                options.AdditionalProperties = null;
            }
        }

        var above = run?.ToolsAboveThePipeline;
        var governed = Apply(options, refuseApprovals: above is null);

        if (run is not null)
        {
            Note(run, options, governed);
        }

        if (!_harness)
        {
            return governed;
        }

        if (above is null)
        {
            return RefuseApprovalsOutsideTheHarnessLoop(governed);
        }

        ThrowOnApprovalTheHarnessCannotAnswer(governed?.Tools, above);
        return governed;
    }

    /// <summary>
    /// Puts the tools an agent's context providers gave into the tool chain, in a run that skipped
    /// <see cref="ToolGovernanceAgent"/>.
    /// </summary>
    /// <param name="tools">The tools: the whole list the framework's loop is given.</param>
    /// <returns>The governed list; <paramref name="tools"/> itself when no tool changes.</returns>
    public IEnumerable<AITool> GovernProvided(IEnumerable<AITool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);

        var list = tools as IList<AITool> ?? [.. tools];
        var governed = Govern(list, refuseApprovals: false) ?? list;

        return _harness ? MarkApprovalsOfTheHarnessLoop(governed) : governed;
    }

    /// <summary>Tells whether a function already runs under Tracon's tool rules, or is one Tracon leaves as it is.</summary>
    /// <param name="function">A function of the request.</param>
    /// <returns><see langword="true"/> when the function needs no wrapping.</returns>
    public bool IsGoverned(AIFunction function)
    {
        var current = function;

        while (true)
        {
            switch (current)
            {
                case CallRecordingAIFunction or SubAgentToolFunction or RefusedToolFunction:
                    return true;
                case DelegatingAIFunction wrapper when IsTransparent(wrapper):
                    current = InnerFunctionOf(wrapper);
                    continue;
                case DelegatingAIFunction:
                    return false;
                default:
                    return IsFrameworkTool(current);
            }
        }
    }

    /// <summary>
    /// Runs a call of a tool-call loop, and refuses a function that never went through the rules: a tool that a tool
    /// added to the request while the loop was running.
    /// </summary>
    /// <param name="context">The loop's description of the call.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The function's result, or the text of the refusal.</returns>
    public ValueTask<object?> InvokeAsync(FunctionInvocationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (IsGoverned(context.Function))
        {
            return context.Function.InvokeAsync(context.Arguments, cancellationToken);
        }

        if (context.CallContent.CallId is { Length: > 0 } callId)
        {
            TraconRunContext.Current?.ToolAuthorization?.RecordDenied(callId);
        }

        return new ValueTask<object?>(
            $"The tool '{context.Function.Name}' was not run: it was added while the tool calls were running, " +
            "so the rules of this agent's tools were not applied to it.");
    }

    // The wrappers that call what they wrap and are put around a tool by the framework or by Tracon, not by an extension.
    // The framework's function middleware is one of them although its code can answer itself: that is what a middleware
    // is for, and the documentation says what it takes out of the chain.
    private static bool IsTransparent(DelegatingAIFunction wrapper)
        => wrapper is ApprovalRequiredAIFunction or RecordedToolPlayback.PlaybackFunction or HarnessLoopFunction
            || Array.IndexOf(FrameworkAssemblies, wrapper.GetType().Assembly) >= 0;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_InnerFunction")]
    private static extern AIFunction InnerFunctionOf(DelegatingAIFunction function);

    private static bool HasLayer<TLayer>(AIFunction function)
        where TLayer : AIFunction
        => function.GetService<TLayer>() is not null;

    private bool IsFrameworkTool(AIFunction function)
        => _frameworkToolNames.Contains(function.Name)
            && function.UnderlyingMethod?.DeclaringType?.Assembly is { } assembly
            && Array.IndexOf(FrameworkAssemblies, assembly) >= 0;

    // Keeps the names of the extension tools of one model request: the ones these rules had to wrap.
    private void Note(ToolRulesRun run, ChatOptions? offered, ChatOptions? governed)
    {
        if (!ReportsDeclarations)
        {
            return;
        }

        var names = run.NoteModelRequest();

        if (offered?.Tools is not { } before || governed?.Tools is not { } after || ReferenceEquals(before, after))
        {
            return;
        }

        for (var index = 0; index < before.Count; index++)
        {
            if (!ReferenceEquals(before[index], after[index]))
            {
                names.TryAdd(before[index].Name, 0);
            }
        }
    }

    private ChatOptions? Apply(ChatOptions? options, bool refuseApprovals)
    {
        if (options?.Tools is not { Count: > 0 } tools || Govern(tools, refuseApprovals) is not { } governed)
        {
            return options;
        }

        var copy = options.Clone();
        copy.Tools = governed;
        return copy;
    }

    // Null when every tool stays as it is.
    private List<AITool>? Govern(IList<AITool> tools, bool refuseApprovals)
    {
        List<AITool>? governed = null;

        for (var index = 0; index < tools.Count; index++)
        {
            if (tools[index] is AIFunction function && !IsGoverned(function))
            {
                governed ??= [.. tools];

                var wrapped = Wrap(function);
                governed[index] = refuseApprovals && wrapped.GetService<ApprovalRequiredAIFunction>() is not null
                    ? new RefusedToolFunction(function)
                    : wrapped;
            }
        }

        if (governed is not null)
        {
            ThrowOnSharedName(tools, governed);
        }

        return governed;
    }

    private AIFunction Wrap(AIFunction function) => _wrapped.GetValue(function, CreateGoverned);

    private AIFunction CreateGoverned(AIFunction function)
    {
        var governance = _governance ?? throw new TraconException(
            $"Agent '{_agentName}' cannot run the tool '{function.Name}' of an agent extension: the services of the tool " +
            "chain are not registered. Register Tracon with AddTracon.");

        var declared = _declarations.GetValueOrDefault(function.Name) ?? Undeclared;

        // An ApprovalRequiredAIFunction the tool already carries stays where it is and asks: the chain adds no second one.
        var addApproval = declared.RequiresApproval && function.GetService<ApprovalRequiredAIFunction>() is null;

        return (AIFunction)governance.Govern(function, declared.Effect, addApproval, declared.Timeout, declared.MaxOutputBytes);
    }

    // The framework's loop above a harness agent's pipeline answers an approval with its own tool list. A tool that only
    // the pipeline knows would come back as "not found" after a person approved it, so nobody is asked.
    private void ThrowOnApprovalTheHarnessCannotAnswer(IList<AITool>? tools, HashSet<string> above)
    {
        foreach (var tool in tools ?? [])
        {
            if (tool is AIFunction function
                && function.GetService<ApprovalRequiredAIFunction>() is not null
                && !above.Contains(function.Name))
            {
                throw new TraconException(
                    $"Agent '{_agentName}' is a harness agent and the tool '{function.Name}' needs approval, but a chat " +
                    "client ring added it inside the model pipeline. The harness loop answers approvals and does not know " +
                    "that tool, so an approved call could not run. Add the tool with a context provider instead.");
            }
        }
    }

    private static IList<AITool> MarkApprovalsOfTheHarnessLoop(IList<AITool> tools)
    {
        List<AITool>? marked = null;

        for (var index = 0; index < tools.Count; index++)
        {
            if (tools[index] is AIFunction function && function.GetService<ApprovalRequiredAIFunction>() is not null)
            {
                marked ??= [.. tools];
                marked[index] = new HarnessLoopFunction(function);
            }
        }

        return marked ?? tools;
    }

    // A run that skipped the ring above the framework's middleware: nobody knows what the harness loop was given but
    // the mark its tools carry.
    private static ChatOptions? RefuseApprovalsOutsideTheHarnessLoop(ChatOptions? options)
    {
        if (options?.Tools is not { Count: > 0 } tools)
        {
            return options;
        }

        List<AITool>? refused = null;

        for (var index = 0; index < tools.Count; index++)
        {
            if (tools[index] is AIFunction function
                && function.GetService<ApprovalRequiredAIFunction>() is not null
                && function.GetService<HarnessLoopFunction>() is null)
            {
                refused ??= [.. tools];
                refused[index] = new RefusedToolFunction(function);
            }
        }

        if (refused is null)
        {
            return options;
        }

        var copy = options.Clone();
        copy.Tools = refused;
        return copy;
    }

    // The name carries the approval rules and the tenant's tool policy, and the loop picks one of the two bodies by it.
    private void ThrowOnSharedName(IList<AITool> offered, List<AITool> governed)
    {
        for (var index = 0; index < offered.Count; index++)
        {
            if (ReferenceEquals(offered[index], governed[index]))
            {
                continue;
            }

            var name = offered[index].Name;

            for (var other = 0; other < offered.Count; other++)
            {
                if (ReferenceEquals(offered[other], governed[other])
                    && offered[other] is AIFunctionDeclaration kept
                    && string.Equals(kept.Name, name, StringComparison.Ordinal))
                {
                    var holder = kept is AIFunction function && !HasLayer<CallRecordingAIFunction>(function)
                        ? "a tool of Tracon's own features"
                        : "a tool registered in code";

                    throw new TraconException(
                        $"Agent '{_agentName}' offers two tools named '{name}': a tool of an agent extension and {holder}. " +
                        "The approval rules and the tenant's tool policy of that name cannot cover two bodies, so the " +
                        "request is refused. Rename the extension's tool.");
                }
            }
        }
    }
}
