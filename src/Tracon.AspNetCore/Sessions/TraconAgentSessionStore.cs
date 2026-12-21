using Microsoft.Agents.AI;

namespace Tracon;

// MAAI001: since Microsoft Agent Framework 1.22, AgentSessionStore and
// AgentSessionStoreKey live in Microsoft.Agents.AI.Abstractions and are marked
// "evaluation purposes only". This bridge cannot hide the type it derives from.
// It is internal, so the experimental type never reaches Tracon's public API
// (a 1.x surface cannot freeze a type its owner may still change);
// the suppression covers this file only and the endpoint that consumes the
// store (OpenAIResponsesEndpoints). Same rationale.
#pragma warning disable MAAI001

/// <summary>
/// Connects the Microsoft Agent Framework's <see cref="AgentSessionStore"/>
/// abstraction to Tracon's <see cref="AgentSessionManager"/> class.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Does not write</strong> its own persistence code; it only delegates.
/// This way, sessions are written to the same store, with the same identity
/// stamp, and with the same tenant isolation, no matter which path they come
/// through (the management API or the OpenAI-compatible endpoints).
/// </para>
/// <para>
/// A consumer replaces it by registering its own <see cref="AgentSessionStore"/>
/// before <c>MapTracon</c> runs; the consumer's registration always wins.
/// </para>
/// <para>
/// Tracon's session identity is a single string. This class understands two
/// partitions of <see cref="AgentSessionStoreKey"/>, the two Microsoft Agent
/// Framework's hosting endpoints add. <c>isolation</c>, the caller, is folded into
/// the identity in the format MAF used before it introduced partitions
/// (<c>escaped-isolation-key::session-id</c>), so records written under that
/// format stay addressable. <c>agentId</c>, the agent the endpoint serves, is not
/// part of the identity: a session record already names its agent and is refused
/// to any other, so the partition is only checked against the agent the store is
/// asked for. Any other partition is refused: ignoring it would merge sessions
/// the caller meant to keep apart.
/// </para>
/// </remarks>
internal sealed class TraconAgentSessionStore : AgentSessionStore
{
    private const string IsolationPartitionName = "isolation";
    private const string AgentPartitionName = "agentId";

    private readonly AgentSessionManager _sessions;
    private readonly SessionDeletion _deletion;

    /// <summary>Creates a new bridge.</summary>
    /// <param name="sessions">The session manager to delegate to.</param>
    /// <param name="deletion">The path that deletes a session with everything that belongs to it.</param>
    /// <exception cref="ArgumentNullException">A dependency is <see langword="null"/>.</exception>
    public TraconAgentSessionStore(AgentSessionManager sessions, SessionDeletion deletion)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(deletion);

        _sessions = sessions;
        _deletion = deletion;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Never opens a session: if no record exists, the result is
    /// <see langword="null"/> and nothing is written. The returned session is
    /// stamped with the key's identity.
    /// </remarks>
    public override async ValueTask<AgentSession?> GetSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        CancellationToken cancellationToken = default)
        => await _sessions.GetExistingSessionAsync(agent, ToSessionId(agent, key), cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// If no record exists, a new session is opened (not yet written). The
    /// returned session is stamped with the key's identity in both cases.
    /// </remarks>
    public override ValueTask<AgentSession> GetOrCreateSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        CancellationToken cancellationToken = default)
        => _sessions.GetOrCreateSessionAsync(agent, ToSessionId(agent, key), cancellationToken);

    /// <inheritdoc />
    public override async ValueTask SaveSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        AgentSession session,
        CancellationToken cancellationToken = default)
    {
        // The session may have been opened outside this bridge. Stamping the
        // identity before saving ensures the record is written with the correct
        // key and that run records can find the session.
        AgentSessionIdentity.SetId(session, ToSessionId(agent, key));

        await _sessions.SaveSessionAsync(agent, session, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The framework calls this member from nowhere: only its own wrappers pass it on, and a test
    /// that reads the framework's assemblies turns red the day one of them calls it. It deletes what <c>DELETE /api/sessions/{id}</c> deletes (the record,
    /// the copy of its content and the attachments) through the same path, in the current tenant.
    /// A session that does not exist is a no-op, as the framework's contract says. The gates
    /// (run authorization, session ownership) are the HTTP edge's; this bridge is reached by host
    /// code that holds the store, so it asks none.
    /// </remarks>
    public override async ValueTask DeleteSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        CancellationToken cancellationToken = default)
        => await _deletion.DeleteAsync(ToSessionId(agent, key), cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Maps a partitioned key onto Tracon's single session identity.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">
    /// The key carries a partition other than <c>isolation</c> and <c>agentId</c>, or an <c>agentId</c> that is not
    /// the agent the store is asked for.
    /// </exception>
    private static string ToSessionId(AIAgent agent, AgentSessionStoreKey key)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(key);

        if (key.Partitions is not { Count: > 0 } partitions)
        {
            return key.SessionId;
        }

        var hasAgentPartition = partitions.TryGetValue(AgentPartitionName, out var agentPartition);
        var hasIsolationPartition = partitions.TryGetValue(IsolationPartitionName, out var isolationKey);

        if (partitions.Count != (hasAgentPartition ? 1 : 0) + (hasIsolationPartition ? 1 : 0))
        {
            throw new NotSupportedException(
                $"The Tracon session store supports only the '{IsolationPartitionName}' and '{AgentPartitionName}' partitions; " +
                $"received: {string.Join(", ", partitions.Keys)}.");
        }

        if (hasAgentPartition && !string.Equals(agentPartition, agent.Name ?? agent.Id, StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"The session key names the agent '{agentPartition}', and the store was asked for '{agent.Name ?? agent.Id}'.");
        }

        if (!hasIsolationPartition)
        {
            return key.SessionId;
        }

        var escaped = isolationKey!
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(":", "\\:", StringComparison.Ordinal);

        return escaped + "::" + key.SessionId;
    }
}
#pragma warning restore MAAI001
