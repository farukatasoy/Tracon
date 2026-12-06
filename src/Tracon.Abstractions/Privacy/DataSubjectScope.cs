namespace Tracon;

/// <summary>
/// The sessions, runs, and conversations that belong to one data subject.
/// </summary>
/// <remarks>
/// Everything else erasable (attachments, voice sessions, scores, workflow
/// checkpoints, and the conversation items and responses that hang off a
/// conversation) is reached FROM these three lists — the schema already ties
/// them to a session, a run, or a conversation. There is no separate list for those: adding one would
/// let a resolver hand back a set the eraser cannot actually act on.
/// </remarks>
public sealed record DataSubjectScope
{
    /// <summary>Gets the <c>sessions.id</c> values that belong to the subject.</summary>
    public required IReadOnlyList<string> SessionIds { get; init; }

    /// <summary>Gets the <c>runs.id</c> values that belong to the subject.</summary>
    public required IReadOnlyList<Guid> RunIds { get; init; }

    /// <summary>Gets the <c>conversations.id</c> values that belong to the subject.</summary>
    public required IReadOnlyList<Guid> ConversationIds { get; init; }

    /// <summary>
    /// Gets the session ids of the workflows among <see cref="RunIds"/>, whose copies outside the rows go with the subject's
    /// runs, or <see langword="null"/> for none.
    /// </summary>
    /// <remarks>
    /// Filled by the erasure endpoint, never by a resolver. A workflow's session has no record and its anchor is the root
    /// workflow run: a run the resolver names takes its row with it, and the memory and files its steps kept under the session
    /// id could not be found again. These ids reach only the erasers of those copies. They do not widen the rows the erasure
    /// deletes by session id, so another user's runs under the same id stay. The copies are erased by session id, not by user:
    /// when ownership is off and two users ran a workflow under one id, the copies the other user's steps kept go too.
    /// </remarks>
    internal IReadOnlyList<string>? WorkflowSessionIds { get; init; }

    /// <summary>Gets the session ids whose copies outside the rows the erasure reaches: <see cref="SessionIds"/> and <see cref="WorkflowSessionIds"/>.</summary>
    internal IReadOnlyList<string> ContentSessionIds
        => WorkflowSessionIds is not { Count: > 0 } workflowSessions
            ? SessionIds
            : [.. SessionIds.Concat(workflowSessions).Distinct(StringComparer.Ordinal)];
}
