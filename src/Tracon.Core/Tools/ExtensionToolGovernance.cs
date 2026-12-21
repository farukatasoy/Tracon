using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The tool rules of one compiled agent that names extensions: which tools of a model request already run under
/// Tracon's rules, and how the others are put into the tool chain.
/// </summary>
/// <remarks>
/// <para>
/// A tool of a request is left as it is when it has no server-side body (a hosted tool, a client-side declaration),
/// when it already carries Tracon's tool chain, when it is the tool of a sub-agent (its own wrapper holds the depth,
/// budget, tenant and wait limits) and when it is a tool of a framework feature the definition turns on. Every other
/// function is wrapped in the chain, with what the extension declared for its name or with the defaults.
/// </para>
/// <para>
/// A framework tool is recognised by two facts together: the definition turns the feature on, so its name is in the
/// list the compiler computed, and the function's method belongs to the framework's assembly. An extension's own tool
/// with such a name is therefore governed, and then collides with the framework's.
/// </para>
/// <para>
/// One instance serves every run of the compiled agent, so it holds no run state: the chain reads the tenant, the user
/// and the run at the call. A function instance is wrapped once; a provider that makes a new instance on every call
/// has each one wrapped again, and the wrapper is collected with it.
/// </para>
/// </remarks>
internal sealed class ExtensionToolGovernance
{
    private static readonly ExtensionToolOptions Undeclared = new();

#pragma warning disable MAAI001 // The framework's provider types are "evaluation purposes only"; only their assembly is read.
    private static readonly Assembly[] FrameworkAssemblies =
    [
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
    private readonly HashSet<string> _frameworkToolNames;
    private readonly ConditionalWeakTable<AIFunction, AIFunction> _wrapped = [];

    /// <summary>Creates the rules of one compiled agent.</summary>
    /// <param name="agentName">The agent's name, for the error.</param>
    /// <param name="governance">
    /// The tool chain, or <see langword="null"/> when the services it needs are not registered; a tool that needs it then
    /// fails the request.
    /// </param>
    /// <param name="declarations">What the extensions declared about their tools, by name.</param>
    /// <param name="frameworkToolNames">The names of the tools of the framework features the definition turns on.</param>
    public ExtensionToolGovernance(
        string agentName,
        BuiltInToolGovernance? governance,
        IReadOnlyDictionary<string, ExtensionToolOptions> declarations,
        IEnumerable<string> frameworkToolNames)
    {
        _agentName = agentName;
        _governance = governance;
        _declarations = declarations;
        _frameworkToolNames = new HashSet<string>(frameworkToolNames, StringComparer.Ordinal);
    }

    /// <summary>Puts every tool of a request that needs it into the tool chain.</summary>
    /// <param name="options">The options of the model request.</param>
    /// <returns><paramref name="options"/> itself when no tool changes; otherwise a copy with the governed list.</returns>
    /// <exception cref="TraconException">A tool to govern has the name of another tool of the request.</exception>
    public ChatOptions? Apply(ChatOptions? options)
    {
        if (options?.Tools is not { Count: > 0 } tools)
        {
            return options;
        }

        List<AITool>? governed = null;

        for (var index = 0; index < tools.Count; index++)
        {
            if (tools[index] is AIFunction function && !IsGoverned(function))
            {
                governed ??= [.. tools];
                governed[index] = Wrap(function);
            }
        }

        if (governed is null)
        {
            return options;
        }

        ThrowOnSharedName(tools, governed);

        var copy = options.Clone();
        copy.Tools = governed;
        return copy;
    }

    /// <summary>Tells whether a function already runs under Tracon's tool rules, or is one Tracon leaves as it is.</summary>
    /// <param name="function">A function of the request.</param>
    /// <returns><see langword="true"/> when the function needs no wrapping.</returns>
    public bool IsGoverned(AIFunction function)
        => HasLayer<CallRecordingAIFunction>(function)
            || HasLayer<SubAgentToolFunction>(function)
            || IsFrameworkTool(function);

    /// <summary>
    /// Runs a call of the tool-call loop, and refuses a function that never went through <see cref="Apply"/>: a tool that
    /// a tool added to the request while the loop was running.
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

    // The layer found through GetService must carry the function's own name: a wrapper that gives a chained tool
    // another name is a different tool, and the tenant's policy for that name must decide it.
    private static bool HasLayer<TLayer>(AIFunction function)
        where TLayer : AIFunction
        => function.GetService<TLayer>() is { } layer && string.Equals(layer.Name, function.Name, StringComparison.Ordinal);

    private bool IsFrameworkTool(AIFunction function)
        => _frameworkToolNames.Contains(function.Name)
            && function.UnderlyingMethod?.DeclaringType?.Assembly is { } assembly
            && Array.IndexOf(FrameworkAssemblies, assembly) >= 0;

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
