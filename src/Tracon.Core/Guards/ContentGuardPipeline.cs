using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>One guard's decision about a text: a mask or a block.</summary>
/// <param name="GuardName">The guard that decided.</param>
/// <param name="Result">What it decided.</param>
internal sealed record ContentGuardDecision(string GuardName, ContentGuardResult Result);

/// <summary>What the guard chain decided about a text, before anything is recorded.</summary>
/// <param name="Masked">The text the masks left; <see langword="null"/> when no guard masked.</param>
/// <param name="Decisions">The decisions in the order the guards made them.</param>
internal sealed record ContentGuardEvaluation(string? Masked, IReadOnlyList<ContentGuardDecision> Decisions)
{
    /// <summary>Every guard let the text through unchanged.</summary>
    public static ContentGuardEvaluation Allowed { get; } = new(null, []);

    /// <summary>Gets whether a guard blocked the text.</summary>
    public bool Blocked => Decisions is [.., { Result.Action: ContentGuardAction.Block }];
}

/// <summary>
/// Pipeline that runs the registered <see cref="IContentGuard"/> and <see cref="IMediaContentGuard"/>
/// implementations in sequence and records their decisions.
/// </summary>
/// <remarks>
/// <para>
/// Guards run in registration order and <strong>the strictest decision wins</strong>:
/// if a guard returns <see cref="ContentGuardAction.Mask"/> the text is replaced
/// and the <em>replaced version</em> is handed to the next guard; if a guard
/// returns <see cref="ContentGuardAction.Block"/> the chain stops immediately.
/// Because Block is the taxonomy's highest value, the outcome does not depend on
/// registration order.
/// </para>
/// <para>
/// <strong>If a guard throws, the run fails.</strong> The "observability does
/// not break functionality" rule does not apply here: a guard is a control, not
/// an observation tool, and content that cannot be inspected is not let through.
/// Every guard is asked through one method, which turns what a guard throws into
/// <see cref="TraconContentGuardException"/>, so a guard's outage is never taken
/// for a failure of the model provider.
/// </para>
/// <para>
/// The <em>recording</em> of the decision, however, is subject to that rule: if
/// the event writer or the audit log fails, the failure is logged and the
/// decision is still applied. The decision itself is never lost.
/// </para>
/// </remarks>
internal sealed class ContentGuardPipeline
{
    private const string UninspectableGuardName = "Tracon.ContentGuard";
    private const string UninspectableRuleName = "tool-result-not-inspectable";
    private const string UninspectableTextFileRuleName = "text-file-not-inspectable";

    private readonly IContentGuard[] _guards;
    private readonly IMediaContentGuard[] _mediaGuards;
    private readonly IOptionsMonitor<TraconContentGuardOptions> _options;
    private readonly IAuditLog _auditLog;
    private readonly IAuditActorResolver _actorResolver;
    private readonly ITenantContext _tenantContext;
    private readonly ILogger _logger;
    private readonly TraconMetrics? _metrics;
    private string? _agentName;

    /// <summary>Creates a new pipeline.</summary>
    /// <param name="guards">The registered guards. May be empty.</param>
    /// <param name="options">Pipeline settings.</param>
    /// <param name="auditLog">The audit log to write blocking decisions to.</param>
    /// <param name="actorResolver">The audit log actor resolver.</param>
    /// <param name="tenantContext">The tenant context to use when no run scope is available.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="metrics">The metric set that counts a failed audit write. Optional.</param>
    /// <param name="mediaGuards">The registered media guards. Optional.</param>
    /// <exception cref="ArgumentNullException">One of the dependencies is <see langword="null"/>.</exception>
    internal ContentGuardPipeline(
        IEnumerable<IContentGuard> guards,
        IOptionsMonitor<TraconContentGuardOptions> options,
        IAuditLog auditLog,
        IAuditActorResolver actorResolver,
        ITenantContext tenantContext,
        ILoggerFactory loggerFactory,
        TraconMetrics? metrics = null,
        IEnumerable<IMediaContentGuard>? mediaGuards = null)
    {
        ArgumentNullException.ThrowIfNull(guards);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(auditLog);
        ArgumentNullException.ThrowIfNull(actorResolver);
        ArgumentNullException.ThrowIfNull(tenantContext);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        _guards = [.. guards];
        _mediaGuards = mediaGuards is null ? [] : [.. mediaGuards];
        _options = options;
        _auditLog = auditLog;
        _actorResolver = actorResolver;
        _tenantContext = tenantContext;
        _logger = loggerFactory.CreateLogger<ContentGuardPipeline>();
        _metrics = metrics;
    }

    /// <summary>
    /// Whether at least one guard, for text or for media, is registered.
    /// </summary>
    /// <remarks>
    /// If <see langword="false"/>, <c>ModelProviderRegistry</c>
    /// <strong>never adds</strong> the inspection wrapper to the pipeline: not
    /// even a single <c>if</c> runs on the model-call path.
    /// </remarks>
    public bool HasGuards => _guards.Length > 0 || _mediaGuards.Length > 0;

    /// <summary>Whether at least one text guard (<see cref="IContentGuard"/>) is registered.</summary>
    public bool HasTextGuards => _guards.Length > 0;

    /// <summary>Whether at least one <see cref="IMediaContentGuard"/> is registered.</summary>
    public bool HasMediaGuards => _mediaGuards.Length > 0;

    /// <summary>The pipeline's current settings.</summary>
    public TraconContentGuardOptions Options => _options.CurrentValue;

    /// <summary>Runs a piece of text through every guard.</summary>
    /// <param name="direction">The direction of the inspection.</param>
    /// <param name="text">The text to inspect.</param>
    /// <param name="source">The source of the inspected text.</param>
    /// <param name="toolName">
    /// The tool name when <paramref name="source"/> is <see cref="ContentGuardSource.ToolResult"/>;
    /// otherwise <see langword="null"/>.
    /// </param>
    /// <param name="modelId">The identity of the model being called.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The masked text; <see langword="null"/> if no guard requested a change.
    /// A <see langword="null"/> return tells the caller it needs to rebuild
    /// nothing, and is the allocation-free path.
    /// </returns>
    /// <exception cref="TraconContentBlockedException">
    /// A guard returned <see cref="ContentGuardAction.Block"/>.
    /// </exception>
    public async ValueTask<string?> InspectAsync(
        ContentGuardDirection direction,
        string text,
        ContentGuardSource source,
        string? toolName,
        string? modelId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var scope = TraconRunContext.Current;
        var current = text;
        string? masked = null;

        foreach (var guard in _guards)
        {
            var context = new ContentGuardContext
            {
                Direction = direction,
                Text = current,
                RunId = scope?.RunId,
                TenantId = scope?.TenantId ?? _tenantContext.TenantId,
                AgentName = scope?.AgentName,
                ModelId = modelId,
                Source = source,
                ToolName = toolName,
            };

            var result = await AskAsync(guard, context, cancellationToken).ConfigureAwait(false);

            switch (result.Action)
            {
                case ContentGuardAction.Block:
                    await RecordAsync(guard.Name, result, direction, scope, cancellationToken).ConfigureAwait(false);

                    throw Blocked(guard.Name, result, direction, "text");

                case ContentGuardAction.Mask when result.MaskedText is { } replacement:
                    await RecordAsync(guard.Name, result, direction, scope, cancellationToken).ConfigureAwait(false);
                    current = replacement;
                    masked = replacement;
                    break;

                default:
                    break;
            }
        }

        return masked;
    }

    /// <summary>
    /// A view of the pipeline for a read outside a run, which has no run scope: a guard is still told whose conversation it
    /// reads.
    /// </summary>
    /// <param name="agentName">The agent the conversation is read with.</param>
    /// <returns>The view; it shares the guards and the options.</returns>
    public ContentGuardPipeline ForAgent(string agentName)
    {
        var view = (ContentGuardPipeline)MemberwiseClone();
        view._agentName = agentName;

        return view;
    }

    /// <summary>
    /// Runs <paramref name="text"/> through every guard but <strong>records no
    /// decision</strong> — it writes to neither the event writer nor the audit log.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This exists for <see cref="RunRecordingAgent"/>'s <c>BeginRunAsync</c>:
    /// the text written to the <c>RunStarted</c> event and to
    /// <see cref="IRunInputStore"/> must be THE SAME as the guard's decision,
    /// but at this stage the run row (<c>runs</c>) does NOT exist
    /// yet. When <see cref="InspectAsync"/> finds a decision it calls
    /// <c>scope.Writer.AppendAsync</c>; without a <c>runs</c> row the store
    /// rejects it and the writer is PERMANENTLY disabled for the whole run
    /// (<see cref="RunEventWriter.IsDisabled"/>). This method applies THE SAME
    /// guard order and masking chain without carrying that risk; the actual
    /// decision recording happens when <see cref="ContentGuardingChatClient"/>
    /// calls <see cref="InspectAsync"/> normally on the way to the model.
    /// </para>
    /// <para>
    /// On a block, <strong>no exception is thrown</strong> — the caller should
    /// continue starting the run; the real block happens on the way to the
    /// model, and the run then closes with <c>Failed</c>/<c>content_blocked</c>.
    /// </para>
    /// </remarks>
    /// <param name="direction">The direction of the inspection.</param>
    /// <param name="text">The text to inspect.</param>
    /// <param name="source">The source of the inspected text.</param>
    /// <param name="toolName">
    /// The tool name when <paramref name="source"/> is <see cref="ContentGuardSource.ToolResult"/>;
    /// otherwise <see langword="null"/>.
    /// </param>
    /// <param name="modelId">The identity of the model being called.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The text to record; <see langword="null"/> if no guard requested a change
    /// (the caller should use the original text).
    /// </returns>
    public async ValueTask<string?> PreviewAsync(
        ContentGuardDirection direction,
        string text,
        ContentGuardSource source,
        string? toolName,
        string? modelId,
        CancellationToken cancellationToken = default)
    {
        var scope = TraconRunContext.Current;
        var evaluation = await EvaluateAsync(
                direction, text, source, toolName, modelId, scope?.RunId, tenantId: null, scope?.AgentName ?? _agentName,
                cancellationToken)
            .ConfigureAwait(false);

        // The blocked text is deliberately not recorded (in the spirit of the secrets rule, same rationale as
        // InspectAsync's exception message).
        return evaluation.Blocked ? ContentGuardMessageMasker.ContentBlockedText : evaluation.Masked;
    }

    /// <summary>
    /// Runs <paramref name="text"/> through every guard, records nothing and returns the decisions with the verdict, so a
    /// caller that reads a text before its run has a record can record them once it does
    /// (<see cref="RecordDecisionAsync"/>).
    /// </summary>
    /// <param name="direction">The direction of the inspection.</param>
    /// <param name="text">The text to inspect.</param>
    /// <param name="source">The source of the inspected text.</param>
    /// <param name="toolName">The tool name when <paramref name="source"/> is a tool result.</param>
    /// <param name="modelId">The identity of the model being called.</param>
    /// <param name="runId">The run the text belongs to; <see langword="null"/> before there is one.</param>
    /// <param name="tenantId">The run's tenant; <see langword="null"/> reads the ambient one.</param>
    /// <param name="agentName">The agent the text is read for.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The masked text and the decisions; a block is the last decision and ends the chain.</returns>
    public async ValueTask<ContentGuardEvaluation> EvaluateAsync(
        ContentGuardDirection direction,
        string text,
        ContentGuardSource source,
        string? toolName,
        string? modelId,
        Guid? runId,
        string? tenantId,
        string? agentName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text))
        {
            return ContentGuardEvaluation.Allowed;
        }

        var scope = TraconRunContext.Current;
        var current = text;
        string? masked = null;
        List<ContentGuardDecision>? decisions = null;

        foreach (var guard in _guards)
        {
            var context = new ContentGuardContext
            {
                Direction = direction,
                Text = current,
                RunId = runId,
                TenantId = tenantId ?? scope?.TenantId ?? _tenantContext.TenantId,
                AgentName = agentName,
                ModelId = modelId,
                Source = source,
                ToolName = toolName,
            };

            var result = await AskAsync(guard, context, cancellationToken).ConfigureAwait(false);

            if (result.Action == ContentGuardAction.Block)
            {
                (decisions ??= []).Add(new ContentGuardDecision(guard.Name, result));

                return new ContentGuardEvaluation(masked, decisions);
            }

            if (result is { Action: ContentGuardAction.Mask, MaskedText: { } replacement })
            {
                (decisions ??= []).Add(new ContentGuardDecision(guard.Name, result));
                current = replacement;
                masked = replacement;
            }
        }

        return decisions is null ? ContentGuardEvaluation.Allowed : new ContentGuardEvaluation(masked, decisions);
    }

    /// <summary>Records a decision <see cref="EvaluateAsync"/> returned: the run event, and a block in the audit trail.</summary>
    /// <param name="decision">The decision.</param>
    /// <param name="direction">The direction of the inspection.</param>
    /// <param name="scope">The run it is recorded on; <see langword="null"/> outside a run.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The run event written; <see langword="null"/> outside a run.</returns>
    public ValueTask<RunEvent?> RecordDecisionAsync(
        ContentGuardDecision decision,
        ContentGuardDirection direction,
        AgentRunScope? scope,
        CancellationToken cancellationToken)
        => RecordAsync(decision.GuardName, decision.Result, direction, scope, cancellationToken);

    /// <summary>The exception a blocking decision ends a run with.</summary>
    /// <param name="decision">The blocking decision.</param>
    /// <param name="direction">The direction of the inspection.</param>
    /// <returns>The exception.</returns>
    public static TraconContentBlockedException Refusal(ContentGuardDecision decision, ContentGuardDirection direction)
        => Blocked(decision.GuardName, decision.Result, direction, "text");

    /// <summary>Runs a piece of binary content through every media guard.</summary>
    /// <param name="direction">The direction of the inspection.</param>
    /// <param name="data">The bytes to inspect.</param>
    /// <param name="mediaType">The media type the content declares.</param>
    /// <param name="source">The source of the content.</param>
    /// <param name="toolName">The tool name when <paramref name="source"/> is a tool result.</param>
    /// <param name="modelId">The identity of the model being called.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when every guard allowed the content.</returns>
    /// <exception cref="TraconContentBlockedException">A guard did not allow the content.</exception>
    public async ValueTask InspectMediaAsync(
        ContentGuardDirection direction,
        ReadOnlyMemory<byte> data,
        string mediaType,
        ContentGuardSource source,
        string? toolName,
        string? modelId,
        CancellationToken cancellationToken = default)
    {
        var scope = TraconRunContext.Current;

        foreach (var guard in _mediaGuards)
        {
            var result = await AskAsync(
                    guard, MediaContext(direction, data, mediaType, source, toolName, modelId, scope), cancellationToken)
                .ConfigureAwait(false);

            if (result.Action == ContentGuardAction.Allow)
            {
                continue;
            }

            // Bytes cannot be rewritten: every decision that is not Allow, a Mask included, blocks.
            var blocked = result with { Action = ContentGuardAction.Block, MaskedText = null };

            await RecordAsync(guard.Name, blocked, direction, scope, cancellationToken).ConfigureAwait(false);

            throw Blocked(guard.Name, blocked, direction, "content");
        }
    }

    /// <summary>Asks every media guard about a piece of content without recording a decision.</summary>
    /// <remarks>Same rationale as <see cref="PreviewAsync"/>: the run row does not exist yet.</remarks>
    /// <param name="direction">The direction of the inspection.</param>
    /// <param name="data">The bytes to inspect.</param>
    /// <param name="mediaType">The media type the content declares.</param>
    /// <param name="source">The source of the content.</param>
    /// <param name="toolName">The tool name when <paramref name="source"/> is a tool result.</param>
    /// <param name="modelId">The identity of the model being called.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when a guard does not allow the content.</returns>
    public async ValueTask<bool> PreviewMediaAsync(
        ContentGuardDirection direction,
        ReadOnlyMemory<byte> data,
        string mediaType,
        ContentGuardSource source,
        string? toolName,
        string? modelId,
        CancellationToken cancellationToken = default)
    {
        var scope = TraconRunContext.Current;

        foreach (var guard in _mediaGuards)
        {
            var result = await AskAsync(
                    guard, MediaContext(direction, data, mediaType, source, toolName, modelId, scope), cancellationToken)
                .ConfigureAwait(false);

            if (result.Action != ContentGuardAction.Allow)
            {
                return true;
            }
        }

        return false;
    }

    private static async ValueTask<ContentGuardResult> AskAsync(
        IContentGuard guard,
        ContentGuardContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            return await guard.InspectAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsGuardFailure(exception, cancellationToken))
        {
            throw Failed(guard.Name, exception);
        }
    }

    private static async ValueTask<ContentGuardResult> AskAsync(
        IMediaContentGuard guard,
        MediaGuardContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            return await guard.InspectAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsGuardFailure(exception, cancellationToken))
        {
            throw Failed(guard.Name, exception);
        }
    }

    // A block is a decision, and the caller's own cancellation is not a failure. Every other exception is: a
    // cancellation nobody asked for is the guard's own deadline.
    private static bool IsGuardFailure(Exception exception, CancellationToken cancellationToken)
        => exception is not TraconContentBlockedException
            && OperationCancellation.IsFailure(exception, cancellationToken);

    // Only Tracon's own exception text goes on: a guard's or a service's text can quote what it was reading.
    private static TraconContentGuardException Failed(string guardName, Exception exception)
    {
        var message = exception switch
        {
            TraconException own when own.Message.Contains($"'{guardName}'", StringComparison.Ordinal) => own.Message,
            TraconException own => $"The '{guardName}' content guard could not inspect the content: {own.Message}",
            _ => $"The '{guardName}' content guard could not inspect the content. The content is not let through.",
        };

        return new TraconContentGuardException(message, WithoutText(exception)) { GuardName = guardName, Original = exception };
    }

    // What a logger, an error tracker or a span reaches through InnerException: the types and the stacks of the chain,
    // and no message and no data of any frame. The decisions read the original (ProviderFailureGraph).
    private static MaskedFailureView WithoutText(Exception exception)
    {
        var typeName = exception.GetType().FullName ?? exception.GetType().Name;
        var message = $"The text of this {typeName} is withheld: it can quote the content the guard was reading.";
        var text = new StringBuilder($"{typeName}: {message}");

        foreach (var frame in ProviderFailureGraph.Frames(exception))
        {
            if (!ReferenceEquals(frame, exception))
            {
                text.AppendLine().Append(" ---> ").Append(frame.GetType().FullName);
            }

            if (frame.StackTrace is { } stack)
            {
                text.AppendLine().Append(stack);
            }
        }

        return new MaskedFailureView(typeName, message, text.ToString());
    }

    private MediaGuardContext MediaContext(
        ContentGuardDirection direction,
        ReadOnlyMemory<byte> data,
        string mediaType,
        ContentGuardSource source,
        string? toolName,
        string? modelId,
        AgentRunScope? scope)
        => new()
        {
            Direction = direction,
            Data = data,
            MediaType = mediaType,
            RunId = scope?.RunId,
            TenantId = scope?.TenantId ?? _tenantContext.TenantId,
            AgentName = scope?.AgentName,
            ModelId = modelId,
            Source = source,
            ToolName = toolName,
        };

    /// <summary>
    /// Blocks a text file the guards cannot read the way the model reads it. Like the uninspectable tool result, this is
    /// Tracon's own fail-closed decision, not a registered guard's.
    /// </summary>
    /// <param name="direction">The direction of the inspection.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that never completes successfully.</returns>
    /// <exception cref="TraconContentBlockedException">Always.</exception>
    public async ValueTask BlockUninspectableTextFileAsync(ContentGuardDirection direction, CancellationToken cancellationToken)
    {
        var result = ContentGuardResult.Block(
            UninspectableTextFileRuleName,
            "A text file is larger than the guards read, or is not UTF-8 text (or UTF-16 or UTF-32 with a byte order mark).");

        await RecordAsync(UninspectableGuardName, result, direction, TraconRunContext.Current, cancellationToken)
            .ConfigureAwait(false);

        throw Blocked(UninspectableGuardName, result, direction, "content");
    }

    private static TraconContentBlockedException Blocked(
        string guardName,
        ContentGuardResult result,
        ContentGuardDirection direction,
        string what)
        => new(
            $"Content was blocked by the '{guardName}' guard " +
            $"(rule: {result.RuleName ?? "unknown"}, direction: {direction}). " +
            (result.Reason ?? "No reason was reported.") +
            $" The blocked {what} is deliberately not recorded.")
        {
            GuardName = guardName,
            RuleName = result.RuleName,
            Reason = result.Reason,
            Direction = direction,
        };

    /// <summary>
    /// Records that a tool result could not be normalized into inspectable
    /// text and was unconditionally replaced. This is Tracon's own
    /// fail-closed decision, not a registered <see cref="IContentGuard"/>'s,
    /// so it carries a synthetic guard identity instead of a real one.
    /// </summary>
    /// <remarks>
    /// Called only from the real decision path (<c>ContentGuardMessageMasker.MaskAsync</c>),
    /// never from the preview path — same rationale as <see cref="RecordAsync"/>:
    /// before the <c>runs</c> row exists, writing an event permanently disables
    /// the writer for the whole run.
    /// </remarks>
    internal static async ValueTask RecordUninspectableToolResultAsync(
        ContentGuardDirection direction,
        CancellationToken cancellationToken)
    {
        if (TraconRunContext.Current?.Writer is not { } writer)
        {
            return;
        }

        await writer.AppendAsync(
            new RunEventDraft(RunEventType.ContentMasked)
            {
                Text = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{UninspectableGuardName}/{UninspectableRuleName} ({direction})"),
                Payload = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{{\"guard\":\"{UninspectableGuardName}\",\"rule\":\"{UninspectableRuleName}\",\"direction\":\"{direction}\",\"action\":\"Mask\"}}"),
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the decision to the run event, and a block additionally to the audit log.
    /// </summary>
    /// <remarks>
    /// What is written is <strong>not the content</strong>: the guard name, the
    /// rule name, and the direction. Blocked content is by definition sensitive;
    /// writing it to a log would make the problem permanent (in the spirit of
    /// the same direction as <c>AuditSecretFilter</c>).
    /// </remarks>
    private async ValueTask<RunEvent?> RecordAsync(
        string guardName,
        ContentGuardResult result,
        ContentGuardDirection direction,
        AgentRunScope? scope,
        CancellationToken cancellationToken)
    {
        var blocked = result.Action == ContentGuardAction.Block;
        var summary = string.Create(
            CultureInfo.InvariantCulture,
            $"{guardName}/{result.RuleName ?? "unknown"} ({direction})");

        RunEvent? recorded = null;

        if (scope?.Writer is { } writer)
        {
            recorded = await writer.AppendAsync(
                new RunEventDraft(blocked ? RunEventType.ContentBlocked : RunEventType.ContentMasked)
                {
                    Text = summary,
                    Payload = Describe(guardName, result, direction),
                },
                cancellationToken).ConfigureAwait(false);
        }

        if (!blocked)
        {
            return recorded;
        }

        await AuditRecorder.WriteAsync(
            _auditLog,
            _actorResolver,
            _logger,
            _metrics,
            scope?.TenantId ?? _tenantContext.TenantId,
            action: "content.blocked",
            entity: scope is { } run
                ? string.Create(CultureInfo.InvariantCulture, $"run:{run.RunId}")
                : "run:unknown",
            before: null,
            after: Describe(guardName, result, direction),
            cancellationToken).ConfigureAwait(false);

        return recorded;
    }

    /// <summary>Describes the decision as JSON. Carries no content.</summary>
    /// <remarks>
    /// Formatted by hand: <c>Tracon.Core</c> is AOT-compatible, and opening a
    /// <c>JsonSerializerContext</c> entry for an object this small is unnecessary
    /// (the same rationale was used for tool argument formatting).
    /// </remarks>
    private static string Describe(string guardName, ContentGuardResult result, ContentGuardDirection direction)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"guard\":\"{Escape(guardName)}\",\"rule\":\"{Escape(result.RuleName)}\",\"direction\":\"{direction}\",\"action\":\"{result.Action}\"}}");

    private static string Escape(string? value)
        => value is null ? string.Empty : value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
