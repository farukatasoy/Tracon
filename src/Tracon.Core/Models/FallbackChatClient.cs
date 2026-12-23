using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Tries a <see cref="ModelBinding.Fallbacks"/> chain, in order, when the
/// primary provider fails.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Sits outside the circuit breaker, inside the content-filter
/// detector</strong> (measured — placement decides what the rule can see):
/// <c>ModelProviderRegistry.CreateChatClient</c> wraps this client with
/// <c>FinishReasonDetectingChatClient</c>, and this client wraps the
/// already-fully-assembled primary pipeline (content guard, tool loop,
/// telemetry, attachment resolution, circuit breaker). Falling back requires
/// first seeing that the primary's circuit is open; sitting inside the
/// content-filter detector means a provider-filtered response — which is
/// <em>not</em> an exception at this layer, only a <see cref="ChatResponse"/>
/// with <see cref="ChatFinishReason.ContentFilter"/> — passes straight
/// through untouched. The decision for an answer the PRIMARY gave is the outer
/// detector's; a link built through the same pipeline carries a detector of its
/// own that has judged its answer already, so this client marks it
/// (<see cref="AnsweredByFallbackLink"/>) and the outer detector does not decide
/// again. This client never special-cases content filtering because it never
/// sees it as a failure.
/// </para>
/// <para>
/// <strong>Because the loop is behind this client, not in front of it, a
/// fallback restarts the agent's tool-call turn from scratch</strong> on the
/// fallback provider — the conversation state itself is not carried over;
/// switching providers mid-tool-loop would leave a half-finished conversation
/// state that no provider can resume. A tool call that already completed on
/// an earlier link is not repeated, though: <see cref="GetResponseAsync"/>
/// shares one turn-local <see cref="RecordedToolPlayback"/> ledger across
/// every link it tries — whichever link the model asks the same question on
/// again is answered from the ledger instead of running the tool's body a
/// second time. Only the non-streaming path does this; see the remarks on
/// <see cref="GetStreamingResponseAsync"/> for why. A tool that a
/// <see cref="ChatClientSlot.Turn"/> ring adds below this client is wrapped
/// further down, by the ring right above the loop, which finds the ledger in
/// the request (<see cref="LinkToolLedger"/>).
/// </para>
/// <para>
/// A fallback link carries only <see cref="ModelFallback.Provider"/> and
/// <see cref="ModelFallback.Model"/> (decision): the fallback
/// binding built for it uses every other <see cref="ModelBinding"/> field at
/// its default, not the primary's values.
/// </para>
/// </remarks>
internal sealed class FallbackChatClient : DelegatingChatClient
{
    private readonly ModelBinding _primaryBinding;
    private readonly IChatClient _primaryClient;
    private readonly IReadOnlyList<ModelFallback> _fallbacks;
    private readonly Func<ModelBinding, CancellationToken, ValueTask<IChatClient>> _buildClient;
    private readonly IProviderRetryClassifier? _retryClassifier;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly bool _ringsAddTools;
    private readonly IChatClient?[] _fallbackClients;

    // Never disposed, on purpose. The gate is a binary lock whose wait handle is never read, so it holds
    // nothing to release. A run that is inside the build when the client is disposed still has to leave the
    // gate in its finally; a gate the dispose had closed would turn that Release into an
    // ObjectDisposedException and the run would lose the client it had just built. Disposing a
    // SemaphoreSlim does not wake its waiters either, so closing it would only add a second way to hang.
    private readonly SemaphoreSlim _buildGate = new(1, 1);

    /// <summary>Creates a new fallback client.</summary>
    /// <param name="primaryBinding">The primary binding, whose <see cref="ModelBinding.Fallbacks"/> is the chain.</param>
    /// <param name="primaryClient">The already-assembled primary pipeline.</param>
    /// <param name="buildClient">
    /// Builds the full pipeline for a fallback binding. Passed in rather than
    /// called eagerly: a fallback client is built only once per link that is
    /// actually reached, not once per configured link.
    /// </param>
    /// <param name="retryClassifier">
    /// A consumer-supplied retry decision, consulted before Tracon's
    /// built-in rules (<see cref="ProviderRetryDecision.Unknown"/> defers to
    /// them). If <see langword="null"/>, the built-in rules alone decide —
    /// today's exact behavior.
    /// </param>
    /// <param name="loggerFactory">
    /// Used only to log when <paramref name="retryClassifier"/> throws; the
    /// call still falls back to the built-in rules (an observability
    /// function must not break the model-call path).
    /// </param>
    /// <param name="ringsAddTools">
    /// Whether the links' pipelines hold rings of an agent extension, and so the
    /// ring that takes the ledger out of the request again. An agent without
    /// extensions has neither, and its requests carry nothing extra.
    /// </param>
    /// <remarks>
    /// <para>
    /// <c>DelegatingChatClient</c> keeps its wrapped client in a PRIVATE
    /// field and exposes no protected accessor for it (measured by
    /// reflection) — <paramref name="primaryClient"/> is therefore
    /// also kept in <see cref="_primaryClient"/> and called directly; the base
    /// class is used only for its <see cref="IDisposable"/>/<c>GetService</c>
    /// passthrough, never for <c>base.GetResponseAsync</c>.
    /// </para>
    /// <para>
    /// <paramref name="buildClient"/> is ASYNC (independent audit
    /// finding). It MUST be <c>ModelProviderRegistry.CreateChatClientAsync</c>,
    /// never the sync <c>CreateChatClient</c>: a fallback link is itself a
    /// <see cref="ModelBinding"/> with its own <see cref="ModelBinding.Provider"/>,
    /// and it must go through the SAME tenant credential/egress resolution as
    /// the primary — otherwise a fallback would silently use the global
    /// credential and bypass the tenant's egress policy entirely.
    /// </para>
    /// </remarks>
    public FallbackChatClient(
        ModelBinding primaryBinding,
        IChatClient primaryClient,
        Func<ModelBinding, CancellationToken, ValueTask<IChatClient>> buildClient,
        IProviderRetryClassifier? retryClassifier = null,
        ILoggerFactory? loggerFactory = null,
        bool ringsAddTools = false)
        : base(primaryClient)
    {
        _primaryBinding = primaryBinding;
        _primaryClient = primaryClient;
        _fallbacks = primaryBinding.Fallbacks;
        _fallbackClients = new IChatClient?[_fallbacks.Count];
        _buildClient = buildClient;
        _retryClassifier = retryClassifier;
        _loggerFactory = loggerFactory;
        _ringsAddTools = ringsAddTools;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Builds ONE <see cref="RecordedToolPlayback"/> ledger for the whole
    /// turn: a tool call that completes on one link is recorded into it, and
    /// the next link to ask the same question is answered from there instead
    /// of running the tool's body again — the same mechanism
    /// <see cref="RunContinuationJobHandler"/> uses for a crash-interrupted
    /// run, borrowed here for a provider-interrupted one. The ledger is a
    /// local variable, not <see cref="AsyncLocal{T}"/>: it is threaded
    /// through explicitly via <see cref="ChatOptions.Tools"/> at each link,
    /// the same way <see cref="OptionsForLink"/> already threads the link's
    /// own <see cref="ChatOptions.ModelId"/>.
    /// </remarks>
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var buffer = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        Exception? firstFailure = null;
        var firstFailureReason = FallbackSkipReason.None;

        // Empty at link 0; RunLive so a call with no match runs for real
        // (recordLiveCalls writes it back) instead of being treated as a
        // replay mismatch.
        var toolLedger = new RecordedToolPlayback([], ToolPlaybackMismatchPolicy.RunLive, recordLiveCalls: true);

        for (var index = 0; index <= _fallbacks.Count; index++)
        {
            var client = index == 0
                ? _primaryClient
                : await ResolveFallbackClientAsync(index - 1, cancellationToken).ConfigureAwait(false);
            var callOptions = OptionsForLink(
                options,
                index == 0 ? null : _fallbacks[index - 1].Model,
                new LinkToolLedger(toolLedger));

            // Set by the exception filter below, read by the catch body that
            // follows it. The filter is the only place the failure is
            // classified, so a consumer-supplied IProviderRetryClassifier is
            // still called exactly ONCE per failed link.
            var reason = FallbackSkipReason.None;

            try
            {
                var response = await client.GetResponseAsync(buffer, callOptions, cancellationToken).ConfigureAwait(false);

                if (index > 0)
                {
                    await RecordFallbackUsedAsync(_fallbacks[index - 1], firstFailureReason, cancellationToken).ConfigureAwait(false);

                    // The link's own pipeline has judged this answer; see AnsweredByFallbackLink.
                    AnsweredByFallbackLink.Mark(response);
                }

                return response;
            }
            // 🚨 `when (cancellationToken.IsCancellationRequested)`, not a bare
            // catch. Every official provider SDK calls through HttpClient, and
            // HttpClient reports its OWN request timeout as a
            // TaskCanceledException wrapping a TimeoutException - with nobody
            // having cancelled anything. A bare catch here rethrew that as a
            // cancellation, so a provider timeout never reached the next link:
            // the one failure a fallback chain exists for was the one it
            // skipped. CircuitBreakingChatClient already
            // used this filter; this client did not.
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // A non-retryable failure (auth, an unrecognized error, ...) is
            // never masked by trying the next link — whichever link produced
            // it, from the zero-surprise rule's "zero surprise": hiding a configuration error
            // behind a provider switch costs more than the switch saves.
            catch (Exception ex) when ((reason = ClassifyFailure(ex)) == FallbackSkipReason.None)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A link that cannot read this turn's file says nothing about the chain being unavailable.
                if (reason != FallbackSkipReason.AttachmentUnsupported)
                {
                    firstFailure ??= ex;
                }

                // The reason recorded on the event is the FIRST link's, for
                // the same reason ChainExhausted reports the first failure:
                // "why did we leave the primary" is the operator's question,
                // not "why did link three also fail".
                if (firstFailureReason == FallbackSkipReason.None)
                {
                    firstFailureReason = reason;
                }

                // No link is left to try: report the FIRST failure, not this
                // one — the root cause across a chain of transient failures
                // is more useful than whichever link happened to fail last.
                if (index == _fallbacks.Count)
                {
                    // Every link refused the file: the refusal is the answer.
                    if (firstFailure is null)
                    {
                        throw;
                    }

                    throw ChainExhausted(firstFailure);
                }
            }
        }

        throw ChainExhausted(firstFailure!);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <strong>Carries no tool ledger</strong>: a stream can only fall back
    /// before its first chunk (<c>sawUpdate</c> below), and at that point the
    /// model has not produced any content yet, let alone a tool call — there
    /// is nothing a ledger could ever have recorded. Adding one here would be
    /// pure overhead on every streaming call. <see cref="OptionsForLink"/> is
    /// still used for its <see cref="ChatOptions.ModelId"/> behavior, with no
    /// ledger passed.
    /// </remarks>
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var buffer = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        Exception? firstFailure = null;
        var firstFailureReason = FallbackSkipReason.None;

        for (var index = 0; index <= _fallbacks.Count; index++)
        {
            var client = index == 0
                ? _primaryClient
                : await ResolveFallbackClientAsync(index - 1, cancellationToken).ConfigureAwait(false);
            var callOptions = index == 0 ? options : OptionsForLink(options, _fallbacks[index - 1].Model, toolLedger: null);
            var sawUpdate = false;

            // See GetResponseAsync: the filter classifies once, the catch
            // body reads what it stored.
            var reason = FallbackSkipReason.None;

            // 🚨 A stream cannot be retried past its first frame: once a chunk
            // reached the caller, falling back would either duplicate it or
            // corrupt the sequence. IAsyncEnumerator.MoveNextAsync() is driven
            // by hand (instead of `await foreach`) specifically so a failure on
            // the FIRST call — before any `yield return` — can still select the
            // next link, while a failure after that always propagates as-is.
            var enumerator = client.GetStreamingResponseAsync(buffer, callOptions, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);

            try
            {
                while (true)
                {
                    ChatResponseUpdate update;

                    try
                    {
                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        {
                            break;
                        }

                        update = enumerator.Current;
                    }
                    // Same filter, same reason as GetResponseAsync above: a
                    // provider timeout is not a cancellation.
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    // Already streamed a chunk to the caller, or the failure
                    // is not one this client retries: propagate as-is. See
                    // GetResponseAsync for why a non-retryable failure is
                    // never masked.
                    catch (Exception ex) when (sawUpdate || (reason = ClassifyFailure(ex)) == FallbackSkipReason.None)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // See GetResponseAsync: a refused file is not the chain's failure.
                        if (reason != FallbackSkipReason.AttachmentUnsupported)
                        {
                            firstFailure ??= ex;
                        }

                        if (firstFailureReason == FallbackSkipReason.None)
                        {
                            firstFailureReason = reason;
                        }

                        if (index == _fallbacks.Count)
                        {
                            if (firstFailure is null)
                            {
                                throw;
                            }

                            throw ChainExhausted(firstFailure);
                        }

                        break;
                    }

                    if (!sawUpdate)
                    {
                        sawUpdate = true;

                        if (index > 0)
                        {
                            await RecordFallbackUsedAsync(_fallbacks[index - 1], firstFailureReason, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    if (index > 0)
                    {
                        // The link's own pipeline judges its stream; see AnsweredByFallbackLink.
                        AnsweredByFallbackLink.Mark(update);
                    }

                    yield return update;
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            if (sawUpdate)
            {
                yield break;
            }
        }

        throw ChainExhausted(firstFailure!);
    }

    /// <summary>
    /// Determines whether <paramref name="exception"/> should try the next
    /// fallback link, consulting <see cref="_retryClassifier"/> first when one
    /// is registered.
    /// </summary>
    /// <remarks>
    /// A buried cancellation is checked BEFORE the seam and short-circuits
    /// unconditionally: a consumer's classifier is never even asked about it —
    /// the seam cannot be used to leak a cancellation into a retry. If the
    /// classifier itself throws, the failure is logged and this falls back to
    /// the built-in rules — an extension point must not
    /// break the model-call path it decorates.
    /// </remarks>
    /// <summary>
    /// Decides whether <paramref name="exception"/> makes this link worth
    /// skipping, and names why.
    /// </summary>
    /// <returns>
    /// <see cref="FallbackSkipReason.None"/> when the failure does not fall
    /// back; otherwise the classified reason, which is recorded on the
    /// <see cref="RunEventType.ModelFallbackUsed"/> event.
    /// </returns>
    /// <remarks>
    /// The retry DECISION is unchanged: a cancellation never falls back, a
    /// registered <see cref="IProviderRetryClassifier"/> still wins over the
    /// built-in rules, and a classifier that throws still defers to them.
    /// The built-in rules are consulted for the REASON even when the
    /// consumer's classifier already said <see cref="ProviderRetryDecision.Retry"/>,
    /// so the recorded event names something more specific than "a consumer
    /// rule said so" whenever it can.
    /// </remarks>
    private FallbackSkipReason ClassifyFailure(Exception exception)
    {
        // Neither is the consumer's classifier asked: every link asks the same content guard, so there is no link
        // that could answer a guard's own failure.
        if (FallbackRetryClassifier.IsCancellation(exception) || FallbackRetryClassifier.IsContentGuardFailure(exception))
        {
            return FallbackSkipReason.None;
        }

        if (_retryClassifier is not null)
        {
            try
            {
                var decision = _retryClassifier.Classify(ProviderFailureGraph.DecisionView(exception));

                if (decision == ProviderRetryDecision.DoNotRetry)
                {
                    return FallbackSkipReason.None;
                }

                if (decision == ProviderRetryDecision.Retry)
                {
                    var classified = FallbackRetryClassifier.Classify(exception);

                    return classified == FallbackSkipReason.None
                        ? FallbackSkipReason.Classifier
                        : classified;
                }
            }
            catch (Exception classifierException)
            {
                _loggerFactory?
                    .CreateLogger("Tracon.ModelProvider")
                    .LogError(
                        classifierException,
                        "The registered IProviderRetryClassifier threw; falling back to the built-in retry rules.");
            }
        }

        return FallbackRetryClassifier.Classify(exception);
    }

    /// <summary>
    /// Builds the <see cref="ChatOptions"/> a link is called with.
    /// </summary>
    /// <param name="options">The caller's original options. Never mutated.</param>
    /// <param name="modelId">
    /// The model name to force, or <see langword="null"/> to leave
    /// <see cref="ChatOptions.ModelId"/> exactly as the caller set it (link 0,
    /// the primary).
    /// </param>
    /// <param name="toolLedger">
    /// The turn's shared tool ledger, or <see langword="null"/> on the
    /// streaming path, which never wraps tools (see
    /// <see cref="GetStreamingResponseAsync"/>).
    /// </param>
    /// <remarks>
    /// <para>
    /// A fallback link's <see cref="ModelFallback.Model"/> can legitimately
    /// differ from the primary's — that is the entire point of naming it
    /// separately. Forwarding the primary's <see cref="ChatOptions.ModelId"/>
    /// unchanged would send the wrong model name to a provider that has no
    /// idea what "the primary's model" means.
    /// </para>
    /// <para>
    /// <strong>The caller's <see cref="ChatOptions"/> and its
    /// <see cref="ChatOptions.Tools"/> list are never mutated in place</strong>:
    /// <see cref="ChatOptions.Clone"/> already returns an independent
    /// <see cref="ChatOptions.Tools"/> list, not a shared reference to the
    /// original, and every other option (instructions, reasoning, ...) is
    /// kept intact by it. Only link 0 with no work to do (no forced model, no
    /// tools to wrap) skips cloning entirely and reuses the caller's instance
    /// as-is. This matters because the caller's options can be a cached,
    /// reused object (<c>CompiledAgentCache</c>): a fallback attempt must
    /// never leave that object permanently wrapped for the agent's next,
    /// unrelated run.
    /// </para>
    /// </remarks>
    private ChatOptions? OptionsForLink(ChatOptions? options, string? modelId, LinkToolLedger? toolLedger)
    {
        // Only AIFunction carries a body to gate; a client-side tool
        // declaration (AddClientTool) has none and is passed through
        // unchanged.
        var wrapped = toolLedger is null ? options : toolLedger.Apply(options);
        var carriesLedger = toolLedger is not null && _ringsAddTools;

        if (modelId is null && !carriesLedger)
        {
            return wrapped;
        }

        var linkOptions = wrapped?.Clone() ?? new ChatOptions();

        if (modelId is not null)
        {
            linkOptions.ModelId = modelId;
        }

        if (carriesLedger)
        {
            toolLedger!.Attach(linkOptions);
        }

        return linkOptions;
    }

    /// <summary>Gets the client of a fallback link, building it the first time a run reaches it.</summary>
    /// <remarks>
    /// One compiled agent, and so one instance of this type, serves every concurrent run;
    /// two runs that leave the primary together resolve the same link together. The build
    /// runs under a gate and a run that waited finds the client already built. The gate
    /// honours each run's OWN token, and a build that fails or is cancelled caches nothing,
    /// so the next waiting run builds with its own token instead of inheriting the first
    /// run's outcome. The gate is one for all links: a link is built once in the life of the
    /// agent, so there is no contention worth a gate per link.
    /// </remarks>
    private async ValueTask<IChatClient> ResolveFallbackClientAsync(int fallbackIndex, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _fallbackClients[fallbackIndex]) is { } existing)
        {
            return existing;
        }

        // This cache was a plain Dictionary; eight runs that fell back together
        // built eight pipelines and wrote the dictionary at once.
        await _buildGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_fallbackClients[fallbackIndex] is { } built)
            {
                return built;
            }

            var link = _fallbacks[fallbackIndex];

            // The link runs the same agent's tool loop, so it takes the primary's
            // loop settings as ONE object: the tools' thread-safety does not change
            // with the model, and a harness agent's iteration limit is the agent's,
            // not the model's. Copying the members one by one left a
            // new member at its default on every link.
            var binding = new ModelBinding
            {
                Provider = link.Provider,
                Model = link.Model,
                ToolLoop = _primaryBinding.ToolLoop,
            };

            var client = await _buildClient(binding, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _fallbackClients[fallbackIndex], client);
            return client;
        }
        finally
        {
            _buildGate.Release();
        }
    }

    private async ValueTask RecordFallbackUsedAsync(
        ModelFallback usedLink,
        FallbackSkipReason reason,
        CancellationToken cancellationToken)
    {
        var scope = TraconRunContext.Current;

        // A side-channel call (the compaction summarizer, an aiJudge
        // judge) runs inside the run's scope on a binding of its own. Its
        // fallback is that call's, not the run's: writing the run's attribution
        // made runs.model_id name the judge's fallback model, priced the agent's
        // own tokens at it, and wrote a ModelFallbackUsed event the agent's model
        // never caused. The side channel learns the answering model here and
        // prices its own share at it.
        if (scope?.SideChannelFallback is { } sideChannel)
        {
            sideChannel.Record(usedLink.Provider, usedLink.Model);

            // The run's event stream no longer carries this fallback, so the
            // log is where an operator sees that a side channel's primary failed.
            LogFallbackOutsideTheRun(usedLink, reason, "A side-channel model call");

            return;
        }

        // The event says "the model of THIS run fell back". A scope with an event writer and no model attribution is
        // not a run that has a model: the root of a workflow, whose function node made this call. Its record has no
        // model to change (model_id and the cost are the agent runs'), so the event on its stream said something that
        // nothing else in the record said. The log carries it, as it does for a side channel.
        if (scope is { Writer: not null, FallbackAttribution: null })
        {
            LogFallbackOutsideTheRun(usedLink, reason, "A model call of a function node");

            return;
        }

        scope?.FallbackAttribution?.Record(usedLink.Provider, usedLink.Model);

        if (scope?.Writer is not { } writer)
        {
            return;
        }

        var payload = JsonSerializer.Serialize(
            new ModelFallbackUsedEventPayload
            {
                PrimaryProvider = _primaryBinding.Provider,
                PrimaryModel = _primaryBinding.Model,
                FallbackProvider = usedLink.Provider,
                FallbackModel = usedLink.Model,
                Reason = reason.ToWireValue(),
            },
            TraconCoreJsonContext.Default.ModelFallbackUsedEventPayload);

        await writer.AppendAsync(
            new RunEventDraft(RunEventType.ModelFallbackUsed)
            {
                Text = $"{usedLink.Provider}/{usedLink.Model}",
                Payload = payload,
            },
            cancellationToken).ConfigureAwait(false);
    }

    private void LogFallbackOutsideTheRun(ModelFallback usedLink, FallbackSkipReason reason, string caller)
    {
        var logger = _loggerFactory?.CreateLogger("Tracon.ModelProvider");

        if (logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "{Caller} fell back from {PrimaryProvider}/{PrimaryModel} to {FallbackProvider}/{FallbackModel} ({Reason}). The run's own model is unchanged.",
                caller,
                _primaryBinding.Provider,
                _primaryBinding.Model,
                usedLink.Provider,
                usedLink.Model,
                reason.ToWireValue());
        }
    }

    private TraconProviderUnavailableException ChainExhausted(Exception firstFailure)
    {
        var triedProviders = new List<string>(_fallbacks.Count + 1) { _primaryBinding.Provider };

        foreach (var fallback in _fallbacks)
        {
            triedProviders.Add(fallback.Provider);
        }

        return new TraconProviderUnavailableException(
            $"All providers in the fallback chain failed (tried: {string.Join(", ", triedProviders)}).",
            firstFailure)
        {
            ProviderName = _primaryBinding.Provider,
        };
    }
}

/// <summary>The <see cref="RunEventType.ModelFallbackUsed"/> event payload.</summary>
internal sealed record ModelFallbackUsedEventPayload
{
    /// <summary>Gets the primary provider that was skipped.</summary>
    public required string PrimaryProvider { get; init; }

    /// <summary>Gets the primary model that was skipped.</summary>
    public required string PrimaryModel { get; init; }

    /// <summary>Gets the fallback provider that answered instead.</summary>
    public required string FallbackProvider { get; init; }

    /// <summary>Gets the fallback model that answered instead.</summary>
    public required string FallbackModel { get; init; }

    /// <summary>
    /// Gets the classified reason the primary link was skipped
    /// (<see cref="FallbackSkipReason"/>'s wire value).
    /// </summary>
    /// <remarks>
    /// Never the provider's own message: a provider message can quote the
    /// request or the response body, and a run event is permanent.
    /// </remarks>
    public required string Reason { get; init; }
}

/// <summary>Why a model link was skipped in favor of the next fallback link.</summary>
/// <remarks>
/// A CLOSED SET. The wire values are written into the
/// <see cref="RunEventType.ModelFallbackUsed"/> event payload and read by
/// operators and consumer dashboards, so an existing value never changes
/// meaning and never disappears; a new cause gets a NEW value.
/// </remarks>
internal enum FallbackSkipReason
{
    /// <summary>The failure does not fall back; the link's error propagates.</summary>
    None = 0,

    /// <summary>The circuit breaker already reported the provider as down.</summary>
    ProviderUnavailable = 1,

    /// <summary>The provider reported a rate limit.</summary>
    RateLimited = 2,

    /// <summary>The provider answered with a retryable HTTP status.</summary>
    HttpError = 3,

    /// <summary>The call never reached the provider (connection, DNS, stream reset).</summary>
    TransportError = 4,

    /// <summary>
    /// A consumer-registered <see cref="IProviderRetryClassifier"/> decided to
    /// retry a failure the built-in rules do not recognize.
    /// </summary>
    Classifier = 5,

    /// <summary>The provider did not answer within its own deadline.</summary>
    /// <remarks>
    /// Distinct from <see cref="TransportError"/>: the call DID reach the
    /// provider, it just never came back. An operator reading the fallback
    /// event needs to tell "the provider is unreachable" from "the provider is
    /// overloaded", because the two have different responses.
    /// </remarks>
    Timeout = 6,

    /// <summary>The provider answered and the client could not read the answer (empty, cut short or not JSON).</summary>
    /// <remarks>
    /// Distinct from <see cref="TransportError"/>, where nothing came back, and from <see cref="HttpError"/>, where
    /// the answer carried a retryable status: this answer carried a success status and a body no client could use.
    /// </remarks>
    UnreadableResponse = 7,

    /// <summary>The link's API cannot carry a file of this turn, so its request was not sent.</summary>
    AttachmentUnsupported = 8,
}

/// <summary>Maps <see cref="FallbackSkipReason"/> to its stable wire value.</summary>
internal static class FallbackSkipReasonExtensions
{
    /// <summary>Gets the wire value written into the run event payload.</summary>
    /// <param name="reason">The reason to write.</param>
    /// <returns>The stable, lower-case wire value.</returns>
    public static string ToWireValue(this FallbackSkipReason reason) => reason switch
    {
        FallbackSkipReason.ProviderUnavailable => "provider_unavailable",
        FallbackSkipReason.RateLimited => "rate_limited",
        FallbackSkipReason.HttpError => "http_error",
        FallbackSkipReason.TransportError => "transport_error",
        FallbackSkipReason.Classifier => "classifier",
        FallbackSkipReason.Timeout => "timeout",
        FallbackSkipReason.UnreadableResponse => "unreadable_response",
        FallbackSkipReason.AttachmentUnsupported => TraconErrorTypes.AttachmentUnsupported,

        // Unreachable through FallbackChatClient (an event is only written
        // once a link was actually skipped), but a total switch keeps the
        // payload's contract "always a value" true if that ever changes.
        _ => "unknown",
    };
}

/// <summary>
/// Decides whether a model-call failure is worth retrying on the next
/// <see cref="ModelBinding.Fallbacks"/> link.
/// </summary>
/// <remarks>
/// <para>
/// <c>Tracon.Core</c> has no compile-time reference to a provider
/// SDK's exception types (<c>System.ClientModel.ClientResultException</c>,
/// <c>Azure.RequestFailedException</c>, ...) — only the individual provider
/// packages do. This mirrors <see cref="DefaultRunErrorClassifier"/>'s
/// approach: classification runs on the exception's type NAME and MESSAGE as
/// text, not on a typed catch.
/// </para>
/// <para>
/// <strong>A bare connection failure never reaches the outer catch as
/// itself</strong> — measured against the real OpenAI 2.15.0 client (probe,
/// 2026-12-21; the release before it gave the same chain, first measured on 2026-10-16): pointing it at a port nothing listens on throws
/// <see cref="AggregateException"/> ("Retry failed after 4 tries...") whose
/// <see cref="Exception.InnerException"/> is
/// <c>System.ClientModel.ClientResultException</c> ("Connection refused
/// (...)") — a message with NO "HTTP nnn" text, because no response was ever
/// received to report a status for. <see cref="IsRetryable"/> therefore
/// inspects the WHOLE exception graph (<see cref="ProviderFailureGraph.Frames"/>: self,
/// <see cref="Exception.InnerException"/> recursively, and every branch of an
/// <see cref="AggregateException"/>), not just the outermost exception — the
/// same lesson (real SDKs don't throw the type you'd guess) applied one
/// layer deeper.
/// </para>
/// <para>
/// <strong>An answer that arrived and could not be read is not a type, it is a
/// provenance.</strong> A <c>200</c> with an empty body, a body cut short or a
/// page that is not JSON makes the SDK throw a JSON reader failure, which no
/// type or text rule can tell from the same exception raised by a tool or by the
/// writing of a request. <see cref="ProviderFailureTaggingChatClient"/> sits
/// directly above the provider client, where only the client's own exceptions
/// pass, and marks the reader failure there (<see cref="UnreadableProviderResponse"/>);
/// the rule reads that mark and nothing else, so a tool's JSON failure never
/// moves a call to another provider.
/// </para>
/// <para>
/// The list is a closed, positive set: an unrecognized failure does
/// <strong>not</strong> retry by default. A silent provider switch on an
/// error nobody anticipated is a worse outcome than surfacing the error.
/// </para>
/// </remarks>
internal static partial class FallbackRetryClassifier
{
    /// <summary>
    /// Determines whether <paramref name="exception"/> should try the next
    /// fallback link.
    /// </summary>
    /// <remarks>
    /// Derived from <see cref="Classify"/> rather than repeating its rules.
    /// The two answers must never disagree: the decision "do we fall back"
    /// and the recorded reason "why did we fall back" come from a single
    /// expression, so a rule added to one cannot go missing from the other.
    /// </remarks>
    public static bool IsRetryable(Exception exception)
        => Classify(exception) != FallbackSkipReason.None;

    /// <summary>
    /// Classifies why <paramref name="exception"/> makes the current link
    /// worth skipping, or <see cref="FallbackSkipReason.None"/> when it does
    /// not.
    /// </summary>
    /// <remarks>
    /// The returned value is written into the
    /// <see cref="RunEventType.ModelFallbackUsed"/> event payload. It is a
    /// CLOSED SET, never the provider's own message: a provider message can
    /// quote the request or the response body, and a run event is permanent
    /// (the same rule <c>ProviderFailureNormalizer</c> applies at the outer
    /// model-call boundary).
    /// </remarks>
    public static FallbackSkipReason Classify(Exception exception)
    {
        // A guard that failed carries its service's own status in its graph; the model provider answered fine.
        if (IsCancellation(exception) || IsContentGuardFailure(exception))
        {
            return FallbackSkipReason.None;
        }

        // Read before every text rule: the message names a media type the caller chose.
        if (ProviderFailureGraph.Frames(exception).Any(static frame => frame is TraconAttachmentUnsupportedException))
        {
            return FallbackSkipReason.AttachmentUnsupported;
        }

        // A permanent 4xx never moves to the next link. The next
        // provider gets the same request: a bad body, an unknown model name or
        // a conflict does not get better on another provider, and switching
        // hides the mistake. Only 401/403 were checked before, so a 404 on an
        // SDK wrapper type fell through to the transport rule at the end and
        // switched. Checked before every rule that can retry, across the whole
        // graph, and read with the same helper the workflow node retry uses,
        // so the two retry decisions cannot disagree about a status.
        if (ProviderHttpStatus.IsPermanentFailure(exception))
        {
            return FallbackSkipReason.None;
        }

        // Checked before the message patterns below: a timed-out call carries
        // no HTTP status to recognize, and its own exception type is the only
        // signal there is.
        if (IsTimeout(exception))
        {
            return FallbackSkipReason.Timeout;
        }

        foreach (var candidate in ProviderFailureGraph.Frames(exception))
        {
            if (candidate is TraconProviderUnavailableException)
            {
                // The circuit breaker reports the provider as already down —
                // exactly the case this chain exists to route around.
                return FallbackSkipReason.ProviderUnavailable;
            }

            // Never retryable even when otherwise recognized as an HTTP
            // error below: hiding a configuration mistake behind a provider
            // switch costs more than the switch saves. Checked across the
            // whole graph, and BEFORE any "retry" match, so an auth failure
            // wrapped alongside an unrelated retryable-looking inner frame
            // still wins. The veto above reads only the FIRST status in
            // the graph; this loop is what still finds a 401/403 behind an
            // outer frame that carries a 5xx.
            if (ProviderHttpStatus.ReadFrame(candidate) is 401 or 403)
            {
                return FallbackSkipReason.None;
            }
        }

        foreach (var candidate in ProviderFailureGraph.Frames(exception))
        {
            // A JSON reader message quotes the byte position it stopped at, and a text rule could take that number for a
            // status, so the text rule skips the reader's own frames and the tag that carries its message.
            if (candidate is not JsonException
                && candidate is not ForeignProviderInvocationException { Original: JsonException }
                && RateLimitPattern().IsMatch(candidate.Message))
            {
                return FallbackSkipReason.RateLimited;
            }

            // The status is read with the one reader every retry decision
            // uses; a text pattern of its own here knew only "HTTP nnn".
            switch (ProviderHttpStatus.ReadFrame(candidate))
            {
                case 429:
                    return FallbackSkipReason.RateLimited;
                case >= 500 and <= 599:
                    return FallbackSkipReason.HttpError;
            }
        }

        // An answer that arrived and could not be read (empty, cut short, not JSON) carries no status and no transport
        // type. The ring directly above the provider client marked it. The mark is read after the vetoes above (a
        // permanent status or an auth failure anywhere in the graph still wins) and after the status rules, so a gateway
        // page that came with a 502 keeps the reason it always had.
        foreach (var candidate in ProviderFailureGraph.Frames(exception))
        {
            if (UnreadableProviderResponse.IsMarked(candidate))
            {
                return FallbackSkipReason.UnreadableResponse;
            }
        }

        // No frame in the graph carries a 5xx/429 status, and none carries a
        // permanent 4xx (the veto at the top). Usually the call never got far
        // enough to receive a status (connection refused, DNS, stream reset,
        // ...). At this point a known transport/SDK-client type is itself the
        // signal — a status-less ClientResultException/RequestFailedException
        // is, by construction, a connection failure. 🚨 This comment used to
        // say an unrecognized 4xx "was already handled above"; only 401/403
        // were, and every other 4xx on a wrapper type switched provider here
        // A status that can still reach this point is a transient
        // one: 408. Since then a 5xx/429 that only HttpRequestException.StatusCode
        // carries is read above, like every other status.
        foreach (var candidate in ProviderFailureGraph.Frames(exception))
        {
            if (TransportExceptionTypePattern().IsMatch(candidate.GetType().FullName ?? string.Empty))
            {
                return FallbackSkipReason.TransportError;
            }
        }

        return FallbackSkipReason.None;
    }

    /// <summary>
    /// Determines whether a cancellation is buried anywhere in
    /// <paramref name="exception"/>'s graph (the SDK's own retry pipeline can
    /// wrap one inside an <see cref="AggregateException"/>).
    /// </summary>
    /// <remarks>
    /// Checked BEFORE <see cref="IProviderRetryClassifier"/> is ever
    /// consulted (<see cref="FallbackChatClient"/>) — a cancellation must
    /// never be turned into a retry, and a consumer's classifier cannot
    /// override that.
    /// </remarks>
    internal static bool IsCancellation(Exception exception)
    {
        // 🚨 A timeout is NOT a cancellation, even though .NET reports it as
        // one. HttpClient raises TaskCanceledException with an inner
        // TimeoutException when ITS OWN deadline elapses - the exception type
        // alone cannot tell that apart from a caller pressing stop, so the
        // graph is asked for a timeout signal first. Without this, a provider
        // timeout was recorded as a cancelled run and returned to the client
        // as an empty success.
        if (IsTimeout(exception))
        {
            return false;
        }

        foreach (var candidate in ProviderFailureGraph.Frames(exception))
        {
            if (candidate is OperationCanceledException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Determines whether a content guard's own failure is anywhere in <paramref name="exception"/>'s graph.</summary>
    /// <param name="exception">The failure.</param>
    /// <returns><see langword="true"/> when a frame is a <see cref="TraconContentGuardException"/>.</returns>
    internal static bool IsContentGuardFailure(Exception exception)
        => ProviderFailureGraph.Frames(exception).Any(static frame => frame is TraconContentGuardException);

    /// <summary>
    /// Determines whether a timeout is buried anywhere in
    /// <paramref name="exception"/>'s graph.
    /// </summary>
    /// <remarks>
    /// Two signals, because SDKs differ: a <see cref="TimeoutException"/> frame
    /// (what <c>HttpClient</c> attaches) or a message that says so (what an SDK
    /// wrapping its own transport tends to produce). The message pattern is the
    /// same one <c>DefaultRunErrorClassifier</c> uses, so a failure cannot be a
    /// timeout to one and not to the other.
    /// </remarks>
    internal static bool IsTimeout(Exception exception)
    {
        foreach (var candidate in ProviderFailureGraph.Frames(exception))
        {
            if (candidate is TimeoutException)
            {
                return true;
            }

            if (TimeoutPattern().IsMatch(candidate.Message))
            {
                return true;
            }
        }

        return false;
    }

    // 🚨 Kept character-for-character identical to DefaultRunErrorClassifier's
    // TimeoutPattern. The two answer the same question at two layers - "should
    // the next link be tried" and "which error class is recorded" - and a
    // failure that is a timeout to one but not to the other would produce a
    // run recorded as something the fallback chain never treated as a timeout.
    [GeneratedRegex(
        @"timeoutexception|\btimed?[\s_-]?out\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex TimeoutPattern();

    [GeneratedRegex(
        @"\b429\b|toomanyrequests|\brate[\s_-]?limit(?:ed|ing)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex RateLimitPattern();

    // 🚨 Measured: includes the SDK WRAPPER types too
    // (clientresultexception/requestfailedexception/apiexception), not just
    // the bare .NET ones — this is safe ONLY because this pattern is checked
    // LAST, after every permanent 4xx (the veto) and every 5xx/429
    // message already had a chance to match above. A wrapper exception with
    // no status text is, by construction, a connection-level failure.
    [GeneratedRegex(
        @"httprequestexception|socketexception|ioexception|clientresultexception|requestfailedexception|apiexception|aggregateexception",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex TransportExceptionTypePattern();
}
