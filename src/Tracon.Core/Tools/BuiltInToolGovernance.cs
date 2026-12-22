using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Runs a tool that Tracon or the framework adds to a run itself through the same tool chain as a tool
/// registered in code.
/// </summary>
/// <remarks>
/// <para>
/// A tool added while a run is built (the file tools of the session workspace, the knowledge search, the search of
/// the conversation memory, the on-demand file text search) is not in the tool registry, so it would run with none of the layers of
/// <see cref="ToolWrapperChain"/>: no authorization handler, no argument validation, no budget gate, no timeout, no
/// explained failure. This type applies the chain to such a tool with the same dependencies the registry uses, so a
/// layer added to the chain reaches these tools as well.
/// </para>
/// <para>
/// The tool stays out of <see cref="IToolRegistry"/>: it is bound while the agent is compiled and is not a catalog
/// tool. The authorization handler and the argument validator are still given a descriptor for it.
/// </para>
/// <para>
/// Approval is set here and not by the framework: the framework's own approval wrapper is turned off for the
/// workspace tools, so the order of the layers is the order of every other tool (approval inside the timeout,
/// next to the tool).
/// </para>
/// </remarks>
internal sealed class BuiltInToolGovernance
{
    private readonly IToolAuthorizationHandler _authorizationHandler;
    private readonly TenantToolPolicyGate _policyGate;
    private readonly ToolApprovalPolicyRegistry _approvalPolicies;
    private readonly IToolArgumentsValidator _validator;
    private readonly IOptionsMonitor<TraconOptions> _options;
    private readonly IRunAttributionContext? _attribution;
    private readonly ILogger<AuthorizingAIFunction> _authorizingLogger;
    private readonly ILogger<TimeoutAIFunction> _timeoutLogger;
    private readonly ILogger<ValidatingAIFunction> _validatingLogger;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the governance with the dependencies of the tool chain.</summary>
    /// <param name="authorizationHandler">The authorization policy applied before every server-side call.</param>
    /// <param name="policyGate">The tenant tool policy applied before <paramref name="authorizationHandler"/>.</param>
    /// <param name="approvalPolicies">The code-defined approval policies; a tool whose name has one asks for approval.</param>
    /// <param name="validator">The argument validation policy applied before every server-side call.</param>
    /// <param name="options">Supplies the installation's default tool timeout and output limit.</param>
    /// <param name="attribution">The run attribution context, or <see langword="null"/> when none is registered.</param>
    /// <param name="authorizingLogger">The logger passed to every authorizing layer.</param>
    /// <param name="timeoutLogger">The logger passed to every timeout layer.</param>
    /// <param name="validatingLogger">The logger passed to every validating layer.</param>
    /// <param name="timeProvider">The time source of every tool timeout; the system's when omitted.</param>
    public BuiltInToolGovernance(
        IToolAuthorizationHandler authorizationHandler,
        TenantToolPolicyGate policyGate,
        ToolApprovalPolicyRegistry approvalPolicies,
        IToolArgumentsValidator validator,
        IOptionsMonitor<TraconOptions> options,
        IRunAttributionContext? attribution,
        ILogger<AuthorizingAIFunction> authorizingLogger,
        ILogger<TimeoutAIFunction> timeoutLogger,
        ILogger<ValidatingAIFunction> validatingLogger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(authorizationHandler);
        ArgumentNullException.ThrowIfNull(policyGate);
        ArgumentNullException.ThrowIfNull(approvalPolicies);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(authorizingLogger);
        ArgumentNullException.ThrowIfNull(timeoutLogger);
        ArgumentNullException.ThrowIfNull(validatingLogger);

        _authorizationHandler = authorizationHandler;
        _policyGate = policyGate;
        _approvalPolicies = approvalPolicies;
        _validator = validator;
        _options = options;
        _attribution = attribution;
        _authorizingLogger = authorizingLogger;
        _timeoutLogger = timeoutLogger;
        _validatingLogger = validatingLogger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Builds the governance from the final service-provider state.</summary>
    /// <param name="provider">The root service provider.</param>
    /// <returns>The governance.</returns>
    internal static BuiltInToolGovernance Create(IServiceProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        return new BuiltInToolGovernance(
            provider.GetRequiredService<IToolAuthorizationHandler>(),
            provider.GetRequiredService<TenantToolPolicyGate>(),
            provider.GetRequiredService<ToolApprovalPolicyRegistry>(),
            provider.GetRequiredService<IToolArgumentsValidator>(),
            provider.GetRequiredService<IOptionsMonitor<TraconOptions>>(),
            provider.GetService<IRunAttributionContext>(),
            provider.GetRequiredService<ILogger<AuthorizingAIFunction>>(),
            provider.GetRequiredService<ILogger<TimeoutAIFunction>>(),
            provider.GetRequiredService<ILogger<ValidatingAIFunction>>(),
            provider.GetService<TimeProvider>());
    }

    /// <summary>Tells whether a name is one of the searches Tracon adds to a run, which only read.</summary>
    /// <param name="toolName">The name a tool call was recorded under.</param>
    /// <returns>
    /// <see langword="true"/> for the knowledge search, the search of the conversation memory and the file text search.
    /// Each returns what a store holds, so a call that ran once can run again without an effect to repeat. The first two
    /// send a query to the embedding provider and are <see cref="ToolEffect.External"/> because the query leaves the
    /// process, not because anything changes.
    /// </returns>
    /// <remarks>
    /// The workspace tools are not here: a write or a delete among them is an effect. The reconciler judges them by the
    /// effect the workspace gives them (<see cref="SessionWorkspaceProvider.EffectOf"/>), and a continuation plays a
    /// recorded one back instead of running it.
    /// </remarks>
    internal static bool IsRepeatableRead(string toolName)
        => string.Equals(toolName, VectorSearchToolFactory.ToolName, StringComparison.Ordinal)
        || string.Equals(toolName, ConversationMemoryScopeProvider.SearchToolName, StringComparison.Ordinal)
        || string.Equals(toolName, GovernedTextSearchProvider.SearchToolName, StringComparison.Ordinal);

    /// <summary>
    /// Runs the one tool a framework provider added to a run's context through the tool chain, and refuses any other.
    /// </summary>
    /// <param name="before">The context the provider was given.</param>
    /// <param name="after">The context the provider returned; its tools are replaced.</param>
    /// <param name="expectedName">The name of the only tool the provider may add.</param>
    /// <param name="feature">The feature, named in the error.</param>
    /// <param name="effect">The effect class of the tool.</param>
    /// <param name="toolTransform">
    /// Applied to the governed tool, outside the chain; <see langword="null"/> for none. A provider may make a new tool
    /// on every call, so the chain and the transform are applied on every call.
    /// </param>
    /// <returns><paramref name="after"/>, with the added tool wrapped.</returns>
    /// <exception cref="InvalidOperationException">
    /// The provider added another tool. It would reach the model outside the tool chain (no authorization handler, no
    /// budget gate, no timeout), so the run stops instead of offering it.
    /// </exception>
    internal AIContext GovernAddedTools(
        AIContext before,
        AIContext after,
        string expectedName,
        string feature,
        ToolEffect effect,
        Func<AIFunction, AIFunction>? toolTransform)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        if (after.Tools is null)
        {
            return after;
        }

        // The tools the caller already had are the framework's and the host's; they keep their identity. A tool
        // that is not among them was added by the provider.
        var known = new HashSet<AITool>(before.Tools ?? [], ReferenceEqualityComparer.Instance);
        var tools = new List<AITool>();

        foreach (var tool in after.Tools)
        {
            if (known.Contains(tool))
            {
                tools.Add(tool);

                continue;
            }

            if (tool is not AIFunction added || !string.Equals(added.Name, expectedName, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{feature} added the tool '{tool.Name}', which Tracon does not know. It would run outside the tool " +
                    $"chain, so it is not offered. Tracon runs only '{expectedName}' through the chain; update Tracon with the framework.");
            }

            var governed = Govern(added, effect, requiresApproval: false);

            tools.Add(toolTransform is not null && governed is AIFunction invocable ? toolTransform(invocable) : governed);
        }

        after.Tools = tools;

        return after;
    }

    /// <summary>Wraps a tool in the tool chain.</summary>
    /// <param name="function">
    /// The tool to wrap. An <see cref="ApprovalRequiredAIFunction"/> it already carries keeps asking for approval, and
    /// <paramref name="requiresApproval"/> is then <see langword="false"/> so that the chain adds no second one.
    /// </param>
    /// <param name="effect">The effect class the authorization handler and the run record see.</param>
    /// <param name="requiresApproval">Whether the chain holds the call for a person's approval.</param>
    /// <param name="timeout">The tool's timeout, or <see langword="null"/> for the installation's default.</param>
    /// <param name="maxOutputBytes">The tool's output limit, or <see langword="null"/> for the installation's default.</param>
    /// <returns>The wrapped tool.</returns>
    /// <exception cref="TraconException">The tool's name is not a valid tool name.</exception>
    internal AIFunctionDeclaration Govern(
        AIFunction function,
        ToolEffect effect,
        bool requiresApproval,
        TimeSpan? timeout = null,
        int? maxOutputBytes = null)
    {
        ArgumentNullException.ThrowIfNull(function);

        var registration = new TraconToolRegistration(function)
        {
            RequiresApproval = requiresApproval,
            Effect = effect,
            Timeout = timeout,
            MaxOutputBytes = maxOutputBytes,
        };

        var descriptor = new ToolDescriptor
        {
            Name = function.Name,
            Description = function.Description,
            JsonSchema = function.JsonSchema.ValueKind == System.Text.Json.JsonValueKind.Undefined
                ? null
                : function.JsonSchema.GetRawText(),
            RequiresApproval = requiresApproval
                || function.GetService<ApprovalRequiredAIFunction>() is not null
                || _approvalPolicies.Contains(function.Name),
            RunsOnClient = false,
            Effect = effect,
        };

        return ToolWrapperChain.Compose(
            registration,
            descriptor,
            _authorizationHandler,
            _policyGate,
            _approvalPolicies,
            _validator,
            _options.CurrentValue.Tools.DefaultTimeout,
            _options.CurrentValue.Tools.DefaultMaxOutputBytes,
            _attribution,
            _authorizingLogger,
            _timeoutLogger,
            _validatingLogger,
            _timeProvider);
    }
}
