using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>The immutable facts of a conversation connection.</summary>
/// <remarks>
/// The tenant and the session resolve while the connection is established and
/// stay <strong>constant</strong> for the whole connection. A tenant or
/// session value that arrives inside a frame is not accepted: to change the tenant
/// on a long-lived connection is to move authorization after the handshake.
/// </remarks>
internal sealed record VoiceConversationRequest
{
    /// <summary>Gets the tenant that was resolved while the connection was established.</summary>
    public required string TenantId { get; init; }

    /// <summary>Gets the identifier of the agent session that the conversation runs on.</summary>
    public required string SessionId { get; init; }

    /// <summary>Gets the actor that opened the connection, for the audit trail.</summary>
    public string? CreatedBy { get; init; }

    /// <summary>Gets the authenticated caller, handed to the host's connection resolver; <see langword="null"/> when none was given.</summary>
    public ClaimsPrincipal? User { get; init; }
}

/// <summary>The two speech providers of one conversation connection.</summary>
/// <remarks>
/// Resolved once, while the connection is established, through the tenant's
/// provider checks; every turn of the connection uses the same pair.
/// </remarks>
/// <param name="Transcriber">The transcriber, carrying the tenant's credential when it has one.</param>
/// <param name="Synthesizer">The synthesizer, carrying the tenant's credential when it has one.</param>
internal readonly record struct VoiceConversationProviders(ISpeechTranscriber Transcriber, ISpeechSynthesizer Synthesizer);

/// <summary>
/// Runs the real-time conversation pipeline: audio comes in, text is transcribed,
/// the <strong>existing run path</strong> processes it, and audio goes out.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Option A.</strong> Audio is not proxied to the real-time API of the
/// provider; the streaming run path of the agent itself is called. The price is
/// latency, and the return is <em>everything</em>: the run record, spans, cost,
/// tool approval, tenancy and quota all work in a voice turn exactly as they do
/// elsewhere. Tracon is a control plane; it cannot suspend those promises for
/// voice.
/// </para>
/// <para>
/// The driver lives in <c>Tracon.Core</c> and is <strong>provider
/// independent</strong>: it knows only the <see cref="ISpeechTranscriber"/> and
/// <see cref="ISpeechSynthesizer"/> abstractions. ElevenLabs is one implementation.
/// </para>
/// <para>
/// The concurrency model is three rules: a <em>single</em> receive loop reads the
/// frames; turn processing runs on a separate task (otherwise <c>cancel</c> could
/// not be read until the turn ended); and every send passes through one gate,
/// because a <see cref="WebSocket"/> supports only one send at a time.
/// </para>
/// </remarks>
internal sealed partial class VoiceConversationDriver
{
    private const int ReceiveBufferSize = 16 * 1024;

    // How long the server waits for the client to answer its close frame before it drops the connection. A client that
    // reads nothing never answers, and without a bound the handler and the tenant's connection slot would be held for ever.
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    private readonly IAgentCatalog _catalog;
    private readonly AgentSessionManager _sessions;
    private readonly ISpeechTranscriber? _transcriber;
    private readonly ISpeechSynthesizer? _synthesizer;
    private readonly ISpeechProviderResolver _speechProviders;
    private readonly ChatHistoryProvider _chatHistory;
    private readonly VoiceSessionRecorder _recorder;
    private readonly VoiceAudioArchive _audioArchive;
    private readonly VoiceConversationOptions _options;
    private readonly ILogger<VoiceConversationDriver> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly VoiceHistoryWriter _history;
    private readonly VoiceConversationEndRegistry _endRegistry;
    private readonly IVoicePricingReader? _pricing;
    private readonly VoiceHostContext _host;

    /// <summary>Initializes a new instance of the <see cref="VoiceConversationDriver"/> class.</summary>
    /// <param name="catalog">The agent catalog.</param>
    /// <param name="sessions">The session manager.</param>
    /// <param name="chatHistory">The chat history provider.</param>
    /// <param name="recorder">Writes the conversation's record and tells the host's observers that it ended.</param>
    /// <param name="audioArchive">Stores the spoken audio when the host keeps it.</param>
    /// <param name="options">The conversation options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="transcriber">
    /// The transcription provider. When it is <see langword="null"/> a conversation
    /// cannot open (see <see cref="IsReady"/>).
    /// </param>
    /// <param name="synthesizer">The synthesis provider.</param>
    /// <param name="speechProviders">
    /// Resolves the providers of each connection through the tenant's checks.
    /// </param>
    /// <param name="endRegistry">Finds the connection that runs a turn when the agent asks to end the conversation.</param>
    /// <param name="pricing">Prices the conversation for its record; <see langword="null"/> leaves the record unpriced.</param>
    /// <param name="host">What the host around the connections says: that it is stopping.</param>
    /// <param name="timeProvider">The time source.</param>
    /// <exception cref="ArgumentNullException">One of the required dependencies is <see langword="null"/>.</exception>
    public VoiceConversationDriver(
        IAgentCatalog catalog,
        AgentSessionManager sessions,
        ChatHistoryProvider chatHistory,
        VoiceSessionRecorder recorder,
        VoiceAudioArchive audioArchive,
        IOptions<VoiceConversationOptions> options,
        ILogger<VoiceConversationDriver> logger,
        ISpeechTranscriber? transcriber,
        ISpeechSynthesizer? synthesizer,
        ISpeechProviderResolver speechProviders,
        VoiceConversationEndRegistry endRegistry,
        IVoicePricingReader? pricing,
        VoiceHostContext host,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(chatHistory);
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(audioArchive);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(speechProviders);
        ArgumentNullException.ThrowIfNull(endRegistry);
        ArgumentNullException.ThrowIfNull(host);

        _catalog = catalog;
        _sessions = sessions;
        _chatHistory = chatHistory;
        _recorder = recorder;
        _audioArchive = audioArchive;
        _options = options.Value;
        _logger = logger;
        _transcriber = transcriber;
        _synthesizer = synthesizer;
        _speechProviders = speechProviders;
        _endRegistry = endRegistry;
        _pricing = pricing;
        _host = host;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _history = new VoiceHistoryWriter(chatHistory, sessions, logger);

        Limiter = new VoiceConnectionLimiter(_options.MaxConcurrentConnectionsPerTenant);
    }

    /// <summary>Gets the per-tenant concurrent connection limiter.</summary>
    /// <remarks>
    /// The endpoint reserves a slot <strong>before it upgrades</strong> the socket:
    /// when the limit is full the client sees an HTTP error. To close the socket
    /// after the upgrade is a far worse way to tell the client the reason.
    /// </remarks>
    public VoiceConnectionLimiter Limiter { get; }

    /// <summary>
    /// Gets a value that indicates whether both providers that a conversation needs are registered.
    /// </summary>
    /// <remarks>
    /// Transcription <em>and</em> synthesis are both necessary: with only one of them
    /// the conversation would be one way, and that is not a conversation.
    /// </remarks>
    public bool IsReady => _transcriber is not null && _synthesizer is not null;

    /// <summary>Gets a value that indicates whether the audio is stored.</summary>
    /// <remarks>
    /// The user interface <strong>shows</strong> this value to the user; the audio is
    /// never recorded silently.
    /// </remarks>
    public bool PersistAudio => _options.PersistAudio;

    /// <summary>
    /// Resolves the providers of one connection through the current tenant's checks.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The transcriber and the synthesizer the connection uses.</returns>
    /// <exception cref="TraconTenantProviderRefusedException">The tenant's checks refuse one of the providers.</exception>
    /// <remarks>
    /// The endpoint calls this BEFORE it reserves a slot and upgrades the socket: a
    /// refused tenant sees an HTTP error, holds no slot, and no audio reaches a
    /// provider. Both providers are checked; audio goes to the transcriber and the
    /// answer's text to the synthesizer.
    /// </remarks>
    public async ValueTask<VoiceConversationProviders> ResolveProvidersAsync(CancellationToken cancellationToken)
    {
        var transcriber = await _speechProviders.GetTranscriberAsync(null, cancellationToken).ConfigureAwait(false);
        var synthesizer = await _speechProviders.GetSynthesizerAsync(null, cancellationToken).ConfigureAwait(false);

        return new VoiceConversationProviders(transcriber, synthesizer);
    }

    /// <summary>Runs one conversation connection from start to end.</summary>
    /// <param name="socket">The upgraded socket.</param>
    /// <param name="request">The immutable facts of the connection.</param>
    /// <param name="providers">The providers <see cref="ResolveProvidersAsync"/> returned for the connection.</param>
    /// <param name="cancellationToken">The server shutdown token.</param>
    /// <returns>A task that completes when the connection closes.</returns>
    /// <exception cref="ArgumentNullException">One of the parameters is <see langword="null"/>.</exception>
    public async Task RunAsync(
        WebSocket socket,
        VoiceConversationRequest request,
        VoiceConversationProviders providers,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(request);

        if (providers.Transcriber is null || providers.Synthesizer is null)
        {
            throw new ArgumentException(
                "Resolve the providers with ResolveProvidersAsync before running the connection.",
                nameof(providers));
        }

        using var connection = new VoiceConnection(this, socket, request, providers.Transcriber, providers.Synthesizer);

        await connection.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A received WebSocket frame.</summary>
    private readonly record struct VoiceFrame(WebSocketMessageType Type, ReadOnlyMemory<byte> Payload)
    {
        public static VoiceFrame Close => new(WebSocketMessageType.Close, ReadOnlyMemory<byte>.Empty);

        public bool IsClose => Type == WebSocketMessageType.Close;

        public bool IsBinary => Type == WebSocketMessageType.Binary;
    }

    /// <summary>The state and the loop of a single connection.</summary>
    /// <remarks>
    /// It is a separate class for one reason: per-connection state (the buffer, the
    /// session, the counters) cannot live in the fields of the driver — the driver is
    /// a singleton and every connection shares it.
    /// </remarks>
    private sealed partial class VoiceConnection(
        VoiceConversationDriver driver,
        WebSocket socket,
        VoiceConversationRequest request,
        ISpeechTranscriber transcriber,
        ISpeechSynthesizer synthesizer) : IDisposable
    {
        private readonly SemaphoreSlim _sendGate = new(1, 1);

        /// <summary>
        /// The lock of the state machine. The lock <em>is the object itself</em>: a
        /// separate <c>object</c> field would trigger MA0158, and the state machine
        /// needs no other lock.
        /// </summary>
        private readonly VoiceConversationStateMachine _state = new();
        private readonly VoiceConversationOptions _options = driver._options;
        private readonly byte[] _receiveBuffer = new byte[ReceiveBufferSize];

        private VoiceUtteranceBuffer? _buffer;
        private AIAgent? _agent;
        private AgentSession? _session;
        private string _agentName = string.Empty;
        private string? _voiceId;

        // What the host's resolver decided (null / false without one): the parameter values every turn binds, whether the
        // run reads them as the host's own, and how the conversation opens.
        private IReadOnlyDictionary<string, string>? _parameters;
        private bool _hostDecided;
        private string? _greeting;
        private string? _openingPrompt;

        private decimal _inputSeconds;
        private long _outputChars;
        private string? _transcriptionModel;

        // Set by the end_conversation tool from inside a run, read by the turn task when the answer is spoken.
        private volatile bool _endRequested;

        // The turns (the opening included) that ended with an error frame because a provider, the model or the run failed.
        // Written by the turn task, read when the record is written; a refusal and a cut-off turn are not failures.
        private int _failedTurns;

        // The run the current turn started (null until it starts one), told to the host's turn error resolver.
        private Guid? _turnRunId;

        // The connection's own token: the turn's token is cancelled by a barge-in, the connection's only when the client leaves.
        private CancellationToken _connectionToken;

        // Why the connection will close; the first decision stands, and it is guarded by the state lock. Decided by the agent,
        // a limit, the host stopping or a failed start; a close the client starts is decided only when nothing else was.
        private VoiceSessionEndReason? _endReason;

        // The limit the host's resolver set for this connection (null: the global one), and whether it is what ended it.
        private TimeSpan? _hostLimit;
        private TimeSpan? _hostIdleLimit;
        private bool _hostLimitReached;

        // Completed when something other than a frame ended the conversation (the agent, the host stopping), to wake the
        // receive loop. The pending read is never cancelled: cancelling a read aborts a real socket and resets the
        // connection, so the close the client should read never goes out.
        private readonly TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<VoiceFrame>? _pendingReceive;

        private Task _turn = Task.CompletedTask;
        private CancellationTokenSource? _turnCancellation;

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            var started = driver._timeProvider.GetUtcNow();
            var recordId = TraconId.NewId();
            var reason = VoiceSessionEndReason.Client;
            _connectionToken = cancellationToken;

            // A host that stops ends the conversation with its own reason and wakes the loop that waits for a frame.
            var stopping = driver._host.OnStopping(HostIsStopping);

            try
            {
                reason = await PumpAsync(started, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The request was aborted: the client is gone, or the host cut the connection at the end of its shutdown wait
                // (the host's own stop decided the reason before that).
                reason = VoiceSessionEndReason.Client;
            }
            catch (WebSocketException exception)
            {
                // The client cut the connection abruptly. This is not a server error; the record is still written.
                reason = VoiceSessionEndReason.Client;
                driver._logger.LogDebug(exception, "The voice socket closed unexpectedly.");
            }
            catch (Exception exception) when (exception is TraconException or InvalidOperationException or JsonException)
            {
                reason = VoiceSessionEndReason.Error;
                driver._logger.LogError(exception, "The voice connection closed with an error.");
            }
            finally
            {
                await stopping.DisposeAsync().ConfigureAwait(false);

                // 🚨 The first decision stands. A client that drops the connection the moment it reads `ended` makes the read
                // fail, and the reason of that failure must not replace the one that was decided before the frame went out.
                reason = GetEndReason() ?? reason;

                await ShutdownAsync(recordId, started, reason).ConfigureAwait(false);
            }
        }

        /// <summary>The host began to stop: the conversation ends and the loop that waits for a frame wakes.</summary>
        private void HostIsStopping()
        {
            SetEndReason(VoiceSessionEndReason.ServerShutdown);
            _wake.TrySetResult();
        }

        /// <summary>The single loop that reads the frames.</summary>
        /// <remarks>
        /// One read stays pending and is never cancelled by this loop. What ends the wait is the first of the read, the wake and
        /// a timer on the host's clock; a timer that fires says which limit was reached.
        /// </remarks>
        private async Task<VoiceSessionEndReason> PumpAsync(DateTimeOffset started, CancellationToken cancellationToken)
        {
            while (!IsClosed() && socket.State == WebSocketState.Open)
            {
                if (GetEndReason() is { } decided)
                {
                    return decided;
                }

                // The limit of a connection is the host's, once its resolver has set one, and otherwise the global one.
                var deadline = started + (_hostLimit ?? _options.MaxConnectionDuration);
                var untilDeadline = deadline - driver._timeProvider.GetUtcNow();

                if (untilDeadline <= TimeSpan.Zero)
                {
                    return LimitReached();
                }

                var idleLimit = _hostIdleLimit ?? _options.IdleTimeout;
                var wait = untilDeadline < idleLimit ? untilDeadline : idleLimit;
                var durationIsNext = wait == untilDeadline;

                _pendingReceive ??= StartReceive(cancellationToken);

                using var timerCancellation = new CancellationTokenSource();
                var timer = Task.Delay(wait, driver._timeProvider, timerCancellation.Token);

                await Task.WhenAny(_pendingReceive, _wake.Task, timer).ConfigureAwait(false);
                await timerCancellation.CancelAsync().ConfigureAwait(false);

                // What woke the loop was decided before it woke it (the agent, the host), so that decision answers.
                if (_wake.Task.IsCompleted)
                {
                    return GetEndReason() ?? VoiceSessionEndReason.Client;
                }

                if (!_pendingReceive.IsCompleted)
                {
                    // The timer fired. The wait we used tells which limit was reached; the two limits close differently.
                    return durationIsNext ? LimitReached() : IdleLimitReached();
                }

                var frame = await _pendingReceive.ConfigureAwait(false);

                _pendingReceive = null;

                if (frame.IsClose)
                {
                    Stop();
                    return VoiceSessionEndReason.Client;
                }

                if (frame.IsBinary)
                {
                    HandleAudio(frame.Payload.Span);
                    continue;
                }

                if (await HandleControlAsync(frame.Payload, cancellationToken).ConfigureAwait(false))
                {
                    return VoiceSessionEndReason.Client;
                }
            }

            return VoiceSessionEndReason.Client;
        }

        private VoiceSessionEndReason IdleLimitReached()
        {
            TrySetEndReason(VoiceSessionEndReason.IdleTimeout);

            return VoiceSessionEndReason.IdleTimeout;
        }

        /// <summary>The connection's time limit was reached; the host's own limit tells the client not to come back.</summary>
        private VoiceSessionEndReason LimitReached()
        {
            if (TrySetEndReason(VoiceSessionEndReason.DurationLimit) && _hostLimit is not null)
            {
                _hostLimitReached = true;
            }

            return VoiceSessionEndReason.DurationLimit;
        }

    }
}
