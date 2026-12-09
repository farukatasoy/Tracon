namespace Tracon;

/// <summary>Options of the real-time voice conversation layer.</summary>
/// <remarks>
/// <para>
/// This capability <strong>changes the hosting model</strong>. A conversation
/// connection stays open for minutes and binds to one server instance (a sticky
/// session). The capability is therefore optional: no WebSocket endpoint opens and
/// no behaviour changes until <c>UseVoiceConversation()</c> is called.
/// </para>
/// <para>
/// The type is <strong>not</strong> a <c>record</c>: option classes must
/// not produce a <c>ToString</c> that can be written to a log.
/// </para>
/// </remarks>
public sealed class VoiceConversationOptions
{
    /// <summary>The default name of the configuration section.</summary>
    public const string SectionName = "Tracon:Voice:Conversation";

    /// <summary>
    /// Gets or sets the maximum number of conversation connections that one tenant
    /// can hold open at the same time. The default is 5.
    /// </summary>
    /// <remarks>
    /// An open connection is not a server thread, but it holds a socket, a buffer and
    /// an agent session. An unlimited number of connections would let a single tenant
    /// fill the server.
    /// </remarks>
    public int MaxConcurrentConnectionsPerTenant { get; set; } = 5;

    /// <summary>
    /// Gets or sets the longest time that a connection can stay open. The default is
    /// 30 minutes.
    /// </summary>
    /// <remarks>
    /// When the time expires the connection closes cleanly and the client reconnects.
    /// An endless connection means that a leaking resource is never noticed.
    /// <para>
    /// It is also the ceiling of the shorter limit a host can set for one connection
    /// (<see cref="VoiceConnectionSettings.MaxDuration"/>); that one ends the conversation instead of asking the client to come
    /// back.
    /// </para>
    /// <para>Must be from one millisecond to about 49.7 days; any other value fails at startup.</para>
    /// </remarks>
    public TimeSpan MaxConnectionDuration { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Gets or sets the longest time that can pass without a frame. The default is
    /// 2 minutes.
    /// </summary>
    /// <remarks>Must be from one millisecond to about 49.7 days; any other value fails at startup.</remarks>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Gets or sets the longest duration of a single utterance. The default is
    /// 60 seconds.
    /// </summary>
    /// <remarks>
    /// End-of-speech detection (VAD) is <strong>on the client</strong>; the server
    /// does no signal processing. This limit is a <em>safety net</em>: when the VAD of
    /// the client never fires the utterance closes on its own and goes to
    /// transcription.
    /// </remarks>
    public TimeSpan MaxUtteranceDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets or sets how many bytes a single utterance can hold. The default is 8 MB.
    /// </summary>
    /// <remarks>
    /// Next to the duration limit there is also a byte limit: when the client sends
    /// arbitrary data instead of audio the duration may never expire.
    /// </remarks>
    public int MaxUtteranceBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>
    /// Gets or sets a value that indicates whether the conversation audio is written
    /// to the <c>attachments</c> table. The default is <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <strong>Voice is personal data.</strong> That it is not stored by default is
    /// deliberate. When it is enabled the retention policy applies and the
    /// user interface <strong>shows</strong> the user that the audio is recorded — no
    /// recording happens silently.
    /// </remarks>
    public bool PersistAudio { get; set; }

    /// <summary>
    /// Gets or sets the identifier of the voice that speaks the responses. When it is
    /// empty the default voice of the provider is used
    /// (<c>Tracon:Voice:DefaultVoiceId</c>).
    /// </summary>
    public string? VoiceId { get; set; }

    /// <summary>
    /// Gets or sets the MIME type of the synthesized audio. The default is
    /// <c>audio/mpeg</c>.
    /// </summary>
    /// <remarks>
    /// The value must be the same as the <em>configured output format</em> of the
    /// speech provider (<c>Tracon:Voice:OutputFormat</c>). Streaming synthesis
    /// returns raw bytes only and does not report the type; the client has to know the
    /// type to decode the audio. A wrong value produces a silent decode failure in the
    /// browser.
    /// </remarks>
    public string OutputMediaType { get; set; } = "audio/mpeg";

    /// <summary>
    /// Gets or sets the sample rate (Hz) of clients that send raw PCM. The default is
    /// 16,000.
    /// </summary>
    /// <remarks>
    /// Raw PCM has no header; before the audio goes to the transcription provider the
    /// server writes a WAV header, and that header carries this value. A wrong value
    /// makes the audio decode at the wrong rate.
    /// </remarks>
    public int InputSampleRate { get; set; } = 16_000;

    /// <summary>
    /// Gets or sets how many characters of one response are spoken. The default is
    /// 5,000.
    /// </summary>
    /// <remarks>
    /// When the limit is exceeded the remaining text is <strong>not spoken</strong>,
    /// but it still streams as captions: the user sees the whole answer and does not
    /// get an answer that was silently truncated.
    /// </remarks>
    public int MaxSpokenCharactersPerTurn { get; set; } = 5_000;

    /// <summary>
    /// The host's own code that decides, on the server, how one conversation connection runs: its voice, the parameter
    /// values of the agent and how the conversation opens. Default <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Set, it replaces what the front end could choose: the connection calls it once, when the <c>start</c> frame arrives
    /// and the agent is known to exist, with the agent, the session, the tenant, the caller and the voice the front end
    /// asked for (<see cref="VoiceConnectionRequest"/>). <strong>Only what it returns reaches the conversation.</strong>
    /// The front end's <c>voiceId</c> is an input of the resolver and becomes the voice only if the resolver returns it.
    /// The values it returns are checked against the agent's schema and <c>MaxParameterValueLength</c> like any others, are
    /// recorded with every run of the connection, and are read by a tool as <see cref="ParameterValueSource.Host"/>.
    /// </para>
    /// <para>
    /// Not set, nothing changes: the front end's <c>voiceId</c> is the voice, the agent runs with its defaults and the
    /// conversation opens when the user speaks. A host that serves untrusted browsers sets it, because a voice is a
    /// provider resource the caller should not pick for itself.
    /// </para>
    /// <para>
    /// <strong>It fails closed.</strong> A resolver that throws, or that returns both a greeting and an opening prompt, ends
    /// the connection with an <c>error</c> frame and the end reason <c>Error</c>; no run starts and nothing is spoken. The
    /// front end is told only that the conversation could not start, never the exception's message. The resolver reads the
    /// tenant from <see cref="VoiceConnectionRequest.TenantId"/> and receives a token that is the connection's.
    /// </para>
    /// <para>
    /// It is called for every agent a connection names. It tells them apart by <see cref="VoiceConnectionRequest.AgentName"/>.
    /// It is not read from configuration.
    /// </para>
    /// <example>
    /// <code>
    /// builder.AddTracon()
    ///        .UseVoiceConversation(options =&gt; options.ResolveConnection = (request, cancellationToken) =&gt;
    ///            ValueTask.FromResult&lt;VoiceConnectionSettings?&gt;(new VoiceConnectionSettings
    ///            {
    ///                VoiceId = "voice-for-this-tenant",
    ///                Greeting = "Hello, let's begin.",
    ///            }));
    /// </code>
    /// </example>
    /// </remarks>
    public Func<VoiceConnectionRequest, CancellationToken, ValueTask<VoiceConnectionSettings?>>? ResolveConnection { get; set; }

    /// <summary>
    /// The host's own code that decides what the <c>error</c> frame of a failed turn says: its <c>code</c> and its
    /// <c>message</c>. Default <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is asked when a turn the user spoke, or the opening of the conversation, ends with an exception (a transcription, a
    /// model or a speech failure). It is given the failure, its stable error type, the correlation reference of the server log
    /// line and Tracon's own values (<see cref="VoiceTurnErrorContext"/>). What it returns goes out in the frame; a
    /// <see langword="null"/> result, or a blank field, keeps Tracon's value for that field.
    /// </para>
    /// <para>
    /// Not set, the frame carries Tracon's text, which is written for an operator: a model provider failure names the provider
    /// binding and the fault type. A host whose front end serves end users sets it to tell them its own sentence.
    /// </para>
    /// <para>
    /// A resolver that throws leaves Tracon's values and is logged; the turn ends as it would without it and the conversation
    /// goes on. It receives the connection's token: a client that leaves while it runs cancels it, and that is not a failure.
    /// The frames Tracon writes for a malformed control message and for a run the gate refuses do not reach it: they carry
    /// Tracon's fixed sentences and no provider detail.
    /// </para>
    /// <para>It is not read from configuration.</para>
    /// <example>
    /// <code>
    /// builder.AddTracon()
    ///        .UseVoiceConversation(options =&gt; options.ResolveTurnError = (error, cancellationToken) =&gt;
    ///            ValueTask.FromResult&lt;VoiceTurnError?&gt;(error.ErrorType == TraconErrorTypes.UpstreamError
    ///                ? new VoiceTurnError { Code = "model_unavailable", Message = "The assistant cannot answer right now." }
    ///                : null));
    /// </code>
    /// </example>
    /// </remarks>
    public Func<VoiceTurnErrorContext, CancellationToken, ValueTask<VoiceTurnError?>>? ResolveTurnError { get; set; }
}
