using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tracon;

// MAAI001: Microsoft.Agents.AI's loop API is marked "evaluation purposes only".
// The suppression covers the whole file because the file exists to translate
// Tracon's declarative settings into that API.
#pragma warning disable MAAI001

/// <summary>
/// Turns a definition's declarative <see cref="LoopSettings"/> into the
/// Microsoft Agent Framework loop the harness runs.
/// </summary>
/// <remarks>
/// <para>
/// Five criterion kinds are built in: <c>completionMarker</c>, <c>todoCompletion</c>,
/// <c>aiJudge</c> and <c>backgroundTaskCompletion</c> map directly onto MAF's own
/// evaluators, and <c>agentReview</c> is Tracon's (<see cref="AgentReviewLoopEvaluator"/>).
/// Every one of them takes DATA only. Any other kind name is looked up among the criteria registered in code with
/// <c>ITraconBuilder.AddLoopEvaluator(...)</c>; if it is not there either,
/// compilation fails. It is never ignored — a stop criterion that is silently
/// dropped is a loop with no stop criterion, which is the one failure this
/// whole surface exists to prevent.
/// </para>
/// <para>
/// This is the same split <see cref="EvalCheckRegistry"/> uses for eval checks,
/// and for the same reason: a definition can arrive from the management API, so
/// it may name behavior but never define it.
/// </para>
/// <para>
/// <strong>One rule set, two readers.</strong> <see cref="FindProblems"/> is the
/// only place a loop is judged; <see cref="Build"/> refuses with its list and the
/// validation report prints it entry by entry, with a code and a path each. The
/// mode names of <c>todoCompletion</c> are judged by <see cref="FindUnknownModes"/>, and
/// the provider a criterion reads by <see cref="FindUnavailableCriteria"/>,
/// instead: the report refuses them, and the compiler only warns, so that a stored
/// definition keeps running.
/// </para>
/// </remarks>
internal sealed class LoopEvaluatorRegistry
{
    /// <summary>The validation code of an empty <see cref="LoopSettings.Criteria"/> list.</summary>
    internal const string CriteriaEmptyCode = ValidationCodes.LoopCriteriaEmpty;

    /// <summary>The validation code of a <see cref="LoopSettings.MaxIterations"/> that is not positive.</summary>
    internal const string MaxIterationsInvalidCode = ValidationCodes.LoopMaxIterationsInvalid;

    /// <summary>The validation code of a <see cref="LoopOutcome"/> value that is not a member.</summary>
    internal const string OutcomeInvalidCode = ValidationCodes.LoopOutcomeInvalid;

    /// <summary>The validation code of a criterion without a <see cref="LoopCriterion.Kind"/>.</summary>
    internal const string CriterionKindMissingCode = ValidationCodes.LoopCriterionKindMissing;

    /// <summary>The validation code of a kind that is neither built in nor registered in code.</summary>
    internal const string CriterionUnknownCode = ValidationCodes.LoopCriterionUnknown;

    /// <summary>
    /// The validation code of a <c>todoCompletion</c> or <c>backgroundTaskCompletion</c> criterion on an agent without the
    /// provider it reads.
    /// </summary>
    internal const string CriterionUnavailableCode = ValidationCodes.LoopCriterionUnavailable;

    /// <summary>The validation code of a <c>todoCompletion</c> mode name the agent does not have.</summary>
    internal const string CriterionModeUnknownCode = ValidationCodes.LoopCriterionModeUnknown;

    /// <summary>The validation code of a <c>completionMarker</c> criterion without a marker.</summary>
    internal const string MarkerMissingCode = ValidationCodes.LoopMarkerMissing;

    /// <summary>The validation code of an <c>aiJudge</c> criterion without judge criteria.</summary>
    internal const string JudgeCriteriaMissingCode = ValidationCodes.LoopJudgeCriteriaMissing;

    /// <summary>The validation code of an <c>aiJudge</c> criterion on a host with no judge model.</summary>
    internal const string JudgeUnconfiguredCode = ValidationCodes.LoopJudgeUnconfigured;

    /// <summary>The validation code of an <c>agentReview</c> criterion without a reviewer agent.</summary>
    internal const string ReviewerMissingCode = ValidationCodes.LoopReviewerMissing;

    /// <summary>The validation code of an <c>agentReview</c> criterion whose reviewer is the agent itself.</summary>
    internal const string ReviewerSelfCode = ValidationCodes.LoopReviewerSelf;

    /// <summary>The validation code of an <c>agentReview</c> criterion with a reviewer version below 1.</summary>
    internal const string ReviewerVersionInvalidCode = ValidationCodes.LoopReviewerVersionInvalid;

    private const string CompletionMarkerKind = "completionMarker";
    private const string TodoCompletionKind = "todoCompletion";
    private const string AiJudgeKind = "aiJudge";
    private const string BackgroundTaskCompletionKind = "backgroundTaskCompletion";
    private const string AgentReviewKind = "agentReview";

    /// <summary>The modes Microsoft Agent Framework gives a harness agent whose definition names none.</summary>
    internal static readonly string[] FrameworkModeNames = ["plan", "execute"];

    private static readonly string[] BuiltInKinds =
    [
        CompletionMarkerKind,
        TodoCompletionKind,
        AiJudgeKind,
        BackgroundTaskCompletionKind,
        AgentReviewKind,
    ];

    /// <summary>Says whether <paramref name="kind"/> names the built-in <c>agentReview</c> criterion, whatever its casing.</summary>
    /// <param name="kind">The kind a definition names.</param>
    /// <returns><see langword="true"/> for <c>agentReview</c>.</returns>
    internal static bool IsAgentReview(string? kind)
        => string.Equals(kind, AgentReviewKind, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The built-in spelling of <paramref name="kind"/>, or <paramref name="kind"/>
    /// itself when no built-in matches.
    /// </summary>
    /// <remarks>
    /// Registration rejects a built-in name case-INSENSITIVELY, so matching it
    /// case-SENSITIVELY here left names such as "aijudge" unusable from both
    /// ends: they could not be registered and they could not be resolved. One
    /// comparer on both sides closes that dead name space.
    /// </remarks>
    private static string Canonical(string kind)
        => Array.Find(BuiltInKinds, builtIn => string.Equals(builtIn, kind, StringComparison.OrdinalIgnoreCase))
           ?? kind;

    private static string BuiltInDescription(string kind) => kind switch
    {
        CompletionMarkerKind => "Stops once the answer contains the marker text.",
        TodoCompletionKind => "Stops once the agent's todo list has no open item.",
        AiJudgeKind => "A judge model decides whether the answer meets the listed criteria. It calls the host's judge model on every iteration.",
        BackgroundTaskCompletionKind => "Stops once no background task is still running.",
        _ => "A reviewer agent from the catalog reads the draft and approves it or sends feedback. It runs as a child run of the loop's run and counts against the run tree's budget on every iteration.",
    };

    private readonly Dictionary<string, CustomCriterion> _custom;
    private readonly IModelProviderRegistry _models;
    private readonly ModelRunJudgeOptions? _judgeOptions;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly IServiceProvider _services;

    /// <summary>Creates a registry from the code-side registrations.</summary>
    /// <param name="registrations">The criteria registered with <c>AddLoopEvaluator</c>.</param>
    /// <param name="models">The provider registry the <c>aiJudge</c> criterion's model comes from.</param>
    /// <param name="judgeOptions">
    /// The judge binding configured with <c>AddModelRunJudge</c>. When
    /// <see langword="null"/> or unconfigured, an <c>aiJudge</c> criterion fails
    /// to compile instead of silently borrowing the agent's own model.
    /// </param>
    /// <param name="loggerFactory">The logger factory a failing criterion reports to.</param>
    /// <param name="services">
    /// The root service provider a registered criterion factory receives. When
    /// <see langword="null"/>, a factory receives a provider that resolves nothing.
    /// </param>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
    /// <exception cref="TraconException">
    /// The same kind name is registered more than once, or a registration shadows a
    /// built-in kind. Both are refused here, before any factory runs.
    /// </exception>
    public LoopEvaluatorRegistry(
        IEnumerable<TraconLoopEvaluatorRegistration> registrations,
        IModelProviderRegistry models,
        ModelRunJudgeOptions? judgeOptions = null,
        ILoggerFactory? loggerFactory = null,
        IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        ArgumentNullException.ThrowIfNull(models);

        _models = models;
        _judgeOptions = judgeOptions;
        _loggerFactory = loggerFactory;
        _services = services ?? NoServices.Instance;
        _custom = new Dictionary<string, CustomCriterion>(StringComparer.OrdinalIgnoreCase);

        foreach (var registration in registrations)
        {
            if (Array.Exists(BuiltInKinds, kind => string.Equals(kind, registration.Kind, StringComparison.OrdinalIgnoreCase)))
            {
                throw new TraconException(
                    $"The loop criterion kind '{registration.Kind}' is built in and cannot be replaced. " +
                    "Shadowing a built-in kind would make the same definition mean different things in " +
                    "two applications. Register the criterion under a name of your own.");
            }

            if (!_custom.TryAdd(registration.Kind, new CustomCriterion(registration)))
            {
                throw new TraconException(
                    $"Multiple loop criteria named '{registration.Kind}' have been registered. " +
                    "Criterion kind names must be unique.");
            }
        }

        var kinds = new List<LoopCriterionKindInfo>(BuiltInKinds.Length + _custom.Count);

        foreach (var builtIn in BuiltInKinds)
        {
            kinds.Add(new LoopCriterionKindInfo(builtIn, BuiltIn: true, BuiltInDescription(builtIn)));
        }

        foreach (var custom in _custom.Values.OrderBy(static custom => custom.Kind, StringComparer.OrdinalIgnoreCase))
        {
            kinds.Add(new LoopCriterionKindInfo(custom.Kind, BuiltIn: false, custom.Description));
        }

        Kinds = kinds;
    }

    /// <summary>
    /// Gets every kind a definition can name: the built-in kinds in their fixed
    /// order, then the kinds registered in code, ordered by name.
    /// </summary>
    /// <remarks>Reading it calls no registered factory.</remarks>
    public IReadOnlyList<LoopCriterionKindInfo> Kinds { get; }

    /// <summary>
    /// Gets the model an <c>aiJudge</c> criterion calls, or <see langword="null"/>
    /// when the host configured none and that criterion does not compile.
    /// </summary>
    public ModelBinding? JudgeModel => _judgeOptions?.Model;

    /// <summary>
    /// Finds every problem in <paramref name="loop"/> that stops it from
    /// compiling. <see cref="Build"/> refuses a loop with the same list, so the
    /// validation report and the compiler can never apply different rules.
    /// </summary>
    /// <param name="loop">The loop settings.</param>
    /// <param name="agentName">
    /// The name of the agent the loop belongs to. An <c>agentReview</c> criterion may not name it as
    /// its own reviewer; when <see langword="null"/>, that rule is not applied.
    /// </param>
    /// <returns>The problems, in the order of the settings; empty when there is none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="loop"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// It calls no registered factory: a kind registered in code counts as known
    /// whether or not its factory has run. A factory that fails reports at
    /// compilation, in <see cref="Build"/>. It reads no catalog either: whether the reviewer exists
    /// is the validator's catalog step, and the compiler finds out when it resolves the reviewer.
    /// </remarks>
    public IReadOnlyList<LoopSettingsProblem> FindProblems(LoopSettings loop, string? agentName = null)
    {
        ArgumentNullException.ThrowIfNull(loop);

        var problems = new List<LoopSettingsProblem>();

        if (loop.Criteria.Count == 0)
        {
            problems.Add(new LoopSettingsProblem(
                CriteriaEmptyCode,
                "harness.loop.criteria",
                $"{nameof(LoopSettings)}.{nameof(LoopSettings.Criteria)} is empty. A loop with no stop " +
                "criterion never decides that the work is finished; it only runs until the iteration " +
                "ceiling. Give it at least one criterion, or leave " +
                $"{nameof(HarnessSettings)}.{nameof(HarnessSettings.Loop)} null to turn the loop off."));
        }

        if (loop.MaxIterations is <= 0)
        {
            problems.Add(new LoopSettingsProblem(
                MaxIterationsInvalidCode,
                "harness.loop.maxIterations",
                $"{nameof(LoopSettings)}.{nameof(LoopSettings.MaxIterations)} must be greater than zero. " +
                $"Actual value: {loop.MaxIterations}."));
        }

        // AOT-safe generic form. A number that is not a member would otherwise act
        // like the default without a word, and the definition said something else.
        foreach (var (field, path, outcome) in new[]
                 {
                     (nameof(LoopSettings.OnExhausted), "harness.loop.onExhausted", loop.OnExhausted),
                     (nameof(LoopSettings.OnCriterionError), "harness.loop.onCriterionError", loop.OnCriterionError),
                 })
        {
            if (!Enum.IsDefined(outcome))
            {
                problems.Add(new LoopSettingsProblem(
                    OutcomeInvalidCode,
                    path,
                    $"{nameof(LoopSettings)}.{field} must be {nameof(LoopOutcome.ReturnLastResponse)} or " +
                    $"{nameof(LoopOutcome.FailRun)}. Actual value: {(int)outcome}."));
            }
        }

        for (var index = 0; index < loop.Criteria.Count; index++)
        {
            AddCriterionProblems(loop.Criteria[index], index, agentName, problems);
        }

        return problems;
    }

    /// <summary>
    /// The mode names the agent of <paramref name="definition"/> will have, as far as the definition alone says.
    /// </summary>
    /// <param name="definition">The definition. Its <c>Harness</c> must not be <see langword="null"/>.</param>
    /// <returns>
    /// The names; empty when the definition turns the mode provider off and names no extension that could add one;
    /// <see langword="null"/> when they are only known after the agent is built, because the definition names no modes and
    /// names an extension that may set them.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<string>? DeclaredModeNames(AgentDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var harness = definition.Harness
            ?? throw new ArgumentException("The definition carries no harness settings.", nameof(definition));

        if (harness.DisableAgentModeProvider)
        {
            // The harness builds no provider, and an extension may still add one of its own.
            return definition.ExtensionNames.Count > 0 ? null : [];
        }

        if (harness.Modes is { } modes)
        {
            // An empty list is refused as a mode list of its own, so it is not a set to judge the names against.
            return modes.Count == 0 ? null : [.. modes.OfType<AgentModeSettings>().Select(static mode => mode.Name)];
        }

        return definition.ExtensionNames.Count > 0 ? null : FrameworkModeNames;
    }

    /// <summary>
    /// Finds the mode names of the <c>todoCompletion</c> criteria that the agent does not have. Such a name
    /// stops no compilation, so these are not among <see cref="FindProblems"/>.
    /// </summary>
    /// <param name="loop">The loop settings.</param>
    /// <param name="modes">
    /// The names of the agent's modes, empty when it has no mode provider, or <see langword="null"/> when they
    /// are not known yet; only blank names are reported then.
    /// </param>
    /// <returns>One problem per name, in the order of the settings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="loop"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The names are compared with exact case, as the framework's mode provider and its criterion compare them.
    /// A name outside the set is never the current mode, so the criterion never asks for another iteration
    /// for it; without a mode provider the criterion cannot read a mode and fails on every iteration.
    /// </remarks>
    public static IReadOnlyList<LoopSettingsProblem> FindUnknownModes(LoopSettings loop, IReadOnlyList<string>? modes)
    {
        ArgumentNullException.ThrowIfNull(loop);

        var problems = new List<LoopSettingsProblem>();

        foreach (var (name, path) in TodoModeNames(loop))
        {
            if (!string.IsNullOrWhiteSpace(name) && (modes is null || modes.Contains(name, StringComparer.Ordinal)))
            {
                continue;
            }

            var reason = modes switch
            {
                { Count: 0 } =>
                    $"{nameof(HarnessSettings)}.{nameof(HarnessSettings.DisableAgentModeProvider)} turns the " +
                    "mode provider off, so the agent has no mode and the criterion fails on every iteration. " +
                    $"Remove '{nameof(LoopCriterion.Modes)}' or turn the mode provider on.",
                { } known =>
                    $"The agent's modes are {Quoted(known)}, and names are matched with exact case. Use one of " +
                    $"them, or leave '{nameof(LoopCriterion.Modes)}' empty to apply the criterion in every mode.",
                null => "A mode name cannot be blank.",
            };

            problems.Add(new LoopSettingsProblem(
                CriterionModeUnknownCode,
                path,
                $"The '{TodoCompletionKind}' loop criterion names the mode '{name}', which the agent does not have. {reason}"));
        }

        return problems;
    }

    /// <summary>
    /// Finds the <c>todoCompletion</c> and <c>backgroundTaskCompletion</c> criteria that read a provider the agent does not
    /// have. The framework's criterion throws on every iteration then, and the loop stops after its first answer. Such a
    /// criterion stops no compilation, so these are not among <see cref="FindProblems"/>.
    /// </summary>
    /// <param name="loop">The loop settings.</param>
    /// <param name="hasTodo">Whether the agent has a todo provider.</param>
    /// <param name="hasBackgroundTasks">Whether the agent has a provider that runs its callable agents in the background.</param>
    /// <param name="extensionMayAdd">
    /// Whether the agent is not built yet and names an extension that may add the missing provider.
    /// </param>
    /// <returns>One problem per criterion, in the order of the settings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="loop"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<LoopSettingsProblem> FindUnavailableCriteria(
        LoopSettings loop,
        bool hasTodo,
        bool hasBackgroundTasks,
        bool extensionMayAdd = false)
    {
        ArgumentNullException.ThrowIfNull(loop);

        var problems = new List<LoopSettingsProblem>();

        for (var index = 0; index < loop.Criteria.Count; index++)
        {
            if (loop.Criteria[index].Kind is not { } kind)
            {
                continue;
            }

            var reason = Canonical(kind) switch
            {
                TodoCompletionKind when !hasTodo =>
                    $"The '{TodoCompletionKind}' loop criterion reads the agent's todo list, and " +
                    $"{nameof(HarnessSettings)}.{nameof(HarnessSettings.DisableTodoProvider)} turns the todo list off. " +
                    "Turn it on, or remove the criterion.",
                BackgroundTaskCompletionKind when !hasBackgroundTasks =>
                    $"The '{BackgroundTaskCompletionKind}' loop criterion reads the background tasks of the agent, and the " +
                    "agent can start none: it names no callable agent, or it calls them in the mode " +
                    $"{nameof(SubAgentCallMode.Tool)}. Name a callable agent that runs in the background, or remove the criterion.",
                _ => null,
            };

            if (reason is null)
            {
                continue;
            }

            problems.Add(new LoopSettingsProblem(
                CriterionUnavailableCode,
                $"harness.loop.criteria[{index}].kind",
                reason + (extensionMayAdd
                    ? " The definition names agent extensions, so one of them may add what the criterion reads; that is " +
                      "checked only when the agent is built, and without it the criterion fails on every iteration."
                    : " As it is, the criterion fails on every iteration.")));
        }

        return problems;
    }

    /// <summary>
    /// Finds the mode names that cannot be checked before the agent is built and are not the framework's. A
    /// definition that names extensions and no modes may get any mode from an extension, so these are warnings;
    /// <see cref="FindUnknownModes"/> reports the blank names.
    /// </summary>
    /// <param name="loop">The loop settings.</param>
    /// <param name="providerOff">
    /// Whether the definition turns the harness's mode provider off. The framework's modes are gone with it, so every name
    /// depends on a provider an extension adds.
    /// </param>
    /// <returns>One problem per name, in the order of the settings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="loop"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<LoopSettingsProblem> FindUncheckedModes(LoopSettings loop, bool providerOff)
    {
        ArgumentNullException.ThrowIfNull(loop);

        return
        [
            .. TodoModeNames(loop)
                .Where(mode => !string.IsNullOrWhiteSpace(mode.Name)
                    && (providerOff || !FrameworkModeNames.Contains(mode.Name, StringComparer.Ordinal)))
                .Select(mode => new LoopSettingsProblem(
                    CriterionModeUnknownCode,
                    mode.Path,
                    providerOff
                        ? $"The '{TodoCompletionKind}' loop criterion names the mode '{mode.Name}', and " +
                          $"{nameof(HarnessSettings)}.{nameof(HarnessSettings.DisableAgentModeProvider)} turns the mode " +
                          "provider off. The definition names agent extensions, so one of them may add a mode provider of " +
                          "its own; that is checked only when the agent is built, and without a provider the criterion " +
                          "fails on every iteration."
                        : $"The '{TodoCompletionKind}' loop criterion names the mode '{mode.Name}', which is not one of the " +
                          $"framework's modes ({Quoted(FrameworkModeNames)}). The definition names agent extensions and no " +
                          "modes, so an extension may add this mode; the name is checked only when the agent is built, and " +
                          "a name the agent does not have never matches.")),
        ];
    }

    private static IEnumerable<(string Name, string Path)> TodoModeNames(LoopSettings loop)
    {
        for (var index = 0; index < loop.Criteria.Count; index++)
        {
            var criterion = loop.Criteria[index];

            if (string.IsNullOrWhiteSpace(criterion.Kind)
                || !string.Equals(Canonical(criterion.Kind), TodoCompletionKind, StringComparison.Ordinal))
            {
                continue;
            }

            for (var entry = 0; entry < criterion.Modes.Count; entry++)
            {
                yield return (criterion.Modes[entry], $"harness.loop.criteria[{index}].modes[{entry}]");
            }
        }
    }

    private static string Quoted(IEnumerable<string> names) => string.Join(", ", names.Select(static name => $"'{name}'"));

    /// <summary>
    /// Builds the client an <c>aiJudge</c> criterion calls, after the current
    /// tenant's egress policy allows the judge's provider.
    /// </summary>
    /// <param name="definition">The definition being compiled.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The judge client, or <see langword="null"/> when the definition has no
    /// <c>aiJudge</c> criterion or no judge model is configured. <see cref="Build"/>
    /// reports the second case together with the definition's other loop errors.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    /// <exception cref="TraconCompilationException">The judge's provider is not registered.</exception>
    /// <exception cref="TraconTenantProviderRefusedException">The tenant's egress policy forbids the judge's provider.</exception>
    /// <remarks>
    /// The judge keeps the setup-time credential: it is the host's one judge
    /// model, the same one the run judge calls.
    /// </remarks>
    // The judge client is built with a setup-time credential and the egress policy applied, and the
    // aiJudge criterion runs on the AddModelRunJudge binding.
    public async ValueTask<IChatClient?> CreateJudgeChatClientAsync(
        AgentDefinition definition,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (JudgeModelFor(definition) is not { } judgeModel)
        {
            return null;
        }

        // 🚨 Built here, BEFORE the agent and through the tenant-aware member,
        // not inside Build: the egress lookup is an async store read. Built
        // with the synchronous CreateChatClient inside Build, the judge read
        // every iteration's answer on a provider the tenant had forbidden
        // (2026-10-11).
        try
        {
            return await _models.CreateSetupChatClientAsync(judgeModel, cancellationToken).ConfigureAwait(false);
        }

        // A tenant's refusal keeps its type (see AgentDefinitionCompiler).
        catch (TraconTenantProviderRefusedException ex)
        {
            throw new TraconTenantProviderRefusedException(
                $"Agent '{definition.Name}' could not build its '{AiJudgeKind}' loop criterion: {ex.Message}",
                ex);
        }
        catch (TraconException ex)
        {
            throw JudgeUnavailable(definition, ex);
        }
    }

    /// <summary>
    /// The synchronous counterpart of <see cref="CreateJudgeChatClientAsync"/>,
    /// for the synchronous compile path only: it checks no egress policy.
    /// </summary>
    /// <param name="definition">The definition being compiled.</param>
    /// <returns>See <see cref="CreateJudgeChatClientAsync"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    /// <exception cref="TraconCompilationException">The judge's provider is not registered.</exception>
    public IChatClient? CreateJudgeChatClient(AgentDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (JudgeModelFor(definition) is not { } judgeModel)
        {
            return null;
        }

        try
        {
            return _models.CreateChatClient(judgeModel);
        }
        catch (TraconException ex)
        {
            throw JudgeUnavailable(definition, ex);
        }
    }

    /// <summary>
    /// Builds the loop the harness runs for <paramref name="definition"/>.
    /// </summary>
    /// <param name="definition">The definition. Its <c>Harness.Loop</c> must not be <see langword="null"/>.</param>
    /// <param name="judgeClient">
    /// The client every <c>aiJudge</c> criterion calls, built beforehand with
    /// <see cref="CreateJudgeChatClientAsync"/>. <see langword="null"/> when the
    /// definition has no such criterion.
    /// </param>
    /// <param name="reviewers">
    /// Builds the sub-agent call an <c>agentReview</c> criterion reviews through. <see langword="null"/>
    /// when the definition has no such criterion.
    /// </param>
    /// <returns>The single evaluator handed to the harness, and the loop options.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    /// <exception cref="TraconCompilationException">
    /// The loop settings are not usable (every problem <see cref="FindProblems"/>
    /// reports, in one message), or the factory of a criterion registered in code failed.
    /// </exception>
    public (LoopEvaluator Evaluator, LoopAgentOptions Options) Build(
        AgentDefinition definition,
        IChatClient? judgeClient,
        ReviewerInvokerFactory? reviewers = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var loop = definition.Harness?.Loop
            ?? throw new ArgumentException("The definition carries no loop settings.", nameof(definition));

        if (FindProblems(loop, definition.Name) is { Count: > 0 } problems)
        {
            throw Invalid(definition, string.Join(" ", problems.Select(static problem => problem.Message)));
        }

        var maxIterations = loop.MaxIterations ?? LoopSettings.DefaultMaxIterations;
        var criteria = new List<LoopCriterionBinding>(loop.Criteria.Count);

        foreach (var criterion in loop.Criteria)
        {
            criteria.Add(new LoopCriterionBinding(criterion.Kind, BuildCriterion(definition, criterion, judgeClient, reviewers)));
        }

        var evaluator = new RecordingLoopEvaluator(
            definition.Name,
            criteria,
            maxIterations,
            loop.OnExhausted,
            loop.OnCriterionError,
            _loggerFactory?.CreateLogger<RecordingLoopEvaluator>() ?? (ILogger)NullLogger.Instance);

        var options = new LoopAgentOptions
        {
            // The framework does not evaluate the turn that reaches its
            // ceiling. To fail the run there, that turn has to be evaluated, so the
            // framework gets one iteration more and RecordingLoopEvaluator decides at
            // the definition's ceiling: it stops or throws, and turn N+1 never runs.
            // ReturnLastResponse keeps the ceiling, the events and the cost as they were.
            MaxIterations = loop.OnExhausted == LoopOutcome.FailRun && maxIterations < int.MaxValue ? maxIterations + 1 : maxIterations,
            FreshContextPerIteration = loop.FreshContextPerIteration,

            // Set explicitly rather than left to the framework default (measured
            // false on MAF 1.20.0). The caller gets the FINAL iteration's answer;
            // the usage stays the sum of every iteration (user decision
            // 2026-10-12). A first version set this to false so the run record would
            // carry every iteration, but a defect hid that the transcript then
            // also became the answer every text surface returns: the OpenAI-
            // compatible endpoints, MCP and a calling agent would have read the
            // drafts and the loop's feedback as the reply. The evidence of the
            // loop is its LoopIterationCompleted events, one per iteration.
            NonStreamingReturnsLastResponseOnly = true,
        };

        return (evaluator, options);
    }

    private void AddCriterionProblems(LoopCriterion criterion, int index, string? agentName, List<LoopSettingsProblem> problems)
    {
        var path = $"harness.loop.criteria[{index}]";

        if (string.IsNullOrWhiteSpace(criterion.Kind))
        {
            problems.Add(new LoopSettingsProblem(
                CriterionKindMissingCode,
                path + ".kind",
                $"Every loop criterion must carry a '{nameof(LoopCriterion.Kind)}'. Criterion {index + 1} has none."));

            return;
        }

        switch (Canonical(criterion.Kind))
        {
            case CompletionMarkerKind:
                if (string.IsNullOrWhiteSpace(criterion.Marker))
                {
                    problems.Add(new LoopSettingsProblem(
                        MarkerMissingCode,
                        path + ".marker",
                        $"The '{CompletionMarkerKind}' loop criterion requires " +
                        $"'{nameof(LoopCriterion.Marker)}'. Without it there is no text to look for and " +
                        "the criterion can never be satisfied."));
                }

                return;

            case AiJudgeKind:
                if (criterion.JudgeCriteria.Count == 0)
                {
                    problems.Add(new LoopSettingsProblem(
                        JudgeCriteriaMissingCode,
                        path + ".judgeCriteria",
                        $"The '{AiJudgeKind}' loop criterion requires at least one " +
                        $"'{nameof(LoopCriterion.JudgeCriteria)}' entry. A judge with nothing to judge against " +
                        "cannot decide that the work is finished."));
                }

                // A blank entry reaches the judge as a criterion with no text: it
                // checks nothing, and an all-blank list is a judge with nothing to
                // judge against. Each one is named, so the report points at it.
                for (var entry = 0; entry < criterion.JudgeCriteria.Count; entry++)
                {
                    if (string.IsNullOrWhiteSpace(criterion.JudgeCriteria[entry]))
                    {
                        problems.Add(new LoopSettingsProblem(
                            JudgeCriteriaMissingCode,
                            $"{path}.judgeCriteria[{entry}]",
                            $"Entry {entry + 1} of the '{AiJudgeKind}' loop criterion's " +
                            $"'{nameof(LoopCriterion.JudgeCriteria)}' is blank. A blank criterion gives the judge " +
                            "nothing to check; remove it."));
                    }
                }

                // The judge runs on the SEPARATELY configured judge binding, never on
                // the agent's own model: this criterion calls a model on every
                // iteration, and charging that to an expensive agent model multiplies
                // the loop's bill. It is also the same binding the run judge already
                // uses, so a host configures one judge model, not two.
                if (_judgeOptions?.Model is null)
                {
                    problems.Add(new LoopSettingsProblem(
                        JudgeUnconfiguredCode,
                        path + ".kind",
                        $"The '{AiJudgeKind}' loop criterion needs a judge model, but none is configured. " +
                        "Call 'AddModelRunJudge(options => options.Model = ...)' on the Tracon builder, " +
                        "or use a criterion kind that does not call a model."));
                }

                return;

            case AgentReviewKind:
                AddReviewerProblems(criterion, path, agentName, problems);
                return;

            case TodoCompletionKind:
            case BackgroundTaskCompletionKind:
                return;

            default:
                if (!_custom.ContainsKey(criterion.Kind))
                {
                    problems.Add(new LoopSettingsProblem(
                        CriterionUnknownCode,
                        path + ".kind",
                        $"Unknown loop criterion kind: '{criterion.Kind}'. Built-in kinds: " +
                        $"{string.Join(", ", BuiltInKinds)}. If this is a criterion of your own, register it " +
                        $"with 'ITraconBuilder.AddLoopEvaluator(\"{criterion.Kind}\", ...)'."));
                }

                return;
        }
    }

    private static void AddReviewerProblems(LoopCriterion criterion, string path, string? agentName, List<LoopSettingsProblem> problems)
    {
        if (string.IsNullOrWhiteSpace(criterion.ReviewerAgent))
        {
            problems.Add(new LoopSettingsProblem(
                ReviewerMissingCode,
                path + ".reviewerAgent",
                $"The '{AgentReviewKind}' loop criterion requires '{nameof(LoopCriterion.ReviewerAgent)}'. " +
                "Without it there is no agent to review the draft and the criterion can never be satisfied."));
        }
        else if (agentName is not null && string.Equals(criterion.ReviewerAgent, agentName, StringComparison.Ordinal))
        {
            problems.Add(new LoopSettingsProblem(
                ReviewerSelfCode,
                path + ".reviewerAgent",
                $"The '{AgentReviewKind}' loop criterion of agent '{agentName}' names the agent itself as its reviewer. " +
                "An agent that approves its own draft reviews nothing; name another agent."));
        }

        if (criterion.ReviewerAgentVersion is < 1)
        {
            problems.Add(new LoopSettingsProblem(
                ReviewerVersionInvalidCode,
                path + ".reviewerAgentVersion",
                $"{nameof(LoopCriterion.ReviewerAgentVersion)} must be 1 or more, or null to run the reviewer's " +
                $"current version. Actual value: {criterion.ReviewerAgentVersion}."));
        }
    }

    // Runs only after FindProblems found nothing, so every branch has what it
    // needs; the one check left guards a programming error.
    private LoopEvaluator BuildCriterion(
        AgentDefinition definition,
        LoopCriterion criterion,
        IChatClient? judgeClient,
        ReviewerInvokerFactory? reviewers)
    {
        switch (Canonical(criterion.Kind))
        {
            case CompletionMarkerKind:
                return new CompletionMarkerLoopEvaluator(criterion.Marker!, new CompletionMarkerLoopEvaluatorOptions());

            case TodoCompletionKind:
                var todoOptions = new TodoCompletionLoopEvaluatorOptions();

                if (criterion.Modes.Count > 0)
                {
                    todoOptions.Modes = criterion.Modes;
                }

                return new TodoCompletionLoopEvaluator(todoOptions);

            case AiJudgeKind:
                return BuildJudgeCriterion(definition, criterion, judgeClient);

            case BackgroundTaskCompletionKind:
                return new BackgroundTaskCompletionLoopEvaluator(new BackgroundTaskCompletionLoopEvaluatorOptions());

            case AgentReviewKind:
                return BuildReviewCriterion(definition, criterion, reviewers);

            default:
                return _custom[criterion.Kind].Resolve(definition, _services, _loggerFactory);
        }
    }

    private static AgentReviewLoopEvaluator BuildReviewCriterion(
        AgentDefinition definition,
        LoopCriterion criterion,
        ReviewerInvokerFactory? reviewers)
    {
        if (reviewers is null)
        {
            throw new InvalidOperationException(
                $"Agent '{definition.Name}' has an '{AgentReviewKind}' loop criterion, but no reviewer call was " +
                $"built for it. Pass a {nameof(ReviewerInvokerFactory)} to {nameof(Build)}.");
        }

        // Runs only after FindProblems found nothing, so the reviewer is named.
        return new AgentReviewLoopEvaluator(
            reviewers(criterion.ReviewerAgent!, criterion.ReviewerAgentVersion),
            criterion.ReviewerAgent!);
    }

    private AIJudgeLoopEvaluator BuildJudgeCriterion(AgentDefinition definition, LoopCriterion criterion, IChatClient? judgeClient)
    {
        if (judgeClient is null || _judgeOptions?.Model is not { } judgeModel)
        {
            throw new InvalidOperationException(
                $"Agent '{definition.Name}' has an '{AiJudgeKind}' loop criterion, but its judge client was " +
                $"not built. Call {nameof(CreateJudgeChatClientAsync)} before {nameof(Build)}.");
        }

        var judgeOptions = new AIJudgeLoopEvaluatorOptions
        {
            Criteria = criterion.JudgeCriteria,
        };

        if (!string.IsNullOrWhiteSpace(criterion.JudgeInstructions))
        {
            judgeOptions.Instructions = criterion.JudgeInstructions;
        }

        // 🚨 MAF drops the judge's response, and with it the usage: without the
        // tracker the judge's tokens reached the tree budget but not the run's
        // usage, cost or quota entry. Wrapped here, once, so the async and
        // the synchronous compile path both get it.
        return new AIJudgeLoopEvaluator(
            SideChannelUsageTrackingChatClient.ForLoopJudge(judgeClient, judgeModel),
            judgeOptions);
    }

    /// <summary>
    /// The judge binding, when the definition's loop has an <c>aiJudge</c>
    /// criterion; otherwise <see langword="null"/>.
    /// </summary>
    private ModelBinding? JudgeModelFor(AgentDefinition definition)
    {
        if (definition.Harness?.Loop is not { } loop)
        {
            return null;
        }

        foreach (var criterion in loop.Criteria)
        {
            if (string.Equals(Canonical(criterion.Kind), AiJudgeKind, StringComparison.Ordinal))
            {
                return _judgeOptions?.Model;
            }
        }

        return null;
    }

    private static TraconCompilationException JudgeUnavailable(AgentDefinition definition, TraconException inner)
        => new($"Agent '{definition.Name}' could not build its '{AiJudgeKind}' loop criterion: {inner.Message}", inner)
        {
            AgentName = definition.Name,
        };

    private static TraconCompilationException Invalid(AgentDefinition definition, string detail)
        => new($"Agent '{definition.Name}' has invalid loop settings: {detail}")
        {
            AgentName = definition.Name,
        };

    /// <summary>
    /// One criterion registered in code, and the single instance its factory
    /// produced once it has run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The factory runs on the FIRST compilation that names the kind, never at
    /// setup: the registry is built inside the compiler's constructor, and a
    /// criterion that asks for the agent catalog would close the catalog →
    /// compiler → catalog cycle there. By the first compilation the catalog is
    /// built.
    /// </para>
    /// <para>
    /// It runs at most once successfully, under a lock, so concurrent first
    /// compilations see one call. A factory that throws is NOT cached: the next
    /// compilation calls it again, so a dependency that was not ready yet does
    /// not poison the kind for the life of the process.
    /// </para>
    /// <para>
    /// The instance serves every tenant. Whatever the factory reads from an
    /// ambient tenant belongs to the first compilation's tenant; a criterion
    /// reads the tenant when it evaluates, not when it is created.
    /// </para>
    /// </remarks>
    private sealed class CustomCriterion(TraconLoopEvaluatorRegistration registration)
    {
        // The lock is taken on the registration this type alone holds: a separate
        // object field would trigger MA0158 (the InMemoryJobStore pattern).
        private LoopEvaluator? _instance;
        private bool _creating;

        public string Kind => registration.Kind;

        public string? Description => registration.Description;

        public LoopEvaluator Resolve(AgentDefinition definition, IServiceProvider services, ILoggerFactory? loggerFactory)
        {
            if (Volatile.Read(ref _instance) is { } existing)
            {
                return existing;
            }

            lock (registration)
            {
                if (_instance is not null)
                {
                    return _instance;
                }

                // The lock is re-entrant on its own thread: a factory that compiles
                // an agent naming this same kind would otherwise call itself until
                // the stack runs out.
                if (_creating)
                {
                    throw new TraconCompilationException(
                        $"Agent '{definition.Name}' could not build its '{Kind}' loop criterion: the factory " +
                        "registered with AddLoopEvaluator asked for the same criterion while creating it.")
                    {
                        AgentName = definition.Name,
                    };
                }

                _creating = true;

                try
                {
                    var created = registration.Factory(services)
                        ?? throw new TraconCompilationException(
                            $"Agent '{definition.Name}' could not build its '{Kind}' loop criterion: the factory " +
                            "registered with AddLoopEvaluator returned null.")
                        {
                            AgentName = definition.Name,
                        };

                    Volatile.Write(ref _instance, created);

                    return created;
                }
                catch (Exception ex) when (ex is not TraconCompilationException)
                {
                    // The exception's message is not repeated: it is the host's own text
                    // and may carry what it read from configuration, while this message
                    // reaches the management API. The log carries the whole exception.
                    (loggerFactory?.CreateLogger<LoopEvaluatorRegistry>() ?? (ILogger)NullLogger.Instance).LogError(
                        ex,
                        "The factory of Tracon loop criterion '{Kind}' threw while agent '{Agent}' was compiled. " +
                        "The next compilation that names the kind calls it again.",
                        Kind,
                        definition.Name);

                    throw new TraconCompilationException(
                        $"Agent '{definition.Name}' could not build its '{Kind}' loop criterion: the factory " +
                        $"registered with AddLoopEvaluator threw {ex.GetType().Name}. The host log carries the " +
                        "details; the next compilation calls the factory again.",
                        ex)
                    {
                        AgentName = definition.Name,
                    };
                }
                finally
                {
                    _creating = false;
                }
            }
        }
    }

    /// <summary>The provider a factory receives when the registry was built without one.</summary>
    private sealed class NoServices : IServiceProvider
    {
        public static readonly NoServices Instance = new();

        public object? GetService(Type serviceType) => null;
    }
}
#pragma warning restore MAAI001

/// <summary>A criterion kind a definition can name, as the console lists it.</summary>
/// <param name="Kind">The kind name.</param>
/// <param name="BuiltIn">Whether the kind is built in rather than registered in code.</param>
/// <param name="Description">What the kind checks, or <see langword="null"/> when its registration gave none.</param>
internal sealed record LoopCriterionKindInfo(string Kind, bool BuiltIn, string? Description);

/// <summary>One reason a definition's loop settings do not compile.</summary>
/// <param name="Code">The stable validation code, <c>loop_</c> prefixed.</param>
/// <param name="Path">The JSON path of the offending field in the definition, for example <c>harness.loop.criteria[1].marker</c>.</param>
/// <param name="Message">The explanation, written for the definition's author.</param>
internal sealed record LoopSettingsProblem(string Code, string Path, string Message);

/// <summary>
/// Builds the sub-agent call a loop's <c>agentReview</c> criterion reviews through.
/// </summary>
/// <param name="reviewerName">The reviewer agent's name.</param>
/// <param name="reviewerVersion">The version to run, or <see langword="null"/> for the current one.</param>
/// <returns>The call: a <see cref="ChildAgentInvoker"/> that fails instead of returning a refusal as text.</returns>
internal delegate AIAgent ReviewerInvokerFactory(string reviewerName, int? reviewerVersion);
