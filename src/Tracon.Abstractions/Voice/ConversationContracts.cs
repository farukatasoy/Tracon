using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Tracon;

/// <summary>The summary record of a real-time voice connection.</summary>
/// <remarks>
/// <para>
/// The audio <strong>content</strong> does not sit in this record. The
/// record is only for measurement and observability: who, when, how many
/// turns, how much audio. If audio is stored (default <em>no</em>), the bytes
/// are in the <c>attachments</c> table.
/// </para>
/// <para>
/// Each conversation turn also produces a normal <c>runs</c> row. Voice does
/// not change the run path; it only changes the input and output format.
/// </para>
/// </remarks>
public sealed record VoiceSessionRecord
{
    /// <summary>The connection's identifier.</summary>
    public required Guid Id { get; init; }

    /// <summary>
    /// The tenant. Resolved when the connection is established and
    /// <strong>fixed</strong> for the connection's lifetime.
    /// </summary>
    public required string TenantId { get; init; }

    /// <summary>The identifier of the agent session the conversation runs in.</summary>
    public required string SessionId { get; init; }

    /// <summary>The name of the agent being talked to.</summary>
    public required string AgentName { get; init; }

    /// <summary>The moment the connection opened.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>The moment the connection closed; <see langword="null"/> while still open.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>The number of conversation turns the user spoke, a failed one included.</summary>
    /// <remarks>
    /// A turn counts once its audio has been taken: it is the user's turn whether it was answered, cut off or failed. A turn the run
    /// questions refused, and audio in which the transcriber heard nothing, are not counted. The greeting or opening
    /// prompt a conversation starts with is not a turn of the user's and is not counted either.
    /// </remarks>
    public int Turns { get; init; }

    /// <summary>
    /// The number of turns that ended with an <c>error</c> frame because a provider, the model or the run failed, the
    /// opening of the conversation included.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A failed turn does not end the connection: the client reads <c>error</c>, then <c>done</c>, and the user can speak
    /// again. <see cref="EndReason"/> therefore says how the connection ended, usually <see cref="VoiceSessionEndReason.Client"/>,
    /// and this count says whether the conversation met a technical failure on the way. An observer that starts work from
    /// the closing record (an evaluation, a summary) reads it to tell a conversation the user finished from one a failure
    /// cut short.
    /// </para>
    /// <para>
    /// A turn the run questions refused, a turn the client cut off (a barge-in or a <c>cancel</c>) and a refused opening
    /// are not failures and are not counted. Only a conversation Tracon runs itself counts failures; the record of a
    /// provider-hosted live session always carries <c>0</c>.
    /// </para>
    /// </remarks>
    public int FailedTurns { get; init; }

    /// <summary>
    /// The total resolved audio duration (seconds). Stays
    /// <see langword="null"/> if the provider does not report duration —
    /// Tracon does not fabricate a duration.
    /// </summary>
    public decimal? InputSeconds { get; init; }

    /// <summary>The total characters synthesized to speech.</summary>
    public long? OutputChars { get; init; }

    /// <summary>Why the connection closed.</summary>
    public VoiceSessionEndReason? EndReason { get; init; }

    /// <summary>The actor who opened the connection.</summary>
    public string? CreatedBy { get; init; }

    /// <summary>
    /// The provider that hosted the conversation, e.g. <c>openai</c>. When Tracon ran the conversation itself
    /// (<c>UseVoiceConversation</c>) it is the speech provider that synthesized the answers, or
    /// <c>"{transcriber}+{synthesizer}"</c> when the two report different names; <see langword="null"/> only when the
    /// connection ended before any provider was resolved.
    /// </summary>
    public string? Provider { get; init; }

    /// <summary>
    /// The model the conversation ran on; <see langword="null"/> when unknown. When Tracon ran the conversation itself it
    /// is the transcription model the transcriber reported (streaming synthesis reports no model, so the synthesis model
    /// is not recorded here; the characters are priced on the configured default).
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// The billable wall-clock duration of a provider-hosted live session, in seconds.
    /// </summary>
    /// <remarks>
    /// This is <strong>not</strong> <see cref="InputSeconds"/>. That field is the
    /// resolved duration of audio Tracon transcribed; this one is how long the
    /// provider hosted the session. Different quantities, different fields. The number
    /// is the provider's — Tracon does not see the media of a live session and does
    /// not invent a duration, so it stays <see langword="null"/> when the provider
    /// reports none.
    /// </remarks>
    public decimal? LiveSeconds { get; init; }

    /// <summary>What the conversation cost; <see langword="null"/> when nothing was priced.</summary>
    public VoiceSessionCost? Cost { get; init; }
}

/// <summary>What one voice conversation cost.</summary>
/// <remarks>
/// <para>
/// The total has two addends because voice bills in two units: duration and synthesized characters. A
/// provider-hosted live session bills by duration only. A conversation Tracon runs itself bills both: the transcribed
/// duration and the synthesized characters.
/// </para>
/// <para>
/// The sum lives in <see cref="Total"/> and nowhere else. A bare
/// <c>decimal?</c> forces every caller to decide which addend it meant, and a sum
/// spelled out by hand in several places silently loses a term the day a third one
/// arrives.
/// </para>
/// <para>
/// This is the cost of the <em>voice</em> connection only. Each delegated task
/// also produces an ordinary <c>runs</c> row with its own token cost, which is
/// deliberately not repeated here. A display that shows only this number
/// <strong>under-reports</strong>; the honest figure is this cost plus the session's
/// run costs.
/// </para>
/// </remarks>
public sealed record VoiceSessionCost
{
    /// <summary>
    /// What the session's duration cost: the provider-hosted session's wall-clock time, or the transcribed audio of a
    /// conversation Tracon runs itself.
    /// </summary>
    public decimal? DurationCost { get; init; }

    /// <summary>What the synthesized characters cost.</summary>
    public decimal? CharacterCost { get; init; }

    /// <summary>The currency the amounts are in.</summary>
    public string? Currency { get; init; }

    /// <summary>Adds every priced addend.</summary>
    /// <returns>
    /// The total, or <see langword="null"/> when nothing was priced — never
    /// <c>0</c>, which would claim the conversation was free.
    /// </returns>
    public decimal? Total()
        => this is { DurationCost: null, CharacterCost: null }
            ? null
            : (DurationCost ?? 0m) + (CharacterCost ?? 0m);
}

/// <summary>The reason a voice connection closed.</summary>
/// <remarks>
/// Written <strong>as a name</strong> in JSON; stored as <c>smallint</c> in
/// the database. The numeric values are <strong>stable</strong> and must not change.
/// </remarks>
[Description("Why a voice session ended: the client stopped it, it idled too long, it reached its duration limit, the server shut down, it was abandoned, or an error or the provider ended it.")]
[JsonConverter(typeof(JsonStringEnumConverter<VoiceSessionEndReason>))]
public enum VoiceSessionEndReason
{
    /// <summary>The client sent <c>stop</c> or closed the socket cleanly.</summary>
    Client = 0,

    /// <summary>The connection sat idle and timed out.</summary>
    IdleTimeout = 1,

    /// <summary>
    /// The connection reached its time limit: the longest a connection may stay open, or the shorter limit the host set for this
    /// connection when it decided how the connection runs.
    /// </summary>
    DurationLimit = 2,

    /// <summary>An error closed the connection.</summary>
    Error = 3,

    /// <summary>
    /// The host that served the connection began to stop, and the server closed the conversation. A client that drops the
    /// connection on its own is <see cref="Client"/>, whatever the host was doing.
    /// </summary>
    ServerShutdown = 4,

    /// <summary>
    /// The session was created but nothing ever connected to it, and it timed out.
    /// </summary>
    /// <remarks>
    /// Deliberately not <see cref="Error"/>: an abandoned session is not a failure,
    /// and folding the two together would hide how often callers create sessions they
    /// never use.
    /// </remarks>
    Abandoned = 5,

    /// <summary>The provider closed the session.</summary>
    Provider = 6,

    /// <summary>
    /// The agent ended the conversation (the <c>end_conversation</c> tool) and the server closed the connection after the
    /// answer was spoken.
    /// </summary>
    Agent = 7,
}

/// <summary>The filter for listing voice session records.</summary>
public sealed record VoiceSessionQuery
{
    /// <summary>The agent name filter; all agents if empty.</summary>
    public string? AgentName { get; init; }

    /// <summary>The session identifier filter; all sessions if empty.</summary>
    public string? SessionId { get; init; }

    /// <summary>The number of records to skip.</summary>
    public int Skip { get; init; }

    /// <summary>The maximum number of records to return.</summary>
    public int Take { get; init; } = 50;
}

/// <summary>Stores the summary record of real-time voice connections.</summary>
/// <remarks>
/// <para>
/// The store is <strong>for observability</strong> and does not break
/// functionality: a write error does not interrupt the conversation, it is only logged.
/// </para>
/// <para>
/// The contract lives in <c>Tracon.Abstractions</c> because the HTTP
/// layer sees these types while serving the voice endpoints.
/// </para>
/// </remarks>
public interface IVoiceSessionStore
{
    /// <summary>Adds or updates a voice session record.</summary>
    /// <param name="record">The record.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    ValueTask SaveAsync(VoiceSessionRecord record, CancellationToken cancellationToken = default);

    /// <summary>Lists a tenant's voice session records, newest first.</summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="query">The filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The records.</returns>
    ValueTask<IReadOnlyList<VoiceSessionRecord>> QueryAsync(
        string tenantId,
        VoiceSessionQuery query,
        CancellationToken cancellationToken = default);
}
