namespace Tracon;

/// <summary>What the session ownership rule decides about a run that names a session.</summary>
internal enum SessionOwnershipVerdict
{
    /// <summary>The run may use the session, or no ownership rule applies.</summary>
    Allowed,

    /// <summary>Ownership is on and no identity could be resolved to own a session that would be opened.</summary>
    OwnerRequired,

    /// <summary>The session belongs to another user, or to nobody while unowned sessions are refused.</summary>
    NotAuthorized,
}

/// <summary>
/// The decisions every surface that starts a run makes before it does: the HTTP endpoints render
/// them as responses, <see cref="RunAdmission"/> returns them to a caller that runs an agent in process.
/// One copy, so the two cannot drift.
/// </summary>
internal static class RunAdmissionRules
{
    /// <summary>The detail given when the run authorization handler threw and the run was denied.</summary>
    internal const string FailedCheckDetail = "The run authorization check failed. Retry the request.";

    /// <summary>The detail given when the handler denies a run without a reason of its own.</summary>
    internal const string HandlerDeniedDetail = "The registered IRunAuthorizationHandler denied this run.";

    /// <summary>The detail given when the tenant's quota is spent and the quota gave no reason.</summary>
    internal const string QuotaExceededDetail = "The quota defined for this tenant has been exceeded.";

    /// <summary>
    /// The one detail "not yours" and "nobody's" answer with. Wording that told the two apart would let a caller
    /// learn, from a response it may already see, which sessions predate ownership.
    /// </summary>
    internal const string SessionNotAuthorizedDetail = "The session named in this request belongs to another user.";

    /// <summary>Builds the detail of a refusal because no identity could own a session that would be opened.</summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>The detail text.</returns>
    internal static string SessionOwnerRequiredDetail(string sessionId)
        => $"Session '{sessionId}' cannot be opened: session ownership is on and no authenticated " +
            "identity could be resolved to own it.";

    /// <summary>
    /// Builds the question the run authorization handler is asked about a run that already exists: the same shape for
    /// the HTTP endpoints and for a host that asks in process, so a handler cannot tell the two apart except by
    /// <see cref="RunAuthorizationRequest.Channel"/>.
    /// </summary>
    /// <param name="tenantId">The caller's tenant.</param>
    /// <param name="runId">The run the request is about; the SOURCE run when a resume or an answer starts a new one.</param>
    /// <param name="agentName">The agent (or workflow) name of that run.</param>
    /// <param name="sessionId">The session of that run.</param>
    /// <param name="userId">The calling user, or <see langword="null"/>.</param>
    /// <param name="access">The kind of access: <see cref="RunAccess.Start"/> for a resume or an answer.</param>
    /// <param name="channel">The surface that asks.</param>
    /// <returns>The request.</returns>
    internal static RunAuthorizationRequest ResourceRequest(
        string tenantId,
        Guid? runId,
        string? agentName,
        string? sessionId,
        string? userId,
        RunAccess access,
        RunChannel channel)
        => new()
        {
            TenantId = tenantId,
            AgentName = agentName,
            SessionId = sessionId,
            UserId = userId,
            RunId = runId,
            Access = access,
            Channel = channel,
        };

    /// <summary>
    /// Asks the run authorization handler whether a run may start. A handler that throws denies the run
    /// (fail closed). Only the caller's own cancellation travels out: a handler that calls its policy store and
    /// times out is an ordinary failure.
    /// </summary>
    /// <param name="handler">The handler.</param>
    /// <param name="request">What the run would do.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The handler's answer, or the failure that denied the run.</returns>
    internal static async ValueTask<HandlerOutcome> AuthorizeStartAsync(
        IRunAuthorizationHandler handler,
        RunAuthorizationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var result = await handler.AuthorizeRunAsync(request, cancellationToken).ConfigureAwait(false);

            return result.IsAllowed
                ? new HandlerOutcome(true, null, null)
                : new HandlerOutcome(false, result.Reason, null);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            return new HandlerOutcome(false, null, exception);
        }
    }

    /// <summary>
    /// Decides whether a run may continue the session it names, under the session ownership rule.
    /// </summary>
    /// <param name="settings">The ownership options. A rule that is off or absent allows everything.</param>
    /// <param name="store">The session store.</param>
    /// <param name="runs">The run store a workflow's session is read from (see the remarks).</param>
    /// <param name="sessionId">The session the run names, or <see langword="null"/> for a session-less run.</param>
    /// <param name="readUserId">
    /// Reads the calling user. Called only when the rule applies, because reading it asks the host's identity code.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The verdict.</returns>
    /// <remarks>
    /// <para>
    /// A refusal here confirms that the named session exists: a fresh id proceeds, an owned one does not. That
    /// is unavoidable on a surface that must still be able to open a session. A row that has no owner is
    /// reachable by default and refused when the deployment asks for it. There is no management exemption:
    /// starting a run appends to the conversation, and continuing somebody's conversation as oneself is not the
    /// same act as reading it.
    /// </para>
    /// <para>
    /// An id no session record carries may still be a workflow's session, whose owners are the users of the root workflow
    /// runs that carry it. Each of those runs is judged like a record: another user's run refuses, a run with no user refuses
    /// when unowned sessions are refused. A run of an agent or a workflow under that id would reach the files and the memory
    /// the workflow's steps kept there, since the session workspace is keyed by tenant and session id alone. The runs are
    /// read only when the rule is on and no record exists.
    /// </para>
    /// </remarks>
    internal static async ValueTask<SessionOwnershipVerdict> CheckSessionAsync(
        TraconSessionOwnershipOptions? settings,
        ISessionStore store,
        IRunStore runs,
        string? sessionId,
        Func<string?> readUserId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(readUserId);

        if (settings is not { Enabled: true } || string.IsNullOrWhiteSpace(sessionId))
        {
            return SessionOwnershipVerdict.Allowed;
        }

        var record = await store.GetAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var userId = readUserId();

        if (record is null)
        {
            // An id with no record may be a workflow's session; its owners are the users of the workflow runs that carry it.
            var workflowRuns = await WorkflowSessionRuns.ReadAsync(runs, tenantId: null, sessionId, cancellationToken).ConfigureAwait(false);

            if (workflowRuns.Count > 0)
            {
                return JudgeWorkflowSession(settings, workflowRuns, userId);
            }

            // The run would OPEN this session. Refusing an unidentified caller here is the decision the session
            // manager makes at the first write; making it now means the model is never called for a turn whose
            // session cannot be kept.
            return settings.RequireAuthenticatedOwner && userId is null
                ? SessionOwnershipVerdict.OwnerRequired
                : SessionOwnershipVerdict.Allowed;
        }

        if (record.OwnerId is not { } ownerId)
        {
            return settings.RefuseUnownedSessions
                ? SessionOwnershipVerdict.NotAuthorized
                : SessionOwnershipVerdict.Allowed;
        }

        return string.Equals(ownerId, userId, StringComparison.Ordinal)
            ? SessionOwnershipVerdict.Allowed
            : SessionOwnershipVerdict.NotAuthorized;
    }

    /// <summary>Judges a workflow's session: every root workflow run that carries it is judged like a session record.</summary>
    /// <param name="settings">The ownership options, on.</param>
    /// <param name="workflowRuns">The root workflow runs that carry the id; at least one.</param>
    /// <param name="userId">The calling user, or <see langword="null"/> when none can be read.</param>
    /// <returns>The verdict.</returns>
    internal static SessionOwnershipVerdict JudgeWorkflowSession(
        TraconSessionOwnershipOptions settings,
        IReadOnlyList<RunRecord> workflowRuns,
        string? userId)
    {
        foreach (var run in workflowRuns)
        {
            if (run.UserId is not { } owner)
            {
                if (settings.RefuseUnownedSessions)
                {
                    return SessionOwnershipVerdict.NotAuthorized;
                }

                continue;
            }

            if (!string.Equals(owner, userId, StringComparison.Ordinal))
            {
                return SessionOwnershipVerdict.NotAuthorized;
            }
        }

        return SessionOwnershipVerdict.Allowed;
    }

    /// <summary>The run authorization handler's answer, or the failure that denied the run.</summary>
    /// <param name="IsAllowed">Whether the run may start.</param>
    /// <param name="Reason">The handler's reason for a denial, if it gave one.</param>
    /// <param name="Failure">The exception the handler threw, if it threw.</param>
    internal readonly record struct HandlerOutcome(bool IsAllowed, string? Reason, Exception? Failure);
}
